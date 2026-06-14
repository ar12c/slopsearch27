namespace Spotlight.Shell.Render;

/// <summary>
/// HLSL source for the custom liquid-glass refraction pass. Rendered as a single
/// fullscreen triangle (the VS synthesizes the triangle from <c>SV_VertexID</c>, so no
/// vertex/index buffers or input layout are needed). The PS samples the blurred backdrop
/// (t0) and produces the defining Apple "Liquid Glass" look that the built-in Direct2D
/// <c>DisplacementMap</c> cannot: edge lensing, prismatic chromatic dispersion, specular
/// glints on the curved bead, and the dark-top → translucent-bottom tint — written as
/// premultiplied alpha for the composition surface.
///
/// The constant buffer layout MUST stay in lockstep with
/// <see cref="GlassRenderer.RefractionParams"/> (16-byte register packing).
/// </summary>
internal static class RefractionShader
{
    public const string Hlsl = @"
cbuffer Params : register(b0)
{
    float2 PillSize;       // pixels (w,h)
    float  CornerRadius;   // px
    float  RimWidth;       // px band from the edge where lensing ramps in (~16)
    float  DispStrength;   // max inward displacement in px near the rim (~16)
    float  ChromaSpread;   // per-channel dispersion fraction (~0.30)
    float  SpecStrength;   // specular glint intensity (~0.8)
    float  Sheen;          // soft rim brightening (~0.18)
    float2 LightDir;       // 2D light direction (normalized), e.g. (-0.6,-0.8) = upper-left
    float3 TintTop;        // dark-top tint color (linear-ish, ~0.04,0.04,0.05)
    float  TintTopA;       // top tint alpha (~0.55)
    float3 TintBottom;     // bottom tint color (~0.20,0.20,0.22)
    float  TintBottomA;    // bottom tint alpha (~0.12)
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

float sdRoundRect(float2 p, float2 halfSize, float r)
{
    float2 q = abs(p) - (halfSize - r);
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

float4 PS(VSOut i) : SV_Target
{
    float2 px     = i.uv * PillSize;
    float2 center = PillSize * 0.5;
    float2 p      = px - center;
    float2 halfSz = center;

    float sd = sdRoundRect(p, halfSz, CornerRadius); // <0 inside, 0 at edge

    // Anti-aliased alpha mask for the rounded rect (1px feather).
    float alphaMask = saturate(0.5 - sd);
    if (alphaMask <= 0.0) return float4(0,0,0,0);

    // Outward normal from the SDF gradient.
    float dxp = sdRoundRect(p + float2(1,0), halfSz, CornerRadius) - sdRoundRect(p - float2(1,0), halfSz, CornerRadius);
    float dyp = sdRoundRect(p + float2(0,1), halfSz, CornerRadius) - sdRoundRect(p - float2(0,1), halfSz, CornerRadius);
    float2 n  = normalize(float2(dxp, dyp) + 1e-5);   // points outward

    // Rim factor: ~0 in the center, ramps to 1 within RimWidth of the edge.
    float depth = -sd;                                 // distance inside the glass
    float rim   = 1.0 - saturate(depth / RimWidth);
    rim = pow(rim, 1.6);                               // concentrate the bend at the very edge

    // Inward displacement (toward center) -> samples interior pixels, magnifying like a lens bead.
    float2 dispPx = (-n) * (rim * DispStrength);
    float2 dispUV = dispPx / PillSize;

    // Chromatic dispersion: R/G/B sampled at different displacement magnitudes -> prismatic fringe.
    float2 uvR = i.uv + dispUV * (1.0 + ChromaSpread);
    float2 uvG = i.uv + dispUV;
    float2 uvB = i.uv + dispUV * (1.0 - ChromaSpread);
    float3 refr = float3(
        Backdrop.Sample(Samp, uvR).r,
        Backdrop.Sample(Samp, uvG).g,
        Backdrop.Sample(Samp, uvB).b);

    // Specular glint where the curved edge faces the light, plus a soft rim sheen.
    float ndl  = saturate(dot(n, normalize(LightDir)));
    float spec = pow(ndl, 6.0) * rim * SpecStrength;
    float sheen = rim * Sheen;
    refr += spec + sheen;

    // Dark-top -> translucent-bottom tint over the refraction.
    float  t      = saturate(i.uv.y);
    float3 tintC  = lerp(TintTop, TintBottom, t);
    float  tintA  = lerp(TintTopA, TintBottomA, t);
    float3 outRGB = lerp(refr, tintC, tintA);

    float a = alphaMask;
    return float4(saturate(outRGB) * a, a); // premultiplied for the composition surface
}
";
}
