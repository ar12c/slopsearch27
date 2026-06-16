using System.Numerics;
using System.Runtime.InteropServices;
using System.IO;
using System.Diagnostics;
using Windows.UI.Composition;
using WinRT;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.D3DCompiler;
using D2D = Vortice.Direct2D1;
using D2DEffects = Vortice.Direct2D1.Effects;

using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Render;

/// <summary>
/// Renders a LIVE liquid-glass pill: captures the desktop behind the overlay via
/// <see cref="BackdropSource"/> (WGC), crops the region under the pill, runs a
/// blur + saturation (+ optional edge displacement) effect graph in Direct2D, then
/// overlays the dark glass tint and specular rim. The result is presented through a
/// composition swapchain bridged into the system <see cref="Compositor"/>.
///
/// <see cref="Initialize"/> sets up the GPU pipeline; <see cref="RenderFrame"/> is
/// called each compositor tick to refresh the refraction from the live desktop.
/// </summary>
internal sealed class GlassRenderer : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly IntPtr _hwnd;
    private readonly int _cropOffsetX;  // pill's offset inside the (padded) window, px
    private readonly int _cropOffsetY;

    private ID3D11Device? _d3dDevice;
    private IDXGIDevice? _dxgiDevice;
    private IDXGIFactory2? _dxgiFactory;
    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;   // for frame-latency waitable pacing

    private D2D.ID2D1Device? _d2dDevice;
    private D2D.ID2D1DeviceContext? _d2dContext;

    // ---- Custom HLSL refraction pass (D3D11) ----------------------------------
    // The blurred backdrop is produced in D2D into _blurTex, then a fullscreen-triangle
    // pixel shader samples it (chromatic dispersion + edge lensing + specular) and writes
    // the swapchain backbuffer RTV directly. D2D no longer touches the backbuffer.
    private ID3D11DeviceContext? _d3dContext;
    private ID3D11Texture2D? _cropTex;           // pill-sized desktop crop (RT|SRV)
    private ID3D11Texture2D? _blurTex;           // blurred+saturated backdrop (RT|SRV)
    private D2D.ID2D1Bitmap1? _cropTarget;       // D2D target wrapping _cropTex (effect source)
    private ID3D11RenderTargetView? _cropRtv;    // RTV over _cropTex, to clear it before a partial (near-border) crop
    private D2D.ID2D1Bitmap1? _blurTarget;       // D2D target wrapping _blurTex (effect dest)
    private D2D.ID2D1Bitmap1? _backbufferTarget; // D2D target wrapping swapchain buffer 0 (overlay)

    // Render-cost probe: accumulates the CPU time spent building each live frame (the work the
    // vsync-blocking Present excludes), logged every 60 frames. This is how stale the latched
    // capture gets before we hand the frame to the compositor — smaller = fresher glass.
    private long _renderTicksAccum;
    private int _renderSamples;
    private ID3D11ShaderResourceView? _blurSrv;  // SRV over _blurTex (t0), cached
    private ID3D11RenderTargetView? _backbufferRtv;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _paramsBuffer;
    private ID3D11SamplerState? _sampler;
    private bool _shaderReady;

    // ---- Offscreen capture (for screenshots; the overlay is WDA_EXCLUDEFROMCAPTURE
    //      so the OS snipping tools cannot see it). The glass is re-rendered into an
    //      owned texture, then composited over the sharp desktop crop on the CPU and
    //      written to a BMP. Created lazily on the first SaveCompositeBmp call.
    private ID3D11Texture2D? _captureTex;        // glass rendered here (RT|SRV)
    private ID3D11RenderTargetView? _captureRtv;
    private ID3D11Texture2D? _glassStaging;      // CPU-readable copy of _captureTex
    private ID3D11Texture2D? _cropStaging;       // CPU-readable copy of _cropTex
    private long _dumpCount;

    // Live-capture pipeline (cached across frames for performance).
    private BackdropSource? _backdrop;
    // Owned copy of the most recent full-monitor capture. WGC is change-driven (no frames
    // while the desktop is static), so we cache the latest capture and re-crop/re-render from
    // it every tick — otherwise dragging the pill over unchanging content freezes the glass.
    private ID3D11Texture2D? _monitorCacheTex;
    private bool _haveCache;
    private D2DEffects.GaussianBlur? _blur;
    private D2DEffects.Saturation? _saturation;

    // ---- Dismiss blur pass (offscreen) ---------------------------------------
    // During the dismiss animation only, the shader + overlay render into _composeTex
    // instead of straight to the backbuffer; a D2D GaussianBlur then draws _composeTex
    // into the backbuffer at the current σ. While DismissBlurSigma <= epsilon the
    // present path is unchanged (shader writes the backbuffer directly).
    private ID3D11Texture2D? _composeTex;            // full composite (RT|SRV)
    private ID3D11RenderTargetView? _composeRtv;     // RTV over _composeTex (shader pass dest)
    private D2D.ID2D1Bitmap1? _composeTarget;        // D2D target over _composeTex (overlay dest + blur input)
    private D2DEffects.GaussianBlur? _dismissBlur;   // blurs _composeTarget -> backbuffer on dismiss

    // Foreground: "Search or Ask" text + prismatic caret + mic glyph, drawn (D2D/DWrite)
    // over the finished glass each frame.
    private ForegroundOverlay? _overlay;

    // Current query text + caret index, updated by the host each call to RenderFrame.
    // Stored as fields so DrawOverlay (called deep in the render path) can use them
    // without threading parameters through every private helper.
    private string _queryText  = string.Empty;
    private int    _caretIndex = 0;

    // Current answer rows (Task 4), latched each RenderFrame the same way as the query text.
    // Empty when idle. The renderer never mutates these — they are owned by the view model.
    private IReadOnlyList<RenderRow> _answerRows = Array.Empty<RenderRow>();

    // Current text selections, latched each RenderFrame. Query selection is a [start,end) index
    // pair in _queryText (-1 / equal = none); answer selection spans rows (null = none). Settings
    // selection rides inside SettingsViewState.
    private int _querySelStart = -1;
    private int _querySelEnd = -1;
    private AnswerSelection? _answerSel;

    private bool _drawnOnce;
    private long _presentCount;

    // ---- Task 5: loading-animation clock -------------------------------------
    // Started once at construction; never reset. Each frame we read Elapsed.TotalSeconds
    // and pass the value to OrbLoader.Compute (via DrawLookingContent) to drive the
    // 6-orb cluster swap animation. Deterministic, allocation-free per frame.
    private readonly Stopwatch _spinClock = Stopwatch.StartNew();

    // ---- Tunables (cbuffer Params; defaults per the Liquid Glass brief) -------
    public float CornerRadiusMax = 9999f; // no cap; corner radius is always height/2 -> full capsule
    public float CornerN = 2.0f;          // 2 = true circular corners -> capsule (circle + rectangle)
    public float EdgeRadius = 36f;        // rounded-edge fillet radius (px): the flat top ROUNDS OVER to the rim over this radius. Auto-clamped to half the short side, so a big value = a fully rounded glass cross-section (capsule/rod)
    public float DispStrength = 50f;      // refraction strength: how far (px) the Snell-bent ray walks across the glass thickness — higher = thicker glass / stronger edge wrap
    public float ChromaSpread = 0.22f;    // per-channel dispersion at the rim (prismatic refraction fringe)
    public float SpecStrength = 0.0f;     // unused — no reflection
    public float SpecPower = 26f;         // unused
    public float Sheen = 0.0f;            // unused
    public float EdgeDark = 0.20f;        // faint bevel-band darkening (glass thickness — absorption, not a reflection)
    public float AdaptStrength = 0.20f;   // content-adaptive tint amount (gentle)
    public Vector2 LightDir = new(-0.55f, -0.83f); // unused — no reflection
    public float Magnify = 0.0f;          // no whole-panel magnification — the centre samples the backdrop 1:1; only the rounded edges refract
    public float Frost = 0.05f;           // faint frosted veil so the body reads as glass, not a bare lens
    // Light, mostly-clear glass tint so the refracted backdrop reads THROUGH the pane (liquid
    // glass), top slightly cooler/brighter than the foot. Low alpha = clear, not a dark slab.
    public Vector3 TintTop = new(0.88f, 0.90f, 0.96f); // faint cool-white head
    public float TintTopA = 0.06f;        // clear glass — backdrop refracts through
    public Vector3 TintBottom = new(0.82f, 0.84f, 0.90f); // faint cool-white foot
    public float TintBottomA = 0.03f;     // even clearer foot
    public float Iridescence = 0.0f;      // unused
    public float FresnelStrength = 0.0f;  // unused — no rim bead / reflection
    public float FresnelPower = 6.0f;     // unused
    // Rounded-glass refraction is modelled with a true circular fillet + Snell's law (see
    // RefractionShader). IOR is the glass refractive index (~1.5 = common glass; higher =
    // stronger bend). The critical angle bounds the bend at the rim, so there is no fold.
    public float IOR = 1.5f;

    public float TopShade = 1.0f;         // black->transparent top gradient: solid black at the top, clear by 80% of the height

    // ---- Merged-body geometry (Task 5: smin of two superellipse SDFs) ---------
    // The shader evaluates sdBody = smin(pill squircle, card squircle) in render-target pixel
    // space with the origin at the RT center (matches the existing px = uv*PillSize basis).
    // The host sets the pill/card centers + half-extents each frame via SetBodyGeometry; these
    // tunables fix the card's shape and the blend so they can be adjusted later. Animation of
    // kBlend / the split is Task 6 — this task is a hard on/off gate.
    public float CornerExponent = 2.0f;   // 2 = circular corners (matches the CSS demo's border-radius): pill = true capsule, card = clean 46px arcs. (~4-5 would be an Apple squircle.)
    public float CardCornerRadius = 46f;  // card corner radius (px) — softer, larger than the pill rim
    // §13.4: neck intentionally disabled — pill and card render as two DISJOINT clean bodies
    // with no smooth-union bridge / side-notch. Both values collapse smin() to plain min()
    // via the max(kBlend, 1e-3) floor in sdBody. The smin/sdBody HLSL code is kept intact
    // because Task 6 (morph animation) will re-introduce a controlled blend.
    public float KBlendOpen = 0f;          // 0 => max(0,1e-3)=1e-3 => smin degenerates to min; no neck when card is shown
    public float KBlendClosed = 0f;        // 0 => same; only the pill renders when idle

    // Per-frame body state, set by the host before each RenderFrame via SetBodyGeometry.
    // Defaults: pill centered (legacy behaviour), card collapsed offscreen, gate off.
    private Vector2 _cPill;
    private Vector2 _bPill;
    private Vector2 _cCard = new(0f, 100000f); // far offscreen until the host places it
    private Vector2 _bCard = Vector2.Zero;     // zero-size = absent
    private float _kBlend = 1f;
    private float _cardOpen = 0f;
    // Card corner radius for THIS frame (px). Task 6 animates the morph 22px-equiv -> 46px, so
    // the radius is now per-frame state rather than the fixed CardCornerRadius tunable.
    // Initialised to the tunable so any caller using the legacy 5-arg overload still gets 46px.
    private float _cardCornerRadius = 46f;

    // ---- Morph seam for Tasks 5 (Looking content) & 6 (per-row reveal) --------
    // lookToAnswer: 0 while the small "Looking into it…" pill is shown, advancing to 1 as the
    // card morphs into the answer panel. The foreground overlay reads it to crossfade the
    // "Looking into it…" content out (opacity 1->0) and the answer content in (0->1). Exposed
    // read-only; written each frame by SetBodyGeometry.
    public float LookToAnswer { get; private set; }
    // True while the card region is in the Looking OR morph phase (i.e. the small pill is or was
    // just visible and has not fully become the answer panel). Lets the overlay decide whether to
    // draw the spinner/label at all. Exposed for Task 5.
    public bool InLookingPhase { get; private set; }

    // ---- Task 8: settings panel draw seam --------------------------------------
    // The host sets these before each RenderFrame. When SettingsMode is true, DrawOverlay draws the
    // settings panel into the card rect (skipping the answer rows + Looking content); otherwise it
    // behaves exactly as before.
    public bool SettingsMode { get; set; }
    public ForegroundOverlay.SettingsView SettingsViewState { get; set; }

    /// <summary>
    /// Gaussian σ (px) for the whole-overlay dismiss blur. 0 (the default) means "not
    /// dismissing" — the present path writes the backbuffer directly with no extra cost.
    /// The host ramps this 0 → ~12 over the dismiss animation. See the open/dismiss design spec.
    /// </summary>
    public float DismissBlurSigma { get; set; }

    /// <summary>
    /// Open-pop geometry scale (1 = settled, the default). The host ramps it 1.2 → 1 over the open
    /// animation. Unlike a Composition Visual.Scale (which magnifies the rendered glass bitmap), this
    /// scales the pill SDF + corner radius (in <see cref="UpdateParamsBuffer"/>) and the foreground
    /// overlay (in <see cref="DrawOverlay"/>) about the pill centre, so the shader renders true liquid
    /// glass at every size. At 1f the present path is unchanged.
    /// </summary>
    public float OpenScale { get; set; } = 1f;

    /// <summary>Label drawn on the loading pill ("Looking into it" → "Working"). Set by the host
    /// each frame; defaults to the initial label so the renderer is correct without the host.</summary>
    public string LookingLabelText { get; set; } = "Looking into it";

    // ---- Task 8: answered-panel layout (macOS) ---------------------------------
    // In the Answered/Streaming/Error states the live query field relocates from the top pill to an
    // "Ask" follow-up bar pinned to the card BOTTOM, the submitted question shows as a bold title at
    // the card TOP, and the answer rows sit between them. The host sets these each frame; when
    // AnswerLayout is false the overlay behaves exactly as before (live field == top pill).
    /// <summary>True while the answer card owns the live query field (bottom "Ask" bar + title).</summary>
    public bool AnswerLayout { get; set; }
    /// <summary>The submitted question, drawn as the bold card title when <see cref="AnswerLayout"/>.</summary>
    public string Title { get; set; } = string.Empty;

    // The bottom "Ask" bar rect in TARGET px, computed in DrawOverlay from the live card rect so the
    // hit-test (HitTestQuery) maps to exactly what was drawn. Valid only while _askBarActive is true.
    private bool _askBarActive;
    private float _askBarLeftPx, _askBarTopPx, _askBarWidthPx, _askBarHeightPx;
    // The rows-top actually used by the last DrawAnswerRows (title-offset when AnswerLayout is on).
    // HitTestAnswer reads this so click-to-place matches what was drawn. Seeded from _rowsTopPx.
    private float _rowsTopDrawnPx;

    /// <summary>The paperclip/attach button's rect in TARGET px (valid after a Draw). Exposed for
    /// future file-picker wiring (Task 5); a later task will hit-test this to open the file picker.
    /// Default (all-zero) until the overlay has drawn.</summary>
    public Vortice.RawRectF AttachRectPx => _overlay?.AttachRect ?? default;

    /// <summary>
    /// The pending attachments to draw as chips above the Ask bar (filename + image/text kind). Set
    /// by the host each frame from <c>SpotlightViewModel.Attachments</c>. The renderer reserves a chip
    /// row above the Ask bar when this is non-empty and draws the chips in <see cref="DrawOverlay"/>.
    /// Empty (the default) draws no chips and clears the chip hit rects.
    /// </summary>
    public IReadOnlyList<(string name, bool isImage)> Attachments { get; set; }
        = Array.Empty<(string, bool)>();

    /// <summary>The per-chip ✕ remove hit rects in TARGET px (index == attachment index), valid after
    /// a Draw. Host hit-tests these to remove an attachment. Empty when no chips are drawn.</summary>
    public IReadOnlyList<Vortice.RawRectF> AttachChipRemoveRectsPx
        => _overlay?.AttachChipRemoveRects ?? Array.Empty<Vortice.RawRectF>();

    /// <summary>Close (✕) button rect in TARGET px (valid after a Draw). Host hit-tests this.</summary>
    public Vortice.RawRectF CloseRectPx => _overlay?.CloseRect ?? default;
    /// <summary>Settings (⚙ gear) button rect in TARGET px (valid after a Draw). Host hit-tests this.</summary>
    public Vortice.RawRectF SettingsRectPx => _overlay?.SettingsRect ?? default;

    /// <summary>
    /// The pill height (TARGET px) the overlay keys its settings layout off — the SAME
    /// <c>round(_pillHeightPx)</c> value <see cref="DrawOverlay"/> passes to
    /// <see cref="ForegroundOverlay.DrawSettingsPanel"/>. The host hit-test consumes this (not its own
    /// stored pill height) so draw + hit-test share one source.
    /// </summary>
    public int SettingsPillHeightPx => (int)MathF.Round(_pillHeightPx > 0 ? _pillHeightPx : _height);

    /// <summary>
    /// The current card rect in TARGET px (top-left origin), derived from the shader-basis card
    /// center/half-extents. The host uses it to hit-test the settings model list. Width/height are
    /// zero when the card is collapsed.
    /// </summary>
    public (float left, float top, float width, float height) CardRectPx
    {
        get
        {
            float halfW = _width * 0.5f;
            float halfH = _height * 0.5f;
            float left = (_cCard.X + halfW) - _bCard.X;
            float top  = (_cCard.Y + halfH) - _bCard.Y;
            return (left, top, _bCard.X * 2f, _bCard.Y * 2f);
        }
    }

    // Pill placement in TARGET (top-left origin) pixels, derived from the window-centre-origin
    // geometry passed to SetBodyGeometry. The foreground overlay (query text + caret + mic, and
    // the answer rows) is drawn relative to these so it tracks the pill after the window grew.
    private float _pillLeftPx;
    private float _pillTopPx;
    private float _pillWidthPx;
    private float _pillHeightPx;        // GROWN pill height (px) — drives the glass/background geometry only
    private float _pillBaseHeightPx;    // BASE single-line height (px) — the overlay sizes fonts/padding/icons off this
    private float _rowsTopPx;   // y (target px) where the first answer row is drawn (inside the card)

    /// <summary>
    /// The nominal single-line pill height in px. The overlay (query text, caret, mic/gear, answer
    /// rows) is always sized against this so fonts/padding/icons stay constant as the pill grows
    /// taller to fit a wrapped multi-line query. Set once by the host. Falls back to the grown
    /// height when never set (legacy callers).
    /// </summary>
    public float PillBaseHeightPx { get => _pillBaseHeightPx; set => _pillBaseHeightPx = value; }

    /// <summary>
    /// Legacy 5-arg seam (hard on/off). Kept so older callers compile; it forwards to the
    /// animated overload with a full-open card (cardOpen 1 / lookToAnswer 1 / fixed
    /// <see cref="CardCornerRadius"/>) when shown, or a fully-collapsed card when hidden.
    /// New code (the CompositorHost phase machine) should call the animated overload below.
    /// </summary>
    public void SetBodyGeometry(Vector2 pillCenter, Vector2 pillHalf,
                                Vector2 cardCenter, Vector2 cardHalf, bool cardShown)
    {
        if (cardShown)
            SetBodyGeometry(pillCenter, pillHalf, cardCenter, cardHalf,
                            CardCornerRadius, cardOpen: 1f, lookToAnswer: 1f, inLookingPhase: false);
        else
            SetBodyGeometry(pillCenter, pillHalf,
                            new Vector2(0f, 100000f), Vector2.Zero,
                            CardCornerRadius, cardOpen: 0f, lookToAnswer: 0f, inLookingPhase: false);
    }

    /// <summary>
    /// Sets the ANIMATED merged-body geometry for the next frame, in render-target pixels with
    /// the ORIGIN AT THE RT CENTER (the same basis the shader uses: p = uv*PillSize - PillSize/2).
    ///
    /// <para>The CompositorHost phase machine (Task 6) feeds eased values every frame:</para>
    /// <list type="bullet">
    ///   <item><paramref name="cardCenter"/>/<paramref name="cardHalf"/> — the card rect for this
    ///     frame. During the Looking-entrance the rect is the small "Looking into it…" pill
    ///     (~172x40 equiv, scaled .55->1); during the morph it widens to full width and grows
    ///     downward. The caller is responsible for keeping the TOP edge anchored (top-center
    ///     origin) by moving the center as the half-height changes.</item>
    ///   <item><paramref name="cardCornerRadius"/> — animated corner radius (px). The morph eases
    ///     it from the looking-pill radius (~20px) to <see cref="CardCornerRadius"/> (46px).</item>
    ///   <item><paramref name="cardOpen"/> — 0..1 card-content gate, fed to the shader cbuffer.
    ///     0 when fully collapsed/idle, 1 once the card body is present (pill or answer).</item>
    ///   <item><paramref name="lookToAnswer"/> — 0 (looking) .. 1 (answer) crossfade for the
    ///     overlay (Task 5).</item>
    ///   <item><paramref name="inLookingPhase"/> — true while the looking pill / morph is active,
    ///     so the overlay knows to draw the spinner+label (Task 5).</item>
    /// </list>
    /// When <paramref name="cardOpen"/> is 0 AND the half-extents are zero, the card is treated as
    /// absent (collapsed offscreen, smin contribution negligible) so only the pill renders.
    /// </summary>
    public void SetBodyGeometry(Vector2 pillCenter, Vector2 pillHalf,
                                Vector2 cardCenter, Vector2 cardHalf,
                                float cardCornerRadius, float cardOpen,
                                float lookToAnswer, bool inLookingPhase)
    {
        _cPill = pillCenter;
        _bPill = pillHalf;

        // Cache the pill rect in TARGET (top-left origin) px for the foreground overlay. The
        // shader basis is window-centre origin, so add half the render-target size back.
        float halfW = _width * 0.5f;
        float halfH = _height * 0.5f;
        _pillWidthPx = pillHalf.X * 2f;
        _pillHeightPx = pillHalf.Y * 2f;
        _pillLeftPx = (pillCenter.X + halfW) - pillHalf.X;
        _pillTopPx = (pillCenter.Y + halfH) - pillHalf.Y;
        // Answer rows begin just inside the card's top. The card top moves as it grows downward;
        // recompute it from the live card rect so rows stay anchored to the (animated) top edge.
        float cardTopPx = (cardCenter.Y + halfH) - cardHalf.Y;
        // Top inset uses the SAME fraction as the answer text's left inset (ForegroundOverlay.
        // AnswerPadFrac) so the model's response has equal top and left padding inside the card.
        // Uses the BASE pill height so the inset is constant regardless of query-driven pill growth.
        float baseHForRows = _pillBaseHeightPx > 0 ? _pillBaseHeightPx : _pillHeightPx;
        _rowsTopPx = cardTopPx + baseHForRows * ForegroundOverlay.AnswerPadFrac;

        // A card with effectively zero area is "absent": collapse it far offscreen so its smin
        // contribution is negligible and clamp the gate off. This is the idle / fully-collapsed
        // state — only the pill renders. (Guards divide-by-nothing in the shader's SDF too.)
        bool absent = cardOpen <= 0f && cardHalf.X <= 0.5f && cardHalf.Y <= 0.5f;
        if (absent)
        {
            _cCard = new Vector2(0f, 100000f);
            _bCard = Vector2.Zero;
            _kBlend = KBlendClosed;
            _cardOpen = 0f;
        }
        else
        {
            _cCard = cardCenter;
            _bCard = cardHalf;
            _kBlend = KBlendOpen;
            _cardOpen = cardOpen < 0f ? 0f : (cardOpen > 1f ? 1f : cardOpen);
        }

        // Animated corner radius (never the fixed tunable). Clamp to a sane floor and to half the
        // card's short side so the squircle stays well-formed as the card collapses.
        float rMax = MathF.Max(1f, MathF.Min(_bCard.X, _bCard.Y));
        _cardCornerRadius = MathF.Max(1f, MathF.Min(cardCornerRadius, rMax));

        LookToAnswer = lookToAnswer < 0f ? 0f : (lookToAnswer > 1f ? 1f : lookToAnswer);
        InLookingPhase = inLookingPhase;
    }

    /// <summary>
    /// Mirrors the HLSL <c>cbuffer Params</c> exactly (16-byte register packing). Each
    /// comment marks a float4 (16-byte) boundary so the layout stays verifiable by eye.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RefractionParams
    {
        public Vector2 PillSize;     // row 0: .xy
        public float CornerRadius;   // row 0: .z
        public float CornerN;        // row 0: .w
        public float EdgeRadius;     // row 1: .x
        public float DispStrength;   // row 1: .y
        public float ChromaSpread;   // row 1: .z
        public float SpecStrength;   // row 1: .w
        public float SpecPower;      // row 2: .x
        public float Sheen;          // row 2: .y
        public float EdgeDark;       // row 2: .z
        public float AdaptStrength;  // row 2: .w
        public Vector2 LightDir;     // row 3: .xy
        public float Magnify;        // row 3: .z
        public float Frost;          // row 3: .w
        public Vector3 TintTop;      // row 4: .xyz
        public float TintTopA;       // row 4: .w
        public Vector3 TintBottom;   // row 5: .xyz
        public float TintBottomA;    // row 5: .w
        public float Iridescence;     // row 6: .x
        public float FresnelStrength; // row 6: .y
        public float FresnelPower;    // row 6: .z
        public float IOR;            // row 6: .w
        public float TopShade;        // row 7: .x
        public float rPill;           // row 7: .y  (pill corner radius, px)
        public float rCard;           // row 7: .z  (card corner radius, px)
        public float nCorner;         // row 7: .w  (superellipse exponent, both blobs)
        public Vector2 cPill;         // row 8: .xy (pill center, px; origin = RT center)
        public Vector2 bPill;         // row 8: .zw (pill half-extents, px)
        public Vector2 cCard;         // row 9: .xy (card center, px; origin = RT center)
        public Vector2 bCard;         // row 9: .zw (card half-extents, px)
        public float kBlend;          // row 10: .x (smooth-union blend radius, px)
        public float cardOpen;        // row 10: .y (0..1 card-content gate)
        public Vector2 _pad0;         // row 10: .zw
    }

    public ICompositionSurface Surface { get; private set; } = null!;

    /// <summary>
    /// Win32 handle the host message loop waits on to pace rendering to the compositor's
    /// vsync clock (the swapchain's frame-latency waitable object). <see cref="IntPtr.Zero"/>
    /// if the waitable object could not be created (host falls back to a timer).
    /// </summary>
    public IntPtr FrameLatencyWaitableHandle { get; private set; }

    public GlassRenderer(int width, int height, IntPtr hwnd, int cropOffsetX = 0, int cropOffsetY = 0)
    {
        _width = width;
        _height = height;
        _hwnd = hwnd;
        _cropOffsetX = cropOffsetX;
        _cropOffsetY = cropOffsetY;
    }

    /// <summary>
    /// Builds the D3D11 device, composition swapchain, Direct2D target, the cached effect
    /// graph, and starts desktop capture. Does NOT draw — call <see cref="RenderFrame"/>.
    /// </summary>
    public void Initialize(Compositor compositor)
    {
        CreateDeviceAndSwapChain();
        CreateD2DDevice();
        CreateBackbufferRtv();
        CreatePrivateTextures();
        CreateEffectGraph();
        CreateDismissBlurResources();
        TryCreateShaderPass();

        try
        {
            _overlay = new ForegroundOverlay();
            _overlay.Initialize(_d2dContext!);
            Log("ForegroundOverlay initialized (Search-or-Ask text + caret + mic).");
        }
        catch (Exception ex)
        {
            _overlay = null;
            Log($"ForegroundOverlay init failed ({ex.Message}); rendering glass without foreground.");
        }

        _backdrop = new BackdropSource(_dxgiDevice!, _hwnd);
        try
        {
            _backdrop.Start();
        }
        catch (Exception ex)
        {
            Log($"BackdropSource.Start() failed ({ex.Message}); falling back to static gradient.");
        }

        Surface = CreateCompositionSurface(compositor);
        Log("GlassRenderer initialized: live-capture pipeline ready, bridged to ICompositionSurface.");
    }

    private void CreateDeviceAndSwapChain()
    {
        var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        var result = D3D11.D3D11CreateDevice(
            adapter: null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out _d3dDevice);
        result.CheckError();
        Log("D3D11 hardware device created (BgraSupport).");

        _d3dContext = _d3dDevice!.ImmediateContext;

        // The shared device is written by the WGC capture engine on its own worker thread
        // (BackdropSource uses a free-threaded frame pool) while this immediate context reads
        // those frames on the render thread. Turn on D3D11 multithread protection so concurrent
        // access to the device/context is serialized internally (no corruption / debug-layer
        // CORRUPTED_MULTITHREADING). Cheap; the flag persists on the context after we release
        // the wrapper.
        using (var mt = _d3dContext.QueryInterface<ID3D11Multithread>())
            mt.SetMultithreadProtected(true);

        _dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();

        using var adapter = _dxgiDevice.GetAdapter();
        _dxgiFactory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
            // Frame-latency waitable object: lets the render loop pace itself to the
            // compositor's vsync clock (match the display refresh rate) with low latency.
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };

        _swapChain = _dxgiFactory.CreateSwapChainForComposition(_d3dDevice!, desc);

        // Cap buffered present latency to a single frame (DXGI defaults to up to 3), and grab
        // the waitable handle the host loop blocks on so live content tracks the refresh rate.
        _swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        _swapChain2.MaximumFrameLatency = 1;
        FrameLatencyWaitableHandle = _swapChain2.FrameLatencyWaitableObject;
        Log($"Composition swapchain created {_width}x{_height} (B8G8R8A8 premultiplied, flip-sequential, frame-latency waitable; max latency 1).");
    }

    private void CreateD2DDevice()
    {
        _d2dDevice = D2D.D2D1.D2D1CreateDevice(_dxgiDevice!, null);
        _d2dContext = _d2dDevice.CreateDeviceContext(D2D.DeviceContextOptions.None);
        Log("Direct2D device + context created (no swapchain target; D2D renders into _blurTex only).");
    }

    /// <summary>
    /// The final composite is written by the custom pixel shader straight into the
    /// swapchain backbuffer's RTV — D2D no longer draws here.
    /// </summary>
    private void CreateBackbufferRtv()
    {
        using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _backbufferRtv = _d3dDevice!.CreateRenderTargetView(backBuffer);

        // Cache a D2D target bitmap over the SAME backbuffer. With the flip model, buffer 0 is
        // stable for the swapchain's lifetime (it's why the RTV above is created once), so this
        // never needs recreating. The foreground overlay draws into it every frame; building it
        // once removes a per-frame GetBuffer + CreateBitmapFromDxgiSurface allocation from the
        // hot path, so the frame is submitted sooner and the latched capture stays fresher.
        using var backSurface = _swapChain!.GetBuffer<IDXGISurface>(0);
        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target | D2D.BitmapOptions.CannotDraw,
        };
        _backbufferTarget = _d2dContext!.CreateBitmapFromDxgiSurface(backSurface, bmpProps);
        Log("Backbuffer ID3D11RenderTargetView + cached D2D overlay target created.");
    }

    /// <summary>
    /// Two private pill-sized textures, both RenderTarget|ShaderResource so D2D can draw
    /// into them and the shader can sample them: _cropTex (raw desktop crop) and _blurTex
    /// (the blurred/saturated backdrop the refraction shader samples at t0).
    /// </summary>
    private void CreatePrivateTextures()
    {
        var texDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        _cropTex = _d3dDevice!.CreateTexture2D(texDesc);
        _blurTex = _d3dDevice!.CreateTexture2D(texDesc);

        // RTV over _cropTex so a near-border (partial) crop can clear the uncovered region to
        // transparent first, rather than leaving last frame's desktop in the off-monitor strip.
        _cropRtv = _d3dDevice!.CreateRenderTargetView(_cropTex);

        // Cache the SRV over _blurTex (stable for the renderer's lifetime).
        _blurSrv = _d3dDevice!.CreateShaderResourceView(_blurTex);

        // Wrap both textures as D2D target bitmaps so the effect chain can read _cropTex
        // and write its output into _blurTex.
        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target,
        };
        using (var cropSurf = _cropTex.QueryInterface<IDXGISurface>())
            _cropTarget = _d2dContext!.CreateBitmapFromDxgiSurface(cropSurf, bmpProps);
        using (var blurSurf = _blurTex.QueryInterface<IDXGISurface>())
            _blurTarget = _d2dContext!.CreateBitmapFromDxgiSurface(blurSurf, bmpProps);

        Log($"_cropTex/_blurTex created {_width}x{_height} (RT|SRV, B8G8R8A8); blur SRV cached.");
    }

    private void CreateEffectGraph()
    {
        var ctx = _d2dContext!;

        _blur = new D2DEffects.GaussianBlur(ctx) { StandardDeviation = 1f };
        _saturation = new D2DEffects.Saturation(ctx) { Value = 1.5f };

        // chain: _cropTarget -> blur -> saturation -> (drawn into _blurTex)
        _blur.SetInput(0, _cropTarget, true);
        _saturation.SetInput(0, _blur.Output, true);

        Log("Effect graph built (backdrop blur σ=1, saturation 1.5; output -> _blurTex).");
    }

    /// <summary>
    /// Creates the offscreen composite texture (RTV + D2D target) and the dedicated GaussianBlur
    /// used only during the dismiss animation. Built once; the blur's input is the compose target
    /// (stable for the renderer's lifetime), so per-frame work is just setting σ and DrawImage.
    /// </summary>
    private void CreateDismissBlurResources()
    {
        var texDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        _composeTex = _d3dDevice!.CreateTexture2D(texDesc);
        _composeRtv = _d3dDevice!.CreateRenderTargetView(_composeTex);

        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target,
        };
        using (var composeSurf = _composeTex.QueryInterface<IDXGISurface>())
            _composeTarget = _d2dContext!.CreateBitmapFromDxgiSurface(composeSurf, bmpProps);

        // The blur reads the compose target and is drawn into the backbuffer during dismiss.
        _dismissBlur = new D2DEffects.GaussianBlur(_d2dContext!) { StandardDeviation = 0f };
        _dismissBlur.SetInput(0, _composeTarget, true);

        Log($"Dismiss blur resources created ({_width}x{_height}; compose RT|SRV + GaussianBlur).");
    }

    /// <summary>
    /// Compiles the embedded HLSL (vs_5_0 + ps_5_0) at runtime and builds the shader,
    /// constant buffer, and linear-clamp sampler. On compile failure, logs the error blob
    /// and leaves <see cref="_shaderReady"/> false so <see cref="RenderFrame"/> stays on
    /// the legacy D2D composite path instead of crashing.
    /// </summary>
    private void TryCreateShaderPass()
    {
        try
        {
            Compiler.Compile(RefractionShader.Hlsl, "VS", "RefractionShader.hlsl", "vs_5_0",
                out Blob vsBlob, out Blob vsErr);
            if (vsBlob is null)
            {
                Log($"VS compile FAILED: {vsErr?.AsString()}");
                vsErr?.Dispose();
                return;
            }
            vsErr?.Dispose();

            Compiler.Compile(RefractionShader.Hlsl, "PS", "RefractionShader.hlsl", "ps_5_0",
                out Blob psBlob, out Blob psErr);
            if (psBlob is null)
            {
                Log($"PS compile FAILED: {psErr?.AsString()}");
                psErr?.Dispose();
                vsBlob.Dispose();
                return;
            }
            psErr?.Dispose();

            _vertexShader = _d3dDevice!.CreateVertexShader(vsBlob.AsBytes());
            _pixelShader = _d3dDevice!.CreatePixelShader(psBlob.AsBytes());
            vsBlob.Dispose();
            psBlob.Dispose();

            // Dynamic constant buffer, updated each frame (80 bytes -> multiple of 16).
            int cbSize = Marshal.SizeOf<RefractionParams>();
            _paramsBuffer = _d3dDevice!.CreateBuffer(new BufferDescription
            {
                ByteWidth = (uint)cbSize,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer,
                CPUAccessFlags = CpuAccessFlags.Write,
            });

            _sampler = _d3dDevice!.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            });

            _shaderReady = true;
            Log($"HLSL refraction shaders compiled OK (vs_5_0/ps_5_0); cbuffer {cbSize}B, linear-clamp sampler ready.");
        }
        catch (Exception ex)
        {
            _shaderReady = false;
            Log($"Shader pass setup threw ({ex.Message}); falling back to legacy D2D composite.");
        }
    }

    /// <summary>
    /// Refreshes the glass from the live desktop. Called every compositor tick. The latest
    /// capture is cached in an owned texture; the pill region is re-cropped and re-rendered
    /// EVERY tick (even with no new capture frame) so the glass tracks the moving pill over a
    /// static desktop. Falls back to the static gradient until the first frame arrives.
    /// </summary>
    /// <summary>
    /// Refreshes the glass from the live desktop. Called every compositor tick.
    /// </summary>
    /// <param name="queryText">Current buffer text from <c>TextInputField.Text</c>; empty = show placeholder.</param>
    /// <param name="caretIndex">Insertion-point index within <paramref name="queryText"/>.</param>
    /// <param name="answerRows">Streamed answer rows to draw below the pill (empty when idle).</param>
    public void RenderFrame(string queryText = "", int caretIndex = 0,
                            IReadOnlyList<RenderRow>? answerRows = null,
                            int querySelStart = -1, int querySelEnd = -1,
                            AnswerSelection? answerSel = null)
    {
        // Cache the text state so DrawOverlay can use it without passing through every helper.
        _queryText  = queryText;
        _caretIndex = caretIndex;
        _answerRows = answerRows ?? Array.Empty<RenderRow>();
        _querySelStart = querySelStart;
        _querySelEnd = querySelEnd;
        _answerSel = answerSel;

        // Refresh the cached full-monitor capture if a new frame arrived.
        if (_backdrop is not null
            && _backdrop.TryGetLatestTexture(out ID3D11Texture2D? captured, out _, out _))
        {
            using (captured)
            {
                EnsureMonitorCache(captured!);
                _d3dContext!.CopyResource(_monitorCacheTex!, captured!);
                _haveCache = true;
            }
        }

        if (!_haveCache)
        {
            // No capture yet: draw the static fallback and present every tick so the vsync
            // wait loop stays paced (a no-op return would leave the waitable signalled and
            // busy-spin the host loop until the first frame arrives).
            DrawStaticFallback();
            Present();
            return;
        }

        // Re-crop the current pill region from the cached frame and re-render, so the glass
        // tracks the pill smoothly regardless of whether a fresh capture frame arrived.
        long t0 = Stopwatch.GetTimestamp();
        DrawLiveGlass(_monitorCacheTex!);
        RecordFrameTime(t0);   // CPU cost of building the frame; excludes the vsync-blocking Present
        Present();
    }

    /// <summary>
    /// Accumulates the CPU build cost of a live frame and logs the rolling average every 60
    /// frames. This is the window between latching the capture and submitting the frame — the
    /// part of end-to-end latency we control (the rest is the fixed compositor cycle).
    /// </summary>
    private void RecordFrameTime(long startTicks)
    {
        _renderTicksAccum += Stopwatch.GetTimestamp() - startTicks;
        if (++_renderSamples >= 60)
        {
            double avgMs = (double)_renderTicksAccum / Stopwatch.Frequency / _renderSamples * 1000.0;
            Log($"render build avg {avgMs:F2}ms over {_renderSamples} frames.");
            _renderTicksAccum = 0;
            _renderSamples = 0;
        }
    }

    /// <summary>
    /// Creates (or recreates, on a resolution/format change) the owned full-monitor texture
    /// that the latest WGC capture is copied into. Cropping reads from this cache so the
    /// refraction can be re-rendered every tick without a fresh capture frame.
    /// </summary>
    private void EnsureMonitorCache(ID3D11Texture2D captured)
    {
        var desc = captured.Description;
        if (_monitorCacheTex is not null)
        {
            var cur = _monitorCacheTex.Description;
            if (cur.Width == desc.Width && cur.Height == desc.Height && cur.Format == desc.Format)
                return;
            _monitorCacheTex.Dispose();
            _monitorCacheTex = null;
        }

        _monitorCacheTex = _d3dDevice!.CreateTexture2D(new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        Log($"monitor cache texture created {desc.Width}x{desc.Height} ({desc.Format}).");
    }

    private void DrawLiveGlass(ID3D11Texture2D capturedTexture)
    {
        // 1. Crop the pill region out of the full-monitor capture into _cropTex via a GPU
        //    copy. This guarantees _cropTex is SRV/RT-able regardless of the WGC frame's
        //    bind flags, and avoids wrapping the capture as a D2D bitmap.
        //
        //    The crop is kept WINDOW-ALIGNED: the captured pixel directly behind a window pixel
        //    lands at the same offset inside _cropTex. Near a screen edge the window extends off
        //    the monitor, so only the in-bounds part is copied — to the matching destination
        //    offset (dstX/dstY) — leaving the off-monitor strip cleared. (Clamping the box to the
        //    monitor instead, as before, slid the whole backdrop and the glass refracted shifted
        //    content near borders.)
        bool partial = ComputeSourceBox(capturedTexture, out Box srcBox, out int dstX, out int dstY);
        if (srcBox.Right > srcBox.Left && srcBox.Bottom > srcBox.Top)
        {
            if (partial && _cropRtv is not null)
                _d3dContext!.ClearRenderTargetView(_cropRtv, new Color4(0f, 0f, 0f, 0f));
            _d3dContext!.CopySubresourceRegion(_cropTex!, 0, (uint)dstX, (uint)dstY, 0, capturedTexture, 0, srcBox);
        }
        else if (_cropRtv is not null)
        {
            // Fully off-monitor (degenerate box): nothing valid to sample — clear to transparent.
            _d3dContext!.ClearRenderTargetView(_cropRtv, new Color4(0f, 0f, 0f, 0f));
        }

        // 2. Blur + saturation (D2D) from _cropTex -> _blurTex.
        var ctx = _d2dContext!;
        ctx.Target = _blurTarget;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));
        ctx.DrawImage(_saturation!.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceCopy);
        ctx.EndDraw();
        ctx.Target = null;

        // 3+4. Composite (refraction shader + foreground overlay). While dismissing, render
        //      into the offscreen compose target and gaussian-blur it into the backbuffer;
        //      otherwise write the backbuffer directly (unchanged hot path).
        bool dismiss = DismissBlurSigma > 0.05f && _shaderReady
                       && _composeTarget is not null && _composeRtv is not null;

        if (dismiss)
        {
            RunShaderPass(_composeRtv!);      // refraction -> _composeTex
            DrawOverlay(_composeTarget!);     // text/caret/rows/settings -> _composeTex

            var d2d = _d2dContext!;
            _dismissBlur!.StandardDeviation = DismissBlurSigma;
            d2d.Target = _backbufferTarget!;
            d2d.BeginDraw();
            d2d.Clear(new Color4(0f, 0f, 0f, 0f));
            d2d.DrawImage(_dismissBlur.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceCopy);
            d2d.EndDraw();
            d2d.Target = null;
        }
        else
        {
            // 3. Custom refraction pass writes the swapchain backbuffer directly.
            if (_shaderReady)
                RunShaderPass(_backbufferRtv!);
            else
                DrawLegacyComposite(); // shader compile failed -> safe D2D fallback

            // 4. Foreground (text + caret + mic) composited over the glass via D2D, into the cached
            //    backbuffer target (no per-frame surface wrap).
            DrawOverlay(_backbufferTarget!);
        }

        _drawnOnce = true;
    }

    /// <summary>
    /// Draws the foreground overlay (text + prismatic caret + mic) over whatever is already in
    /// the given D2D target (SourceOver). The live path passes the cached backbuffer target so
    /// no surface is wrapped per frame.
    /// </summary>
    private void DrawOverlay(D2D.ID2D1Bitmap1 target)
    {
        if (_overlay is null) return;

        _d2dContext!.Target = target;
        _d2dContext!.BeginDraw();

        // Open-pop: scale the whole overlay about the pill centre by OpenScale so the text/caret/
        // mic/gear track the glass (which the shader scales by the same factor). D2D re-rasterises
        // vector text under the transform, so it stays crisp at scale (no bitmap magnification).
        // At OpenScale == 1 this is the identity. Reset to identity before each EndDraw below.
        bool overlayScaled = MathF.Abs(OpenScale - 1f) > 0.001f;
        if (overlayScaled)
        {
            float pivotX = _pillLeftPx + _pillWidthPx * 0.5f;
            float pivotY = _pillTopPx + _pillHeightPx * 0.5f;
            _d2dContext!.Transform = System.Numerics.Matrix3x2.CreateScale(OpenScale, new Vector2(pivotX, pivotY));
        }
        // The overlay is drawn relative to the pill's top-left (the window is now larger than
        // the pill: pill at top-centre, card region below). Pass the pill rect + the answer-row
        // start (inside the card) so query text, caret, mic, and rows all track the pill.
        int pillW = (int)MathF.Round(_pillWidthPx > 0 ? _pillWidthPx : _width);
        // Overlay sizing uses the BASE single-line height so fonts/padding/icons stay constant while
        // the glass pill GROWS taller for a wrapped multi-line query (the grown height is drawn by
        // the shader, not here; the overlay measures its own wrapped content to fill the tall pill).
        int pillH = (int)MathF.Round(_pillBaseHeightPx > 0 ? _pillBaseHeightPx
                                     : (_pillHeightPx > 0 ? _pillHeightPx : _height));

        // Task 8 — answered-panel (macOS) layout: the live query field relocates from the top pill
        // to an "Ask" follow-up bar pinned to the card bottom, with the submitted question as a bold
        // title at the card top and the answer rows between them. Active only in Answered/Streaming/
        // Error (the host gates AnswerLayout), and only once the card actually has size — so the
        // empty top pill never flashes a placeholder above the answer.
        bool answerBar = AnswerLayout && !SettingsMode && _bCard.X > 0.5f && _bCard.Y > 0.5f;
        _askBarActive = answerBar;   // hit-test reads this to route clicks to the bottom bar

        if (!answerBar)
        {
            // Idle/Looking (and settings): the live field IS the top pill — unchanged path.
            _overlay.ActivePlaceholder = "Search or Ask";
            _overlay.Draw(_d2dContext!, pillW, pillH, _queryText, _caretIndex, _pillLeftPx, _pillTopPx,
                          _querySelStart, _querySelEnd);
        }

        if (SettingsMode)
        {
            // Settings mode: draw the panel into the (morphed) card rect and SKIP the answer rows
            // and the Looking content. The card rect is derived from the shader-basis card geometry.
            float halfW = _width * 0.5f;
            float halfH = _height * 0.5f;
            float panelLeft = (_cCard.X + halfW) - _bCard.X;
            float panelTop  = (_cCard.Y + halfH) - _bCard.Y;
            float panelWidth  = _bCard.X * 2f;
            float panelHeight = _bCard.Y * 2f;

            // Only draw the panel content once the card has actually opened to a usable size (avoids
            // cramped text during the first morph frames). The card body itself is drawn by the shader.
            if (panelWidth > pillW * 0.5f && panelHeight > pillH * 0.5f)
            {
                _overlay.DrawSettingsPanel(_d2dContext!, pillH, SettingsViewState,
                    panelLeft, panelTop, panelWidth, panelHeight);
            }

            if (overlayScaled) _d2dContext!.Transform = System.Numerics.Matrix3x2.Identity;
            _d2dContext!.EndDraw();
            _d2dContext!.Target = null;
            return;
        }

        // Card rect in TARGET px (top-left origin), derived from the shader-basis card geometry.
        float cHalfW = _width * 0.5f, cHalfH = _height * 0.5f;
        float cardLeftPx = (_cCard.X + cHalfW) - _bCard.X;
        float cardTopPx  = (_cCard.Y + cHalfH) - _bCard.Y;
        float cardWidthPx = _bCard.X * 2f;
        float cardHeightPx = _bCard.Y * 2f;

        // Default: rows begin where SetBodyGeometry placed them (top inset inside the card).
        float rowsTop = _rowsTopPx;

        if (answerBar && _overlay is not null)
        {
            // ----- Question chat bubble at the card top (below the chrome row) -----
            _overlay.DrawQuestionBubble(_d2dContext!, cardLeftPx, cardTopPx, cardWidthPx, pillH, Title);

            // Rows begin below the (wrapped) question bubble. The bubble top mirrors
            // DrawQuestionBubble's geometry; add the measured bubble height + a small gap so the
            // answer never overlaps the bubble.
            float bubbleH = _overlay.MeasureQuestionBubbleHeight(Title, cardWidthPx, pillH);
            if (bubbleH > 0f)
                rowsTop = cardTopPx + pillH * ForegroundOverlay.QuestionBubbleTopFrac + bubbleH + pillH * ForegroundOverlay.QuestionBubbleGapFrac;

            // ----- "Ask" follow-up bar pinned to the card bottom -----
            // Reuse the SAME query Draw path (text/caret/selection/mic/gear) at a relocated rect.
            float barInset = pillH * ForegroundOverlay.AnswerPadFrac;
            _askBarWidthPx  = MathF.Max(1f, cardWidthPx - barInset * 2f);
            _askBarHeightPx = pillH;
            _askBarLeftPx   = cardLeftPx + barInset;
            _askBarTopPx    = cardTopPx + cardHeightPx - barInset - _askBarHeightPx;
        }
        _rowsTopDrawnPx = rowsTop;   // hit-test reads this so click-to-place matches the drawn rows
        _overlay.DrawAnswerRows(_d2dContext!, pillW, pillH, _answerRows, _pillLeftPx, rowsTop, _answerSel);

        // Task 5 — "Looking into it…" spinner + label, centered on the card, crossfading out.
        // Only draw while the looking/morph phase is active AND the crossfade is not yet complete.
        // Card center in TARGET px (top-left origin):
        //   _cCard is in shader basis (origin = RT center, y-down), so add half the render-target size.
        if (InLookingPhase && LookToAnswer < 1f)
        {
            float cardCenterXpx = _cCard.X + _width  * 0.5f;
            float cardCenterYpx = _cCard.Y + _height * 0.5f;
            float lookAlpha = 1f - Math.Clamp(LookToAnswer, 0f, 1f);
            _overlay.DrawLookingContent(
                _d2dContext!, cardCenterXpx, cardCenterYpx,
                lookAlpha, _spinClock.Elapsed.TotalSeconds, pillH, LookingLabelText);
        }

        // Answer-panel chrome (close/settings): only on the open answer panel — not while looking,
        // not in settings, and only when the card actually has size. Otherwise clear the hit rects
        // so a stale rect can't be clicked when the panel is hidden.
        if (!SettingsMode && !InLookingPhase && _bCard.X > 0f && _bCard.Y > 0f)
        {
            float chHalfW = _width * 0.5f, chHalfH = _height * 0.5f;
            float chCardLeft = (_cCard.X + chHalfW) - _bCard.X;
            float chCardTop  = (_cCard.Y + chHalfH) - _bCard.Y;
            float chCardW    = _bCard.X * 2f;
            _overlay.DrawCardChrome(_d2dContext!, chCardLeft, chCardTop, chCardW, pillH);
        }
        else
        {
            _overlay.ClearChromeRects();
        }

        // Task 8 — the bottom "Ask" follow-up bar. Drawn LAST so its glyphs/caret sit above the
        // answer rows even when a long answer scrolls under it. Reuses the query Draw path at the
        // relocated rect, so caret/selection/wrapping/mic all work without forking the text layout.
        if (answerBar)
        {
            // Task 5 — attachment chip row directly above the Ask bar. Drawn before the bar so the
            // chips sit in the reserved band between the answer rows and the Ask bar. Cleared when
            // there are no attachments so a stale ✕ rect can't be clicked.
            if (Attachments.Count > 0 && _overlay is not null)
            {
                float chipBottom = _askBarTopPx - pillH * ForegroundOverlay.AnswerPadFrac * 0.5f;
                _overlay.DrawAttachmentChips(_d2dContext!, Attachments,
                    _askBarLeftPx, _askBarLeftPx + _askBarWidthPx, chipBottom, pillH);
            }
            else
            {
                _overlay?.ClearAttachChipRects();
            }

            _overlay!.ActivePlaceholder = "Ask";
            _overlay.Draw(_d2dContext!,
                (int)MathF.Round(_askBarWidthPx), (int)MathF.Round(_askBarHeightPx),
                _queryText, _caretIndex, _askBarLeftPx, _askBarTopPx,
                _querySelStart, _querySelEnd);
        }
        else
        {
            _overlay?.ClearAttachChipRects();
        }

        if (overlayScaled) _d2dContext!.Transform = System.Numerics.Matrix3x2.Identity;
        _d2dContext!.EndDraw();
        _d2dContext!.Target = null;
    }

    /// <summary>
    /// Binds _blurTex (t0) + linear-clamp sampler (s0), updates the cbuffer, and draws a
    /// fullscreen triangle into the backbuffer RTV. The PS does displacement, chromatic
    /// dispersion, specular, and tint, writing premultiplied output for the composition
    /// surface.
    /// </summary>
    private void RunShaderPass(ID3D11RenderTargetView rtv)
    {
        var ctx = _d3dContext!;
        var srv = _blurSrv!;

        UpdateParamsBuffer();

        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(0f, 0f, _width, _height);

        ctx.VSSetShader(_vertexShader);
        ctx.PSSetShader(_pixelShader);
        ctx.PSSetShaderResource(0, srv);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetConstantBuffer(0, _paramsBuffer);

        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.Draw(3, 0);

        // Unbind the SRV so it is not still bound as input when D2D reuses _blurTex next
        // frame as a render target (avoids a read/write hazard warning).
        ID3D11ShaderResourceView? nullSrv = null;
        ctx.PSSetShaderResource(0, nullSrv!);
        ctx.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>(), null);
    }

    private void UpdateParamsBuffer()
    {
        // Open-pop geometry scale: scale the pill (about its own centre) and the card (about the
        // PILL centre, so the whole body pops as one) by OpenScale. The shader then renders real
        // glass at the scaled size — no bitmap magnification. At OpenScale == 1 these are identities.
        float os = OpenScale;
        Vector2 bPillS = _bPill * os;                       // pill half-extents
        Vector2 cPillS = _cPill;                            // pill centre fixed (scale about itself)
        Vector2 cCardS = _cPill + (_cCard - _cPill) * os;   // card centre about the pill centre
        Vector2 bCardS = _bCard * os;
        float rPillBase = MathF.Min(CornerRadiusMax,
                              MathF.Min(_bPill.X, _pillBaseHeightPx > 0 ? _pillBaseHeightPx * 0.5f : _bPill.Y));

        var p = new RefractionParams
        {
            PillSize = new Vector2(_width, _height),
            CornerRadius = MathF.Min(CornerRadiusMax, _height / 2f),
            CornerN = CornerN,
            EdgeRadius = EdgeRadius,
            DispStrength = DispStrength,
            ChromaSpread = ChromaSpread,
            SpecStrength = SpecStrength,
            SpecPower = SpecPower,
            Sheen = Sheen,
            EdgeDark = EdgeDark,
            AdaptStrength = AdaptStrength,
            LightDir = Vector2.Normalize(LightDir),
            Magnify = Magnify,
            Frost = Frost,
            TintTop = TintTop,
            TintTopA = TintTopA,
            TintBottom = TintBottom,
            TintBottomA = TintBottomA,
            Iridescence = Iridescence,
            FresnelStrength = FresnelStrength,
            FresnelPower = FresnelPower,
            IOR = IOR,
            TopShade = TopShade,
            // ---- Merged-body geometry (Task 5) ----
            // rPill is clamped to the pill's short half-extent OR the BASE half-height, whichever
            // is smaller — so as the pill GROWS taller for a wrapped query the corner radius stays
            // fixed (≈ base height/2). The bar then reads as a rounded rectangle (original end caps,
            // straight sides) instead of an ever-fatter capsule. Scaled by OpenScale so the open pop
            // keeps a consistent capsule (corner scales with the geometry).
            rPill = rPillBase * os,
            rCard = _cardCornerRadius * os,
            nCorner = CornerExponent,
            cPill = cPillS,
            bPill = bPillS,
            cCard = cCardS,
            bCard = bCardS,
            kBlend = _kBlend,
            cardOpen = _cardOpen,
        };

        var mapped = _d3dContext!.Map(_paramsBuffer!, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe
        {
            *(RefractionParams*)mapped.DataPointer = p;
        }
        _d3dContext!.Unmap(_paramsBuffer!, 0);
    }

    /// <summary>
    /// The pill's source region inside the captured full-monitor texture, clamped to the
    /// texture so the GPU copy never reads out of bounds.
    /// </summary>
    /// <summary>
    /// Computes the WINDOW-ALIGNED crop of the monitor capture for this frame. Returns the
    /// (monitor-clamped) source box plus the destination offset inside <c>_cropTex</c> so the
    /// in-bounds backdrop stays pixel-aligned with the window even when it straddles a screen
    /// edge. Returns <c>true</c> when the copy does NOT fill the whole crop texture (so the caller
    /// clears the uncovered strip first); <c>false</c> for a full, edge-clear crop.
    /// </summary>
    private bool ComputeSourceBox(ID3D11Texture2D captured, out Box srcBox, out int dstX, out int dstY)
    {
        var desc = captured.Description;
        int monW = (int)desc.Width;
        int monH = (int)desc.Height;

        // Unclamped, window-aligned origin of the crop inside the monitor texture. May go negative
        // or past the monitor when the window straddles a screen edge.
        int leftU = 0, topU = 0;
        if (Win32.GetWindowRect(_hwnd, out Win32.RECT wr))
        {
            IntPtr hmon = Win32.MonitorFromWindow(_hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            int originX = 0, originY = 0;
            if (Win32.GetMonitorInfo(hmon, ref mi))
            {
                originX = mi.rcMonitor.Left;
                originY = mi.rcMonitor.Top;
            }
            leftU = wr.Left - originX + _cropOffsetX;
            topU = wr.Top - originY + _cropOffsetY;
        }

        // Clamp ONLY the source rectangle to the monitor; the destination offset (how far the
        // window's top-left sits off the monitor) keeps the copied pixels window-aligned.
        int srcLeft = Math.Clamp(leftU, 0, monW);
        int srcTop = Math.Clamp(topU, 0, monH);
        int srcRight = Math.Clamp(leftU + _width, 0, monW);
        int srcBottom = Math.Clamp(topU + _height, 0, monH);

        dstX = srcLeft - leftU;   // ≥ 0 whenever the source box is non-degenerate (caller-guarded)
        dstY = srcTop - topU;

        srcBox = new Box(srcLeft, srcTop, 0, srcRight, srcBottom, 1);

        return dstX > 0 || dstY > 0
               || (srcRight - srcLeft) < _width
               || (srcBottom - srcTop) < _height;
    }

    private void DrawStaticFallback()
    {
        // No live frame yet: clear _blurTex to the dark glass color so the shader (or the
        // legacy path) still produces a non-empty pill.
        var ctx = _d2dContext!;
        ctx.Target = _blurTarget;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0.06f, 0.06f, 0.07f, 1f));
        ctx.EndDraw();
        ctx.Target = null;

        if (_shaderReady)
            RunShaderPass(_backbufferRtv!);
        else
            DrawLegacyComposite();

        // Always draw the foreground (query text/placeholder, answer rows, settings panel) even
        // when there is no live backdrop. The overlay must never depend on WGC capture — without
        // this, a no-capture frame would show a bare grey pill with no text.
        DrawOverlay(_backbufferTarget!);
    }

    /// <summary>
    /// Fallback composite used only when the HLSL shaders fail to compile: draws the
    /// blurred backdrop + a dark-top tint into the backbuffer via D2D (no chromatic
    /// dispersion / specular bead). Keeps the overlay functional rather than crashing.
    /// </summary>
    private void DrawLegacyComposite()
    {
        using var backBuffer = _swapChain!.GetBuffer<IDXGISurface>(0);
        var bmpProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target | D2D.BitmapOptions.CannotDraw,
        };
        using var target = _d2dContext!.CreateBitmapFromDxgiSurface(backBuffer, bmpProps);

        var ctx = _d2dContext!;
        float w = _width, h = _height;
        float radius = MathF.Min(40f, h / 2f);
        var rounded = new D2D.RoundedRectangle(new Vortice.RawRectF(0f, 0f, w, h), radius, radius);
        using var clipGeo = ctx.Factory.CreateRoundedRectangleGeometry(rounded);
        using var clipLayer = ctx.CreateLayer(null);

        ctx.Target = target;
        ctx.BeginDraw();
        ctx.Clear(new Color4(0f, 0f, 0f, 0f));
        ctx.PushLayer(new D2D.LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(0f, 0f, w, h),
            GeometricMask = clipGeo,
            MaskAntialiasMode = D2D.AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = D2D.LayerOptions1.None,
        }, clipLayer);

        ctx.DrawImage(_saturation!.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceOver);

        // The glass tint is applied entirely inside the refraction shader (TintTopA/TintBottomA).
        // The heavy D2D overlay gradient that used to sit on top of it was removed so the bar
        // reads as clear glass without a dark wash.

        ctx.PopLayer();
        ctx.EndDraw();
        ctx.Target = null;
    }

    /// <summary>
    /// Renders the current glass into an owned texture, composites it over the SHARP
    /// desktop crop on the CPU (premultiplied-over), and writes a PNG. This is the only way
    /// to "screenshot" the overlay: the window is WDA_EXCLUDEFROMCAPTURE, so the OS snipping
    /// tools see straight through it. The result is pixel-accurate to what DWM composites on
    /// screen for the pill region.
    /// </summary>
    public string? SaveCompositePng(string path)
    {
        if (!_shaderReady || !_drawnOnce)
        {
            Log("SaveCompositePng skipped: shader not ready or no frame drawn yet.");
            return null;
        }

        EnsureCaptureResources();

        // Re-run the pass into our own texture (the flip-model backbuffer is not reliably
        // readable after Present); _blurTex/_cropTex still hold the latest captured frame.
        RunShaderPass(_captureRtv!);
        // On-demand preview path: wrap the capture surface as a one-shot D2D target (the
        // per-frame path uses the cached _backbufferTarget instead).
        var capProps = new D2D.BitmapProperties1
        {
            PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = 96f,
            DpiY = 96f,
            BitmapOptions = D2D.BitmapOptions.Target | D2D.BitmapOptions.CannotDraw,
        };
        using (var capSurf = _captureTex!.QueryInterface<IDXGISurface>())
        using (var capBmp = _d2dContext!.CreateBitmapFromDxgiSurface(capSurf, capProps))
            DrawOverlay(capBmp);   // composite the foreground into the preview too
        _d3dContext!.CopyResource(_glassStaging!, _captureTex!);
        _d3dContext!.CopyResource(_cropStaging!, _cropTex!);

        int w = _width, h = _height;
        var rgba = new byte[w * h * 4]; // top-down RGBA for PNG

        var glassMap = _d3dContext!.Map(_glassStaging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        var cropMap = _d3dContext!.Map(_cropStaging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                byte* gBase = (byte*)glassMap.DataPointer;
                byte* cBase = (byte*)cropMap.DataPointer;
                int gPitch = (int)glassMap.RowPitch;
                int cPitch = (int)cropMap.RowPitch;
                for (int y = 0; y < h; y++)
                {
                    byte* gRow = gBase + y * gPitch;   // BGRA, premultiplied
                    byte* cRow = cBase + y * cPitch;   // BGRA, opaque desktop crop
                    int o = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int i4 = x * 4;
                        byte gA = gRow[i4 + 3];
                        int inv = 255 - gA;
                        // glass is premultiplied: out = glass + bg * (1 - glassA). Source is
                        // BGRA; PNG wants RGBA, so swap B<->R on the way out.
                        int b = Math.Min(255, gRow[i4 + 0] + (cRow[i4 + 0] * inv + 127) / 255);
                        int g = Math.Min(255, gRow[i4 + 1] + (cRow[i4 + 1] * inv + 127) / 255);
                        int r = Math.Min(255, gRow[i4 + 2] + (cRow[i4 + 2] * inv + 127) / 255);
                        rgba[o + 0] = (byte)r;
                        rgba[o + 1] = (byte)g;
                        rgba[o + 2] = (byte)b;
                        rgba[o + 3] = 255;
                        o += 4;
                    }
                }
            }
        }
        finally
        {
            _d3dContext!.Unmap(_glassStaging!, 0);
            _d3dContext!.Unmap(_cropStaging!, 0);
        }

        PngWriter.WriteRgba(path, rgba, w, h);
        _dumpCount++;
        Log($"composite PNG #{_dumpCount} written: {path} ({w}x{h}).");
        return path;
    }

    /// <summary>Lazily creates the offscreen capture RT + two CPU-readable staging textures.</summary>
    private void EnsureCaptureResources()
    {
        if (_captureTex is not null) return;

        var rtDesc = new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        _captureTex = _d3dDevice!.CreateTexture2D(rtDesc);
        _captureRtv = _d3dDevice!.CreateRenderTargetView(_captureTex);

        var stagingDesc = rtDesc;
        stagingDesc.Usage = ResourceUsage.Staging;
        stagingDesc.BindFlags = BindFlags.None;
        stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
        _glassStaging = _d3dDevice!.CreateTexture2D(stagingDesc);
        _cropStaging = _d3dDevice!.CreateTexture2D(stagingDesc);
        Log("capture resources created (capture RT + 2 staging textures).");
    }

    private void Present()
    {
        _swapChain!.Present(1, PresentFlags.None);
        _presentCount++;
        if (_presentCount == 1 || _presentCount % 120 == 0)
            Log($"frames presented: {_presentCount}.");
    }

    private ICompositionSurface CreateCompositionSurface(Compositor compositor)
    {
        var interop = compositor.As<ICompositorInterop>();
        IntPtr nativeSwapChain = _swapChain!.NativePointer;
        interop.CreateCompositionSurfaceForSwapChain(nativeSwapChain, out IntPtr surfacePtr);
        var surface = MarshalInterface<ICompositionSurface>.FromAbi(surfacePtr);
        Marshal.Release(surfacePtr);
        Log("ICompositorInterop.CreateCompositionSurfaceForSwapChain OK; ICompositionSurface produced.");
        return surface;
    }

    private static void Log(string m) => Console.WriteLine($"[GlassRenderer] {m}");

    /// <summary>Pauses live desktop capture while the overlay is hidden (battery).</summary>
    public void PauseCapture() => _backdrop?.Pause();

    /// <summary>Resumes live desktop capture when the overlay is re-summoned.</summary>
    public void ResumeCapture() => _backdrop?.Resume();

    /// <summary>
    /// Drops the cached full-monitor capture so the next <see cref="RenderFrame"/> draws the
    /// static fallback (not the stale desktop) until a fresh WGC frame arrives. Called on
    /// summon, right after <see cref="ResumeCapture"/>: the capture session was disposed while
    /// hidden, so the owned cache holds the desktop from BEFORE the overlay was last dismissed —
    /// refracting it for a frame or two reads as "the background is a snapshot of what was there
    /// previously". Invalidating it makes the first visible frame use only genuinely fresh content.
    /// </summary>
    public void InvalidateBackdropCache() => _haveCache = false;

    // ---- Mouse hit-testing forwarders (target px == client px) ----------------
    // The host calls these on mouse events; they feed the overlay the geometry it drew with this
    // frame so hit regions can't drift from what's on screen.

    // Base single-line pill height in px (rounded), used for all overlay sizing/hit-testing so it
    // stays constant as the glass pill grows taller for a wrapped query.
    private int PillBaseHpx => (int)MathF.Round(_pillBaseHeightPx > 0 ? _pillBaseHeightPx
                                                : (_pillHeightPx > 0 ? _pillHeightPx : _height));
    private int PillWpx => (int)MathF.Round(_pillWidthPx > 0 ? _pillWidthPx : _width);

    /// <summary>Insertion index in the query field under (x,y) target px, or null if not on it.
    /// Routes to the bottom "Ask" bar when the answered-panel layout owns the live field, else the
    /// top pill — matching whichever rect <see cref="DrawOverlay"/> last drew the field at.</summary>
    public int? HitTestQuery(float x, float y)
        => _overlay is null ? null
         : _askBarActive
            ? _overlay.HitTestQuery(x, y, (int)MathF.Round(_askBarWidthPx), (int)MathF.Round(_askBarHeightPx),
                                     _queryText, _askBarLeftPx, _askBarTopPx)
            : _overlay.HitTestQuery(x, y, PillWpx, PillBaseHpx, _queryText, _pillLeftPx, _pillTopPx);

    /// <summary>(row, insertion index) in the answer rows under (x,y) target px, or null.</summary>
    public (int row, int index)? HitTestAnswer(float x, float y)
        => _overlay?.HitTestAnswer(x, y, PillWpx, PillBaseHpx,
            _answerRows, _pillLeftPx, _rowsTopDrawnPx);

    /// <summary>
    /// Total pill height (target px) the query needs at the current pill width — used by the host to
    /// grow the pill downward as the query wraps onto new lines. Returns the base height before the
    /// overlay's formats exist or for empty text.
    /// </summary>
    public float MeasureQueryPillHeightPx(string text, int pillWidth, int baseHeight)
        => _overlay?.MeasureQueryPillHeight(text, pillWidth, baseHeight) ?? baseHeight;

    /// <summary>
    /// Query caret index one wrapped line above/below its current line (Up/Down arrow nav). Returns
    /// the input index unchanged when the overlay isn't ready.
    /// </summary>
    public int CaretIndexForQueryLineMove(string text, int pillWidth, int baseHeight, int caretIndex, bool down)
        => _overlay?.CaretIndexForLineMove(text, pillWidth, baseHeight, caretIndex, down) ?? caretIndex;

    /// <summary>
    /// Wrapped-content height (target px) the given answer rows occupy at the given pill size — used
    /// by the host to grow the answer card to fit its content. Returns 0 before the overlay's text
    /// formats exist (first frame), letting the host fall back to a compact panel.
    /// </summary>
    public float MeasureAnswerContentHeightPx(IReadOnlyList<RenderRow> rows, int pillWidth, int pillHeight)
        => _overlay?.MeasureAnswerContentHeight(rows, pillWidth, pillHeight) ?? 0f;

    /// <summary>
    /// Wrapped height (target px) the question chat bubble occupies in a card of the given width —
    /// used by the host to reserve room above the answer rows. Returns 0 for an empty question or
    /// before the overlay's formats exist.
    /// </summary>
    public float MeasureQuestionBubbleHeightPx(string question, float cardWidth, int pillHeight)
        => _overlay?.MeasureQuestionBubbleHeight(question, cardWidth, pillHeight) ?? 0f;

    /// <summary>
    /// Width (target px) of the looking-pill content group (orb cluster + gap + label) plus
    /// 2 x <paramref name="padX"/> symmetric horizontal padding — use this to set the looking
    /// pill half-width so the glass hugs the content and re-fits when the label changes.
    /// Returns 0 before the overlay formats exist (first frame).
    /// </summary>
    public float MeasureLookingContentWidthPx(int pillHeight, string label, float padX)
        => _overlay?.MeasureLookingContentWidth(pillHeight, label, padX) ?? 0f;

    /// <summary>(settings field, insertion index) under (x,y) target px, or null. The masked API key
    /// is passed so indices map to the dots the overlay drew.</summary>
    public (SettingsField field, int index)? HitTestSettingsText(float x, float y, string baseUrl, string apiKeyMasked)
    {
        (float l, float t, float w, float h) = CardRectPx;
        if (w <= 1f || h <= 1f) return null;
        return _overlay?.HitTestSettingsText(x, y, SettingsPillHeightPx, l, t, w, h, baseUrl, apiKeyMasked);
    }

    public void Dispose()
    {
        _backdrop?.Dispose();
        _overlay?.Dispose();
        _monitorCacheTex?.Dispose();
        _saturation?.Dispose();
        _blur?.Dispose();
        _dismissBlur?.Dispose();
        _composeTarget?.Dispose();
        _composeRtv?.Dispose();
        _composeTex?.Dispose();
        _sampler?.Dispose();
        _glassStaging?.Dispose();
        _cropStaging?.Dispose();
        _captureRtv?.Dispose();
        _captureTex?.Dispose();
        _paramsBuffer?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        _backbufferRtv?.Dispose();
        _blurSrv?.Dispose();
        _cropRtv?.Dispose();
        _cropTarget?.Dispose();
        _blurTarget?.Dispose();
        _backbufferTarget?.Dispose();
        _cropTex?.Dispose();
        _blurTex?.Dispose();
        _d3dContext?.Dispose();
        _d2dContext?.Dispose();
        _d2dDevice?.Dispose();
        _swapChain2?.Dispose();
        _swapChain?.Dispose();
        _dxgiFactory?.Dispose();
        _dxgiDevice?.Dispose();
        _d3dDevice?.Dispose();
    }
}
