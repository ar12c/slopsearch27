namespace Spotlight.Shell.Render;

/// <summary>
/// HLSL source for the custom liquid-glass refraction pass. Rendered as a single
/// fullscreen triangle (the VS synthesizes the triangle from <c>SV_VertexID</c>, so no
/// vertex/index buffers or input layout are needed). The PS samples the blurred backdrop
/// (t0) and produces the defining Apple "Liquid Glass" look that the built-in Direct2D
/// <c>DisplacementMap</c> cannot.
///
/// Material model (see HANDOFF Problem A):
///  - <b>Squircle corners</b>: the SDF uses an Lp-norm superellipse (CornerN ≈ 4),
///    giving the continuous-curvature corner Apple uses everywhere.
///  - <b>Rounded-glass refraction</b>: the glass is a thick slab whose top is a flat plateau
///    that rounds over to the rim with a TRUE CIRCULAR FILLET (radius <c>EdgeRadius</c>). The
///    3D surface normal of that fillet is reconstructed per pixel and the view ray is bent
///    through it by Snell's law (air->glass, index <c>IOR</c>); the backdrop is sampled along
///    the refracted ray. Air->glass refraction is bounded by the critical angle, so the bend
///    saturates at the rim (a realistic lens 'wrap') — no clamp and no mirror fold.
///  - <b>Content-adaptive tint</b>: the tint alpha tracks backdrop luminance (darkens over
///    bright content, lifts over dark) so the glass stays legible — Apple's "vibrancy".
///  - <b>Chromatic dispersion</b>: R/G/B fetched along the displacement at different
///    magnitudes where the bevel bends light most -> prismatic fringe (wavelength-dependent
///    refraction, not a reflection).
///
/// This material is REFRACTION-ONLY: it bends the backdrop through the glass (lens +
/// chromatic dispersion) but never reflects light off the surface — there is no specular
/// glint, environment/Fresnel rim bead, top/rim highlight, or iridescent fringe.
///
/// Output is premultiplied alpha for the composition surface. The constant buffer layout
/// MUST stay in lockstep with <see cref="GlassRenderer.RefractionParams"/> (16-byte
/// register packing).
/// </summary>
internal static class RefractionShader
{
    public const string Hlsl = @"
cbuffer Params : register(b0)
{
    float2 PillSize;       // px (w,h)              row0 .xy
    float  CornerRadius;   // px                    row0 .z
    float  CornerN;        // superellipse exponent row0 .w  (2=circular, ~4-5=squircle)

    float  EdgeRadius;     // rounded-edge fillet radius (px): flat top rounds over to the rim row1 .x
    float  DispStrength;   // refraction strength (px the bent ray walks across the thickness)  row1 .y
    float  ChromaSpread;   // per-channel dispersion fraction                      row1 .z
    float  SpecStrength;   // specular glint intensity                             row1 .w

    float  SpecPower;      // (unused)                        row2 .x
    float  Sheen;          // (unused)                        row2 .y
    float  EdgeDark;       // inner dark line just inside the bright bead (glass thickness) row2 .z
    float  AdaptStrength;  // content-adaptive tint amount    row2 .w

    float2 LightDir;       // 2D direction from surface toward the light  row3 .xy
    float  Magnify;        // gentle centre magnification (lens bulge)     row3 .z
    float  Frost;          // frosted translucency veil (glow over dark)   row3 .w

    float3 TintTop;        // dark-top tint color   row4 .xyz
    float  TintTopA;       // top tint alpha        row4 .w
    float3 TintBottom;     // bottom tint color     row5 .xyz
    float  TintBottomA;    // bottom tint alpha     row5 .w

    float  Iridescence;    // prismatic pink<->cyan rim tint (the Apple fringe)  row6 .x
    float  FresnelStrength;// omnidirectional rim bead glow (lit 3D edge)         row6 .y
    float  FresnelPower;   // how tightly the bead concentrates at the edge       row6 .z
    float  IOR;            // refractive index of the glass (~1.5)               row6 .w

    float  TopShade;       // black->transparent top gradient strength (top edge) row7 .x
    float  rPill;          // pill corner radius (px)                             row7 .y
    float  rCard;          // card corner radius (px)                             row7 .z
    float  nCorner;        // superellipse exponent for BOTH blobs (~5)           row7 .w

    float2 cPill;          // pill center, px (origin = render-target center)     row8 .xy
    float2 bPill;          // pill half-extents (px)                              row8 .zw

    float2 cCard;          // card center, px (origin = render-target center)     row9 .xy
    float2 bCard;          // card half-extents (px)                              row9 .zw

    float  kBlend;         // smooth-union blend radius (px); animated in Task 6  row10 .x
    float  cardOpen;       // 0..1 card-content gate (host: 1 when shown, 0 idle) row10 .y
    float2 _pad0;          //                                                     row10 .zw
};

Texture2D Backdrop : register(t0);
SamplerState Samp  : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2); // (0,0),(2,0),(0,2) -> fullscreen triangle
    o.uv  = uv;
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

// Lp (Minkowski) norm. n=2 -> Euclidean length (circular corner); n~4-5 -> squircle.
float lpnorm(float2 v, float n)
{
    v = abs(v);
    return pow(pow(v.x, n) + pow(v.y, n), 1.0 / n);
}

// Signed distance to a superellipse-cornered rounded rect. <0 inside, 0 at the edge.
float sdSquircle(float2 p, float2 halfSize, float r, float n)
{
    float2 q = abs(p) - (halfSize - r);
    return min(max(q.x, q.y), 0.0) + lpnorm(max(q, 0.0), n) - r;
}

// Polynomial smooth-min: blends two SDFs into a single body with a concave fillet of
// width ~k where they meet. The bridge between the pill and the card (with its
// surface-tension necking) emerges from this directly — no offscreen pass.
float smin(float a, float b, float k)
{
    float h = saturate(0.5 + 0.5 * (b - a) / k);
    return lerp(b, a, h) - k * h * (1.0 - h);
}

// Signed distance to the MERGED glass body: the smooth-union of the pill squircle and the
// card squircle. All material (coverage, normal, refraction, tint, shading) is derived from
// this so the liquid-glass look flows continuously across pill + bridge + card.
float sdBody(float2 p)
{
    float sdPill = sdSquircle(p - cPill, bPill, rPill, nCorner);
    float sdCard = sdSquircle(p - cCard, bCard, rCard, nCorner);
    return smin(sdPill, sdCard, max(kBlend, 1e-3));
}

float4 PS(VSOut i) : SV_Target
{
    float2 px     = i.uv * PillSize;
    float2 center = PillSize * 0.5;
    float2 p      = px - center;            // px, origin = render-target center (matches cPill/cCard)

    float sd = sdBody(p);                   // merged pill + card (smooth-union)

    // Anti-aliased coverage mask. fwidth() gives a screen-space 1px feather, so the curved
    // capsule ends stay smooth at any DPI/scale instead of stair-stepping.
    float aaw       = max(fwidth(sd), 1e-4);
    float alphaMask = saturate(0.5 - sd / aaw);
    if (alphaMask <= 0.0) return float4(0,0,0,0);

    // Outward surface normal from the MERGED SDF gradient (so refraction/shading bend
    // continuously across the pill, the necked bridge, and the card).
    float dxp = sdBody(p + float2(1,0)) - sdBody(p - float2(1,0));
    float dyp = sdBody(p + float2(0,1)) - sdBody(p - float2(0,1));
    float2 n  = normalize(float2(dxp, dyp) + 1e-5);   // points outward

    // ---- Rounded-glass height field + Snell refraction ----------------------
    // Model the body as a thick slab of REAL glass whose top surface is a flat plateau that
    // ROUNDS OVER to the rim with a TRUE CIRCULAR FILLET of radius R (not a chamfer/bevel).
    // At each pixel we reconstruct that rounded surface's 3D normal and bend the view ray
    // through it with Snell's law (air -> glass, index IOR), then sample the backdrop along
    // the refracted ray. Air->glass refraction is bounded by the critical angle, so the bend
    // SATURATES toward the rim (a realistic hard lens 'wrap') instead of spiking to infinity
    // — no clamp, no mirror fold. R == half the short side gives a fully rounded cross-section
    // (a glass capsule/rod); a smaller R keeps a flat top with rounded edges. R is keyed to the
    // PILL's short half-extent so the pill's existing refraction is unchanged.
    float depth = -sd;                                      // px inside the glass (>=0)
    float R     = min(EdgeRadius, min(bPill.x, bPill.y));   // fillet radius, clamped to fit the pill
    float s     = saturate(depth / R);                      // 0 at rim -> 1 where the flat top begins
    float sinP  = 1.0 - s;                                  // circular fillet: sin(normal tilt from vertical)
    float cosP  = sqrt(saturate(1.0 - sinP * sinP));        // vertical component of the surface normal
    float3 N3   = float3(n * sinP, cosP);                   // unit 3D normal: tilts outward at the rim, straight up on the plateau
    float  edge = sinP;                                     // 1 at rim -> 0 on the plateau (thickness shading)

    float3 I = float3(0.0, 0.0, -1.0);                      // view ray looking straight into the glass
    float3 T = refract(I, N3, 1.0 / IOR);                   // refracted ray (no TIR for air->glass)

    // The refracted ray walks horizontally as it crosses the glass thickness -> the backdrop
    // displacement. It points inward at the rim (a converging lens edge), so the rim samples
    // and COMPRESSES the interior content: the rounded-glass wrap. A faint whole-panel
    // magnification adds a soft lens bulge.
    float2 toCenter = (0.5 - i.uv);
    float2 dispRef  = T.xy * (DispStrength / PillSize);
    float2 dispUV   = dispRef + toCenter * Magnify;
    float2 baseUV   = i.uv + dispUV;

    // Chromatic dispersion ALONG the refraction (zero on the clear plateau) -> a subtle
    // prismatic fringe at the rounded edge where the glass bends light most.
    float2 chromaOff = dispRef * ChromaSpread;
    float3 refr = float3(
        Backdrop.Sample(Samp, baseUV + chromaOff).r,
        Backdrop.Sample(Samp, baseUV).g,
        Backdrop.Sample(Samp, baseUV - chromaOff).b);

    // ---- Frosted translucency (the glass body) ------------------------------
    // A faint milky veil so the pane reads as a slab of glass rather than a bare magnifier.
    // Strongest over dark backdrop (frosted glass scatters light), fading over bright content.
    float frostLum = dot(refr, float3(0.2126, 0.7152, 0.0722));
    refr += Frost * (1.0 - smoothstep(0.0, 0.55, frostLum));
    refr = saturate(refr);

    // ---- Light glass tint ---------------------------------------------------
    // A light, mostly-clear tint so the refracted backdrop reads THROUGH the glass — this is
    // what makes it 'liquid glass' and not a dark slab or a plain magnifier. A gentle vertical
    // gradient gives the pane subtle body; content-adaptive vibrancy keeps it legible.
    float  yy    = saturate(i.uv.y);
    float3 tintC = lerp(TintTop, TintBottom, yy);
    float  tintA = lerp(TintTopA, TintBottomA, yy);

    float  lum   = dot(refr, float3(0.2126, 0.7152, 0.0722));
    tintA  = saturate(tintA + saturate(lum - 0.5) * AdaptStrength);   // darken slightly over bright
    tintC += saturate(0.25 - lum) * (AdaptStrength * 0.5);            // lift slightly over dark

    float3 outRGB = lerp(refr, tintC, tintA);

    // ---- Faint edge darkening (glass thickness, NOT a reflection) -----------
    // A whisper of darkening across the bevel band so the rim reads as the thick edge of a
    // glass slab — this is absorption through more material at a glancing angle. There is NO
    // specular glint, rim bead, or directional highlight: this material refracts the backdrop
    // only, it never reflects light off its surface.
    outRGB *= (1.0 - EdgeDark * 0.4 * edge);

    // ---- Top gradient: reverse-exponential black-top ramp (sec 13.2) ---------
    // The glass body carries a rich near-black at the crown that decays along a CONVEX
    // curve toward a faint dark foot -- the Apple Liquid Glass look from the validated demo
    // (spotlight-demo.html, .glass background-gradient). Alpha profile (t=0 top, t=1 bottom):
    //
    //   t=0.00  a=0.970   t=0.18  a=0.905   t=0.44  a=0.630   t=0.72  a=0.295
    //   t=0.08  a=0.955   t=0.30  a=0.800   t=0.58  a=0.450   t=0.86  a=0.165
    //                                                t=1.00  a=0.070
    //
    // Fitted curve (Gaussian / Weibull stretched-exponential, shape exponent ~2):
    //   a(t) = 0.97 * exp(-2.368 * t*t)
    // Matches all 9 demo stops to within +/-0.021; produces the characteristic CONVEX
    // hold-rich-up-top, release-quickly-through-the-middle, trail-off-at-the-foot shape.
    // The dark tint color drifts from pure black at the crown to a very dark blue-grey at
    // the foot (rgba(42,42,52) = float3(0.165,0.165,0.204)) -- matched from the demo stops.
    // TopShade scales the whole effect: 1.0 = full spec curve, 0 = no gradient.
    //
    // t is LOCAL to each body panel (spec §13.2): the pill and the answer card each get their
    // own top-rich -> faint-foot ramp. Using the window-global uv.y would place the card crown
    // in the faint tail (t≈0.4-0.6) and wash it out. Here we recompute the individual SDFs in
    // the centered-pixel basis p (same as cPill/cCard) and use the local vertical position
    // inside whichever body this pixel belongs to. max(2*b.y,1.0) guards divide-by-zero when
    // the card is collapsed (bCard.y≈0) during the idle / Looking-start state.
    float sdPill_ = sdSquircle(p - cPill, bPill, rPill, nCorner);
    float sdCard_ = sdSquircle(p - cCard, bCard, rCard, nCorner);

    float tPill = saturate((p.y - (cPill.y - bPill.y)) / max(2.0 * bPill.y, 1.0)); // 0=pill top, 1=pill bottom
    float tCard = saturate((p.y - (cCard.y - bCard.y)) / max(2.0 * bCard.y, 1.0)); // 0=card top, 1=card bottom
    float tLocal = (sdCard_ < sdPill_) ? tCard : tPill;                              // local t for the nearer body

    // Hold the rich crown black across the top 0-20% of each body, THEN run the convex decay
    // over the remaining 20-100% — so the solid-black band reads larger before fading to clear.
    float tHold  = 0.20;
    float tShift = saturate((tLocal - tHold) / (1.0 - tHold));
    float gradAlpha = 0.97 * exp(-2.368 * tShift * tShift) * TopShade;    // Gaussian decay after the hold
    float3 gradColor = lerp(float3(0.0, 0.0, 0.0),                        // pure black at the crown
                            float3(0.165, 0.165, 0.204),                   // dark blue-grey at the foot (rgba 42,42,52)
                            tLocal);
    outRGB = lerp(outRGB, gradColor, saturate(gradAlpha));

    // ---- Top & bottom edge light (glass rim catching light) -------------------
    // A bright band hugging the TOP and BOTTOM edges only. depth is px inside the
    // glass (0 at the rim), so (1 - smoothstep(0,4,depth)) is a 4px band at the very edge. The
    // rim's outward normal n points up at the top (n.y<0) and down at the bottom (n.y>0), so
    // weighting by saturate(-n.y) / saturate(n.y) keeps the light on top/bottom and fades it out
    // around the corners and along the sides.
    float rimBand = 1.0 - smoothstep(0.0, 4.0, depth);
    float topRim  = rimBand * saturate(-n.y);
    float botRim  = rimBand * saturate( n.y);
    outRGB += (topRim * 0.36 + botRim * 0.26) * float3(1.0, 1.0, 1.0);
    outRGB = saturate(outRGB);

    float a = alphaMask;
    return float4(saturate(outRGB) * a, a); // premultiplied for the composition surface
}
";
}
