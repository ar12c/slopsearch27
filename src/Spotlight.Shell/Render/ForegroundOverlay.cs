using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

using Spotlight.Shell.Motion;
using Vortice.Mathematics;
using Vortice.DirectWrite;
using D2D = Vortice.Direct2D1;

namespace Spotlight.Shell.Render;

/// <summary>
/// A single answer row handed to the overlay for plain rendering (no animation yet).
/// Decoupled from the App-layer view model so the renderer has no upward dependency.
/// </summary>
internal readonly record struct RenderRow(string Text, bool IsError, bool IsCitation);

/// <summary>
/// Draws the FOREGROUND of the liquid-glass search pill over the already-rendered dark
/// glass: the "Search or Ask" placeholder text, an Apple-Intelligence prismatic (rainbow)
/// caret just before the text, and a microphone glyph on the right.
///
/// All geometry is sized relative to the pill height so it scales with the pill. The caller
/// owns the Direct2D BeginDraw/EndDraw/Present lifecycle and the render target — this class
/// only issues draw commands inside <see cref="Draw"/>.
///
/// Device-INDEPENDENT DirectWrite resources (factory + text formats) and device-DEPENDENT
/// Direct2D resources (solid + gradient brushes) are created in <see cref="Initialize"/>.
/// </summary>
internal sealed class ForegroundOverlay : IDisposable
{
    // ---- Placeholder / mic colour: light grey (RGB ~0.80, 0.80, 0.82) ----------
    private static readonly Color4 TextColor = new(0.80f, 0.80f, 0.82f, 1.0f);

    private const string PlaceholderText = "Search or Ask";

    // Segoe Fluent Icons / Segoe MDL2 microphone glyph.
    private const string MicGlyph = "";

    // Segoe Fluent Icons / Segoe MDL2 settings (gear) glyph, drawn left of the mic (Task 8).
    private const string GearGlyph = "";

    // ---- Device-independent (DirectWrite) -------------------------------------
    private IDWriteFactory? _dwriteFactory;
    private IDWriteTextFormat? _textFormat;     // placeholder body text
    private IDWriteTextFormat? _micFormat;      // microphone icon glyph
    private bool _micFontAvailable;

    // ---- Task 8: settings panel (gear glyph + editable fields + model list) ----
    // The gear shares the icon font + availability probe with the mic. Section labels, field text,
    // model rows, and the save/cancel hint use dedicated formats so their sizes scale independently.
    private IDWriteTextFormat? _gearFormat;       // gear icon glyph (icon font; falls back with the mic)
    private IDWriteTextFormat? _settingsLabelFormat; // small section labels ("Base URL", "API Key", "Model")
    private IDWriteTextFormat? _settingsFieldFormat; // editable field + model-row body text
    private IDWriteTextFormat? _settingsHintFormat;  // "Press Enter to save · Esc to cancel" hint
    // Gear rect in TARGET px, valid after Draw — the host hit-tests clicks against it.
    private Vortice.RawRectF _gearRect;

    /// <summary>The gear button's bounding rect in TARGET px. Valid only after <see cref="Draw"/>
    /// has run for the current frame; the host uses it to hit-test settings-toggle clicks.</summary>
    public Vortice.RawRectF GearRect => _gearRect;

    /// <summary>
    /// A plain-fields snapshot of the settings-panel state the overlay draws from (Task 8). Built by
    /// the host from the App-layer <c>SettingsPanel</c> each frame so the Render layer keeps no upward
    /// dependency on App (same decoupling rule as <see cref="RenderRow"/>). Nested so callers refer to
    /// it as <c>ForegroundOverlay.SettingsView</c>.
    ///
    /// <para><b>The API key never reaches the overlay in plaintext:</b> the host passes
    /// <paramref name="ApiKeyMasked"/> already masked as dots (e.g. <c>new string('•', length)</c>).</para>
    /// </summary>
    /// <param name="BaseUrlText">Current Base URL field text.</param>
    /// <param name="BaseUrlCaret">Caret index within the Base URL text.</param>
    /// <param name="BaseUrlFocused">True when the Base URL field is focused (draws the caret).</param>
    /// <param name="ApiKeyMasked">API key already masked to dots — the overlay never sees the real key.</param>
    /// <param name="ApiKeyCaret">Caret index within the (masked) API key text.</param>
    /// <param name="ApiKeyFocused">True when the API key field is focused (draws the caret).</param>
    /// <param name="Models">Model ids to list; empty shows the notice instead.</param>
    /// <param name="SelectedModel">Index of the highlighted model row.</param>
    /// <param name="ModelFocused">True when the model list is focused (highlights more strongly).</param>
    /// <param name="Notice">Transient inline message (fetch failure / save error); null = hidden.</param>
    public readonly record struct SettingsView(
        string BaseUrlText, int BaseUrlCaret, bool BaseUrlFocused,
        string ApiKeyMasked, int ApiKeyCaret, bool ApiKeyFocused,
        IReadOnlyList<string> Models, int SelectedModel, bool ModelFocused,
        string? Notice);

    /// <summary>
    /// THE single source of truth for the settings-panel layout, shared by the overlay draw
    /// (<see cref="DrawSettingsPanel"/>) and the host hit-test (<c>CompositorHost.HandleSettingsClick</c>)
    /// so the two can never drift. Given the pill height and the panel rect (TARGET px), it yields the
    /// field-box rects, the model-list metrics, and the visible-list bottom the draw clamps to.
    ///
    /// <para>Lives in the Render layer; Composition already depends on Render, so the host consuming it
    /// respects the layering boundary (and Render still depends on nothing upward).</para>
    /// </summary>
    public readonly struct SettingsLayout
    {
        // ---- Geometry the draw and hit-test both consume (all tunable; scale off the pill height) --
        public readonly float Left;        // inner content left
        public readonly float Right;       // inner content right
        public readonly float BaseUrlBoxTop;
        public readonly float ApiKeyBoxTop;
        public readonly float ModelListTop; // y of the first model row
        public readonly float BoxH;
        public readonly float RowH;
        public readonly float BoxRadius;
        public readonly float TextPadX;
        public readonly float LabelH;
        // Hint / visible-list bounds: rows only draw (and hit) while ry + RowH <= ListBottom.
        public readonly float HintTop;
        public readonly float HintH;
        public readonly float ListBottom;

        public SettingsLayout(float pillHeight, float panelLeft, float panelTop,
                              float panelWidth, float panelHeight)
        {
            float h = pillHeight;
            float padX     = h * 0.28f;  // left/right inner padding   // tunable
            float top      = panelTop + h * 0.22f; // first label baseline area  // tunable
            LabelH         = h * 0.20f;  // section label band height  // tunable
            BoxH           = h * 0.34f;  // editable field box height  // tunable
            float fieldGap = h * 0.14f;  // gap below a field box before the next label  // tunable
            RowH           = h * 0.26f;  // model list row height      // tunable
            BoxRadius      = h * 0.10f;  // field/box corner radius    // tunable
            TextPadX       = h * 0.10f;  // text inset inside a box     // tunable

            Left  = panelLeft + padX;
            Right = panelLeft + panelWidth - padX;

            // Base URL: label then box.
            BaseUrlBoxTop = top + LabelH;
            // API Key: gap, label, box.
            ApiKeyBoxTop  = BaseUrlBoxTop + BoxH + fieldGap + LabelH;
            // Model: gap, label, then the list.
            ModelListTop  = ApiKeyBoxTop + BoxH + fieldGap + LabelH;

            // Reserve room for the hint at the foot; the list fills the gap between here and it.
            HintH      = h * 0.22f;  // tunable
            HintTop    = panelTop + panelHeight - HintH - h * 0.10f;  // tunable
            ListBottom = HintTop - h * 0.06f;  // tunable
        }
    }

    // ---- Device-dependent (Direct2D) ------------------------------------------
    private D2D.ID2D1SolidColorBrush? _textBrush;
    private D2D.ID2D1GradientStopCollection? _caretStops;
    private D2D.ID2D1LinearGradientBrush? _caretBrush;
    // Faint chromatic offset copies of the caret (reddish / bluish) at low opacity.
    private D2D.ID2D1SolidColorBrush? _caretRedBrush;
    private D2D.ID2D1SolidColorBrush? _caretBlueBrush;
    // Fallback mic geometry brush (used only if the icon font is unavailable).
    private D2D.ID2D1SolidColorBrush? _micGeomBrush;

    // ---- Answer rows (Task 4: plain text below the pill) ----------------------
    private IDWriteTextFormat? _answerFormat;   // answer body rows
    private D2D.ID2D1SolidColorBrush? _answerBrush;    // normal answer text (near-white)
    private D2D.ID2D1SolidColorBrush? _errorBrush;     // red-ish error rows
    private D2D.ID2D1SolidColorBrush? _citationBrush;  // dimmed citation chips

    // ---- Task 5: "Looking into it…" spinner + label (crossfades out as LookToAnswer→1) -----
    // Spinner: ~15px diameter ring, 2px stroke.
    //   Track  — faint full circle: rgba(255,255,255,.25)
    //   Arc    — bright leading arc (~110°): #fff
    // Label:  ~14.5px Segoe UI, rgba(255,255,255,.86), single line, no wrap.
    // All sizes are tunable — they are expressed as pill-height fractions so they scale
    // with the looking pill, which is smaller than the answer card.
    private IDWriteTextFormat? _lookingFormat;          // "Looking into it…" label
    private D2D.ID2D1SolidColorBrush? _spinnerTrackBrush; // faint full-ring track
    private D2D.ID2D1SolidColorBrush? _spinnerArcBrush;   // bright leading arc
    private D2D.ID2D1SolidColorBrush? _lookingLabelBrush; // label text

    // ---- Task 8: settings panel brushes -------------------------------------
    // All legible over the dark glass. Tunable colours; opacities chosen for hierarchy.
    private D2D.ID2D1SolidColorBrush? _settingsLabelBrush;  // section labels (dim grey)
    private D2D.ID2D1SolidColorBrush? _settingsTextBrush;   // field + row body (near-white)
    private D2D.ID2D1SolidColorBrush? _settingsBoxBrush;    // field-box fill (faint white)
    private D2D.ID2D1SolidColorBrush? _settingsBoxFocusBrush; // focused field-box fill (brighter)
    private D2D.ID2D1SolidColorBrush? _settingsSelBrush;    // selected model-row highlight fill
    private D2D.ID2D1SolidColorBrush? _settingsHintBrush;   // save/cancel hint + notice (dim)

    private bool _initialized;

    // ---- Task 6: per-row answer reveal animation state -----------------------
    // A Stopwatch that starts on first use and never resets; we read its elapsed
    // seconds as the clock source so every row-start time is in the same epoch.
    // This is a single long-running clock — cheap to read on every frame.
    private readonly Stopwatch _revealClock = Stopwatch.StartNew();

    // Start times (in _revealClock seconds) for each row, indexed by row position.
    // Capacity grows lazily; never deallocated between frames (only cleared on reset).
    // Invariant: indices 0.._trackedRowCount-1 always have a valid start time.
    private readonly List<float> _rowRevealTimes = new();

    // The row count we saw on the previous DrawAnswerRows call, used to detect:
    //   * growth  → stamp newly-appeared indices (never re-stamp existing ones)
    //   * shrink / zero → new query has started; reset all start times
    private int _trackedRowCount;

    // Per-row reveal tuning constants (all tunable by adjusting the values; the
    // web-demo reference is in web-demo/spotlight-demo.html, .row + @keyframes rowReveal).
    // Rise: from 9 logical px down to 0 (Spring curve overshoots past 0 → -2px rebound,
    //       then settles to 0 — matching the 70%-keyframe overshoot in the CSS).
    private const float RevealRiseFrom    = 9f;    // start Y offset (logical px, positive = below)  (tunable)
    private const float RevealDuration    = 0.26f; // total rise duration in seconds                  (tunable)
    private const float RevealOpacityDur  = 0.20f; // opacity ramp duration (slightly faster)         (tunable)
    // Stagger: rows that appear in the same frame get a per-index stagger so they cascade
    // rather than all appearing at once. 50ms per index matches the CSS stagger.
    private const float RevealStagger     = 0.05f; // seconds between consecutive row start times     (tunable)
    // Blur approximation: for the first BlurFraction of the reveal draw the text twice
    // more with tiny ±1px Y offsets at BlurAlphaScale fraction of the row's current opacity.
    // This fakes a directional motion-blur/softness during the rise without a real GPU blur.
    // Set BlurAlphaScale = 0f to disable the faked blur and use pure opacity+rise only.
    private const float BlurFraction      = 0.40f; // portion of reveal where the fake blur is active (tunable)
    private const float BlurAlphaScale    = 0.28f; // opacity of each extra ghost pass              (tunable)
    private const float BlurOffsetPx      = 1.0f;  // Y offset for each ghost pass (px)              (tunable)

    /// <summary>
    /// Creates the DirectWrite factory + text formats (device-independent) and the
    /// Direct2D brushes (device-dependent) from the passed-in device context.
    /// </summary>
    public void Initialize(D2D.ID2D1DeviceContext ctx)
    {
        if (_initialized) return;

        // ---- DirectWrite (device-independent) ---------------------------------
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();

        // Placeholder body text: clean system UI font, SemiLight for an Apple-ish feel.
        // Font size is set per-Draw via layout, but the format needs a baseline size; we
        // recreate formats lazily in Draw only if the height changes. Here we build with a
        // nominal size and override the rect-based layout in DrawText (DrawText honours the
        // format size, so we (re)build formats on first Draw for the real height).
        // To keep formats stable and avoid per-frame allocation, build with a placeholder
        // size; Draw recreates them when the height differs from what they were built for.
        _builtForHeight = -1;

        // ---- Direct2D brushes (device-dependent) ------------------------------
        _textBrush = ctx.CreateSolidColorBrush(TextColor);
        _micGeomBrush = ctx.CreateSolidColorBrush(TextColor);

        // Vertical rainbow gradient for the prismatic caret:
        //   top    -> warm orange/yellow
        //   middle -> green / cyan
        //   bottom -> blue / violet
        var stops = new D2D.GradientStop[]
        {
            new() { Position = 0.00f, Color = new Color4(1.00f, 0.62f, 0.18f, 1f) }, // warm orange
            new() { Position = 0.22f, Color = new Color4(1.00f, 0.86f, 0.25f, 1f) }, // yellow
            new() { Position = 0.45f, Color = new Color4(0.30f, 0.90f, 0.55f, 1f) }, // green
            new() { Position = 0.62f, Color = new Color4(0.25f, 0.85f, 0.95f, 1f) }, // cyan
            new() { Position = 0.82f, Color = new Color4(0.30f, 0.55f, 1.00f, 1f) }, // blue
            new() { Position = 1.00f, Color = new Color4(0.62f, 0.35f, 1.00f, 1f) }, // violet
        };
        _caretStops = ctx.CreateGradientStopCollection(stops);

        // Start/End points are placeholders; updated each Draw to span the caret height.
        _caretBrush = ctx.CreateLinearGradientBrush(
            new D2D.LinearGradientBrushProperties
            {
                StartPoint = new Vector2(0f, 0f),
                EndPoint = new Vector2(0f, 1f),
            },
            _caretStops);

        // Faint chromatic offset copies (reddish +1px, bluish -1px) at low opacity.
        _caretRedBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 0.30f, 0.30f, 0.28f));
        _caretBlueBrush = ctx.CreateSolidColorBrush(new Color4(0.35f, 0.55f, 1.0f, 0.28f));

        // Answer-row brushes: near-white body, soft red errors, dimmed citation chips.
        _answerBrush = ctx.CreateSolidColorBrush(new Color4(0.93f, 0.93f, 0.95f, 1.0f));
        _errorBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 0.45f, 0.42f, 1.0f));
        _citationBrush = ctx.CreateSolidColorBrush(new Color4(0.66f, 0.68f, 0.74f, 1.0f));

        // Task 5 — "Looking into it…" spinner brushes (opacity tuned per-draw from lookAlpha).
        // Track: white at 25% opacity. Arc: full white (opacity applied per-draw). Label: white at 86%.
        _spinnerTrackBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.25f));
        _spinnerArcBrush    = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 1.0f));
        _lookingLabelBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.86f));

        // Task 8 — settings panel brushes (all tunable; chosen to read over the dark glass).
        _settingsLabelBrush     = ctx.CreateSolidColorBrush(new Color4(0.70f, 0.72f, 0.78f, 0.85f)); // dim label
        _settingsTextBrush      = ctx.CreateSolidColorBrush(new Color4(0.95f, 0.95f, 0.97f, 1.00f)); // body text
        _settingsBoxBrush       = ctx.CreateSolidColorBrush(new Color4(1.00f, 1.00f, 1.00f, 0.07f)); // field box
        _settingsBoxFocusBrush  = ctx.CreateSolidColorBrush(new Color4(1.00f, 1.00f, 1.00f, 0.14f)); // focused box
        _settingsSelBrush       = ctx.CreateSolidColorBrush(new Color4(0.35f, 0.55f, 1.00f, 0.30f)); // selected row
        _settingsHintBrush      = ctx.CreateSolidColorBrush(new Color4(0.66f, 0.68f, 0.74f, 0.80f)); // hint / notice

        _initialized = true;
    }

    private int _builtForHeight;

    /// <summary>
    /// (Re)builds the DirectWrite text formats for the given pill height. Cheap to call;
    /// only rebuilds when the height changes. Probes for an icon font so the mic falls back
    /// to drawn geometry if neither Segoe icon font is installed.
    /// </summary>
    private void EnsureFormats(int height)
    {
        if (_builtForHeight == height && _textFormat is not null) return;

        _textFormat?.Dispose();
        _micFormat?.Dispose();
        _answerFormat?.Dispose();

        float bodySize = height * 0.30f; // ~45px at h=150

        _textFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI",
            FontWeight.SemiLight,
            FontStyle.Normal,
            FontStretch.Normal,
            bodySize);
        // Left-aligned, vertically centred within the layout rect we pass to DrawText.
        _textFormat.TextAlignment = TextAlignment.Leading;
        _textFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // Microphone icon. Prefer Segoe Fluent Icons (Win11), fall back to Segoe MDL2
        // Assets (Win10). If neither is installed, DirectWrite substitutes a font and the
        // glyph renders as a box — so we probe and use drawn geometry instead in that case.
        float micSize = height * 0.34f; // ~51px at h=150
        string iconFamily = "Segoe Fluent Icons";
        _micFontAvailable = FontFamilyExists(iconFamily);
        if (!_micFontAvailable)
        {
            iconFamily = "Segoe MDL2 Assets";
            _micFontAvailable = FontFamilyExists(iconFamily);
        }

        _micFormat = _dwriteFactory!.CreateTextFormat(
            iconFamily,
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            micSize);
        _micFormat.TextAlignment = TextAlignment.Center;
        _micFormat.ParagraphAlignment = ParagraphAlignment.Center;

        // Answer body rows: smaller than the query text, top-aligned within each row rect.
        float answerSize = height * 0.20f; // ~30px at h=150
        _answerFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI",
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            answerSize);
        _answerFormat.TextAlignment = TextAlignment.Leading;
        _answerFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _answerFormat.WordWrapping = WordWrapping.NoWrap;

        // Task 5 — "Looking into it…" label format.
        // ~14.5px at a 60px pill height (height * 0.242). Tune the coefficient for visual weight.
        // Single line, horizontally/vertically centred — the layout rect is sized to the label.
        _lookingFormat?.Dispose();
        float lookingSize = height * 0.242f; // ≈14.5px at h=60  (tunable)
        _lookingFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI",
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            lookingSize);
        _lookingFormat.TextAlignment = TextAlignment.Leading;
        _lookingFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _lookingFormat.WordWrapping = WordWrapping.NoWrap;

        // Task 8 — settings panel formats. The gear shares the icon family/availability probe with
        // the mic (computed just above). Sizes scale off the pill height like the rest of the overlay.
        _gearFormat?.Dispose();
        float gearSize = height * 0.30f; // slightly smaller than the mic (tunable)
        _gearFormat = _dwriteFactory!.CreateTextFormat(
            iconFamily,
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            gearSize);
        _gearFormat.TextAlignment = TextAlignment.Center;
        _gearFormat.ParagraphAlignment = ParagraphAlignment.Center;

        _settingsLabelFormat?.Dispose();
        _settingsFieldFormat?.Dispose();
        _settingsHintFormat?.Dispose();

        float labelSize = height * 0.135f; // small section labels (tunable)
        _settingsLabelFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI", FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, labelSize);
        _settingsLabelFormat.TextAlignment = TextAlignment.Leading;
        _settingsLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _settingsLabelFormat.WordWrapping = WordWrapping.NoWrap;

        float fieldSize = height * 0.165f; // editable field + model rows (tunable)
        _settingsFieldFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, fieldSize);
        _settingsFieldFormat.TextAlignment = TextAlignment.Leading;
        _settingsFieldFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _settingsFieldFormat.WordWrapping = WordWrapping.NoWrap;

        float hintSize = height * 0.12f; // save/cancel hint + notice (tunable)
        _settingsHintFormat = _dwriteFactory!.CreateTextFormat(
            "Segoe UI", FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, hintSize);
        _settingsHintFormat.TextAlignment = TextAlignment.Leading;
        _settingsHintFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _settingsHintFormat.WordWrapping = WordWrapping.NoWrap;

        _builtForHeight = height;
    }

    /// <summary>Returns true if a font family is installed in the system font collection.</summary>
    private bool FontFamilyExists(string family)
    {
        try
        {
            using IDWriteFontCollection collection = _dwriteFactory!.GetSystemFontCollection(false);
            return collection.FindFamilyName(family, out uint index) && index != uint.MaxValue;
        }
        catch
        {
            // If probing fails for any reason, assume present and let DirectWrite substitute.
            return true;
        }
    }

    /// <summary>
    /// Issues the foreground draw commands. The caller must have already set
    /// <c>ctx.Target</c> to the backbuffer and called <c>ctx.BeginDraw()</c>. This method
    /// does NOT BeginDraw/EndDraw, set/clear the target, or Clear the surface.
    /// </summary>
    /// <param name="ctx">Active Direct2D device context (inside BeginDraw).</param>
    /// <param name="width">Pill width in physical pixels.</param>
    /// <param name="height">Pill height in physical pixels.</param>
    /// <param name="queryText">
    /// Current buffer text from <c>TextInputField.Text</c>. Empty string shows the
    /// placeholder. The overlay never stores this — it is passed fresh each frame.
    /// </param>
    /// <param name="caretIndex">
    /// Insertion-point index within <paramref name="queryText"/> (0 … Length inclusive).
    /// </param>
    /// <param name="pillLeft">Pill left edge in target px (the overlay is drawn relative to this).</param>
    /// <param name="pillTop">Pill top edge in target px.</param>
    public void Draw(D2D.ID2D1DeviceContext ctx, int width, int height,
                     string queryText = "", int caretIndex = 0,
                     float pillLeft = 0f, float pillTop = 0f)
    {
        if (!_initialized) return;
        EnsureFormats(height);

        float h = height;
        float w = width;

        bool hasText = queryText.Length > 0;

        // ---- Text layout constants -------------------------------------------
        // Left edge ~ h*0.52 (~78px); right leaves room for the mic. All offsets are relative
        // to the pill's top-left (pillLeft/pillTop) so the overlay sits on the pill no matter
        // where the pill is within the (now larger) window.
        float textLeft = pillLeft + h * 0.52f;
        float textRight = pillLeft + w - h * 0.5f - h * 0.34f;

        // ---- Compute caret X via DirectWrite layout --------------------------
        // When the buffer has text, build a throw-away IDWriteTextLayout for the
        // substring up to the caret index and read its trailing hit-test position.
        // When empty (placeholder), the caret sits at its fixed left-of-text position.
        float caretCx;

        if (hasText && _dwriteFactory is not null && _textFormat is not null)
        {
            // Layout width: full available text width (so text never wraps in one line).
            float layoutW = Math.Max(1f, textRight - textLeft);

            // Clamp caretIndex to valid range (defensive).
            int ci = Math.Clamp(caretIndex, 0, queryText.Length);

            // Create a text layout for the prefix up to the caret.
            // We measure the full string in the layout and ask for the caret position at ci.
            using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
                queryText, _textFormat, layoutW, h);

            // HitTestTextPosition returns the caret rect for position ci.
            // isTrailingHit=false → leading edge of the character at ci.
            layout.HitTestTextPosition(
                (uint)ci,
                false,                    // isTrailingHit
                out float caretX,
                out float _caretY,        // y relative to layout origin
                out _);                   // HitTestMetrics (unused)

            caretCx = textLeft + caretX;
        }
        else
        {
            // Placeholder mode: fixed position just left of the placeholder text.
            caretCx = pillLeft + h * 0.40f;
        }

        // ---- Caret geometry --------------------------------------------------
        float caretH = h * 0.42f;
        float caretW = 4f;
        float caretTop    = pillTop + (h - caretH) * 0.5f;
        float caretBottom = caretTop + caretH;
        float caretLeft   = caretCx - caretW * 0.5f;
        float caretRight  = caretCx + caretW * 0.5f;
        float caretRadius = caretW * 0.5f;

        // ---- Draw text or placeholder ----------------------------------------
        var textRect = new Vortice.RawRectF(textLeft, pillTop, textRight, pillTop + h);
        if (hasText)
        {
            ctx.DrawText(queryText, _textFormat!, textRect, _textBrush!);
        }
        else
        {
            // Placeholder: grey and slightly dimmer than typed text.
            ctx.DrawText(PlaceholderText, _textFormat!, textRect, _textBrush!);
        }

        // ---- Prismatic caret -------------------------------------------------
        _caretBrush!.StartPoint = new Vector2(caretCx, caretTop);
        _caretBrush!.EndPoint   = new Vector2(caretCx, caretBottom);

        // Faint chromatic offset copies (reddish +1px right, bluish -1px left), low opacity.
        var caretRedRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft + 1f, caretTop, caretRight + 1f, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretRedRect, _caretRedBrush!);

        var caretBlueRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft - 1f, caretTop, caretRight - 1f, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretBlueRect, _caretBlueBrush!);

        // Crisp, bright rainbow bar on top.
        var caretRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft, caretTop, caretRight, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretRect, _caretBrush!);

        // ---- Microphone (right side) -----------------------------------------
        float micSize     = h * 0.34f;
        float micRightEdge = pillLeft + w - h * 0.5f;
        float micLeft     = micRightEdge - micSize;
        var micRect = new Vortice.RawRectF(micLeft, pillTop, micRightEdge, pillTop + h);

        if (_micFontAvailable)
        {
            ctx.DrawText(MicGlyph, _micFormat!, micRect, _textBrush!);
        }
        else
        {
            DrawMicGeometry(ctx, micLeft, micRightEdge, pillTop, h, micSize);
        }

        // ---- Gear (settings) — left of the mic -------------------------------
        // Same icon font + availability as the mic. If the icon font is missing we still reserve
        // the rect (so the click target exists) and draw a simple "≡"-less placeholder dot is
        // avoided — instead we draw the glyph anyway (DirectWrite substitutes a box) so the user
        // sees something tappable. The rect is recorded for the host's hit-test regardless.
        float gearSize = h * 0.30f;            // matches the gear format size (tunable)
        float gearGap  = h * 0.10f;            // gap between gear and mic (tunable)
        float gearRightEdge = micLeft - gearGap;
        float gearLeft = gearRightEdge - gearSize;
        var gearRect = new Vortice.RawRectF(gearLeft, pillTop, gearRightEdge, pillTop + h);
        _gearRect = gearRect;
        if (_micFontAvailable)
            ctx.DrawText(GearGlyph, _gearFormat!, gearRect, _textBrush!);
    }

    /// <summary>
    /// Draws the streamed answer rows with a per-row reveal animation (Task 6):
    /// each new row enters with a rise, spring-rebound overshoot, and blur→sharp
    /// fade-in, staggered top-to-bottom as rows arrive.
    ///
    /// <para>
    /// <b>Animation contract (mirrors <c>web-demo/spotlight-demo.html</c> <c>@keyframes rowReveal</c>):</b>
    /// <list type="bullet">
    ///   <item>Y offset: <see cref="RevealRiseFrom"/> → 0, <see cref="Curve.Spring"/> over
    ///         <see cref="RevealDuration"/> seconds. The Spring curve's y1=1.35 overshoot
    ///         pushes progress briefly past 1.0, driving Y below 0 (the −2px rebound
    ///         at 70% in the CSS), then settling to exactly 0.</item>
    ///   <item>Opacity: 0 → 1, <see cref="Curve.EaseOut"/> over <see cref="RevealOpacityDur"/> seconds.</item>
    ///   <item>Blur approximation: during the first <see cref="BlurFraction"/> of the reveal,
    ///         two extra ghost passes are drawn at ±<see cref="BlurOffsetPx"/> Y offset and
    ///         <see cref="BlurAlphaScale"/> of the current opacity to fake a directional soft-blur.
    ///         The ghosts fade to nothing as the row sharpens.</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// <b>Per-row state lifecycle:</b>
    /// <list type="bullet">
    ///   <item>Growth: newly-appeared row indices are stamped with a start time =
    ///         now + index × <see cref="RevealStagger"/>. Existing indices are never
    ///         re-stamped, so appending text to the last row does NOT restart its animation.</item>
    ///   <item>Reset: if <c>rows.Count</c> drops below the previously-tracked count (a new
    ///         query has cleared <c>_rows</c> in the view model), all state is cleared so the
    ///         next answer set animates fresh.</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// Settled rows (elapsed ≥ duration) draw identically to the old static path with zero
    /// overhead beyond a cheap arithmetic check — no residual offset or alpha.
    /// </para>
    /// </summary>
    /// <param name="ctx">Active Direct2D device context (inside BeginDraw).</param>
    /// <param name="pillWidth">Pill width in physical px (rows are inset to match the pill).</param>
    /// <param name="pillHeight">Pill height in physical px (rows begin below this).</param>
    /// <param name="rows">Answer rows top-to-bottom, passed fresh each frame.</param>
    /// <param name="pillLeft">Pill left edge in target px.</param>
    /// <param name="rowsTop">Y coordinate where the first row begins in target px.</param>
    public void DrawAnswerRows(D2D.ID2D1DeviceContext ctx, int pillWidth, int pillHeight,
                               IReadOnlyList<RenderRow> rows,
                               float pillLeft, float rowsTop)
    {
        if (!_initialized || _answerFormat is null || rows.Count == 0)
        {
            // If rows went to zero (new query), reset reveal state so the next answer
            // set animates fresh from the beginning.
            if (rows.Count == 0 && _trackedRowCount > 0)
            {
                _rowRevealTimes.Clear();
                _trackedRowCount = 0;
            }
            return;
        }
        EnsureFormats(pillHeight);

        float h = pillHeight;
        float left  = pillLeft + h * 0.52f;         // matches the query text's left inset
        float right = pillLeft + pillWidth - h * 0.30f;
        float rowH  = h * 0.26f;                    // line height per row (tunable)

        // ---- Detect reset (shrink) or growth and update reveal start times ------
        int currentCount = rows.Count;

        if (currentCount < _trackedRowCount)
        {
            // Row count shrank — a new query started. Clear everything so the fresh
            // answer set plays the full reveal animation.
            _rowRevealTimes.Clear();
            _trackedRowCount = 0;
        }

        // Read the clock once per DrawAnswerRows call (shared across all rows this frame).
        float nowSec = (float)_revealClock.Elapsed.TotalSeconds;

        if (currentCount > _trackedRowCount)
        {
            // New rows arrived. Stamp each new index with a staggered start time.
            // Rows that already have a start time (index < _trackedRowCount) are left alone —
            // this is the critical invariant: appending text to the last row (same index) must
            // NOT restart its animation, so we only stamp indices >= _trackedRowCount.
            for (int newIdx = _trackedRowCount; newIdx < currentCount; newIdx++)
            {
                // Stagger: use the index RELATIVE to the batch of newly-arrived rows
                // (newIdx - _trackedRowCount gives 0, 1, 2, … for this frame's additions)
                // so the inter-row delay is always one RevealStagger (~50 ms) regardless of
                // how deep into the answer the row sits. Using the absolute index would give
                // row 4 → +0.20 s, row 5 → +0.25 s, etc., widening the cascade arbitrarily.
                // _trackedRowCount here is the pre-growth value because it is updated after
                // this loop completes.
                float startTime = nowSec + (newIdx - _trackedRowCount) * RevealStagger;
                if (newIdx < _rowRevealTimes.Count)
                    _rowRevealTimes[newIdx] = startTime;  // shouldn't happen, but guard
                else
                    _rowRevealTimes.Add(startTime);
            }
            _trackedRowCount = currentCount;
        }

        // ---- Draw each row with its reveal state --------------------------------
        float y = rowsTop;

        for (int i = 0; i < rows.Count; i++)
        {
            RenderRow row = rows[i];
            string text = row.Text ?? string.Empty;

            if (text.Length == 0)
            {
                // Blank row (paragraph break): advance Y without drawing.
                y += rowH;
                continue;
            }

            // --- Compute reveal progress for this row ---
            float startTime = i < _rowRevealTimes.Count ? _rowRevealTimes[i] : nowSec;
            float elapsed   = MathF.Max(0f, nowSec - startTime);

            // If the row hasn't started yet (staggered future start), skip drawing it
            // entirely — it is not yet visible. This matches opacity=0 at the start of
            // the keyframes. (elapsed is 0 here; we skip to avoid drawing fully-hidden text.)
            if (elapsed <= 0f)
            {
                y += rowH;
                continue;
            }

            // Y offset: SpringEvaluator.Value(9, 0, elapsed, 0.26s, Spring).
            // The Spring curve overshoots progress past 1.0, momentarily pushing Y
            // below 0 (negative = upward) — that is the -2px rebound at 70% in the
            // CSS @keyframes. Once elapsed >= RevealDuration the evaluator clamps to
            // exactly 0 (no residual offset).
            float offsetY = SpringEvaluator.Value(RevealRiseFrom, 0f, elapsed, RevealDuration, Curve.Spring);

            // Opacity: EaseOut ramp over RevealOpacityDur seconds, clamped [0,1].
            float opacity = Math.Clamp(
                SpringEvaluator.Progress(elapsed, RevealOpacityDur, Curve.EaseOut),
                0f, 1f);

            // Fast-path: row is fully settled (elapsed well past duration, opacity = 1).
            // Draw exactly as the old static code path with no overhead.
            bool settled = elapsed >= RevealDuration && opacity >= 1f;

            D2D.ID2D1SolidColorBrush brush =
                row.IsError    ? _errorBrush!
                : row.IsCitation ? _citationBrush!
                : _answerBrush!;

            float drawY = y + offsetY;   // apply the spring rise/rebound offset

            if (settled)
            {
                // Settled row: zero offset, full opacity — identical to the pre-animation path.
                var rect = new Vortice.RawRectF(left, y, right, y + rowH);
                ctx.DrawText(text, _answerFormat!, rect, brush);
            }
            else
            {
                // Animated row: adjust brush opacity, optionally draw ghost blur passes,
                // then draw the real text. Always restore the brush opacity in a finally.
                float prevOpacity = brush.Opacity;
                try
                {
                    // Apply reveal opacity to the shared brush.
                    brush.Opacity = prevOpacity * opacity;

                    var rect = new Vortice.RawRectF(left, drawY, right, drawY + rowH);

                    // --- Blur approximation (cheap, allocation-free) ---
                    // During the first BlurFraction of the reveal, draw two ghost passes at
                    // ±BlurOffsetPx Y offset with BlurAlphaScale of the current opacity to
                    // approximate the blur→sharp transition. The ghost strength fades to zero
                    // at BlurFraction of the animation so fully-risen rows are crisp.
                    // If BlurAlphaScale is 0 or elapsed is past the blur window, the if-guard
                    // ensures zero extra draw calls — no overhead on settled rows.
                    float blurProgress = elapsed / (RevealDuration * BlurFraction); // 0→1 over blur window
                    if (BlurAlphaScale > 0f && blurProgress < 1f)
                    {
                        // Ghost opacity diminishes as the blur window closes.
                        // At blurProgress=0 ghost is at full scale; at 1 it is zero.
                        float ghostAlpha = prevOpacity * opacity * BlurAlphaScale * (1f - blurProgress);
                        float savedOp = brush.Opacity;
                        try
                        {
                            brush.Opacity = ghostAlpha;

                            // Ghost above (leads the motion — slightly ahead of the text's rise)
                            var ghostUpRect = new Vortice.RawRectF(
                                left, drawY - BlurOffsetPx, right, drawY - BlurOffsetPx + rowH);
                            ctx.DrawText(text, _answerFormat!, ghostUpRect, brush);

                            // Ghost below (trails the motion)
                            var ghostDownRect = new Vortice.RawRectF(
                                left, drawY + BlurOffsetPx, right, drawY + BlurOffsetPx + rowH);
                            ctx.DrawText(text, _answerFormat!, ghostDownRect, brush);
                        }
                        finally
                        {
                            brush.Opacity = savedOp;
                        }
                    }

                    // Draw the primary text at the animated Y position + reveal opacity.
                    ctx.DrawText(text, _answerFormat!, rect, brush);
                }
                finally
                {
                    // Always restore the brush opacity so subsequent draw passes are unaffected.
                    brush.Opacity = prevOpacity;
                }
            }

            y += rowH;
        }
    }

    /// <summary>
    /// Draws the "Looking into it…" content (circular spinner + label) centered over the
    /// looking pill, fading out as <paramref name="lookAlpha"/> falls toward zero.
    ///
    /// <para>Coordinate basis: all parameters are in TARGET pixels (top-left origin). The
    /// card center passed from GlassRenderer is derived from <c>_cCard + _width/2, _height/2</c>
    /// (shader-basis → target-px conversion done by the caller).</para>
    ///
    /// <para>The spinner is a full-ring track (faint) plus a bright leading arc (~110°) that
    /// rotates at ≈514°/s to match the CSS reference (360° / 0.7s). Sizes are expressed as
    /// fractions of the pill height so the content scales with the looking pill.</para>
    /// </summary>
    /// <param name="ctx">Active D2D device context (inside BeginDraw).</param>
    /// <param name="cardCenterXpx">Horizontal center of the card/pill in target px.</param>
    /// <param name="cardCenterYpx">Vertical center of the card/pill in target px.</param>
    /// <param name="lookAlpha">Crossfade alpha: 1 = fully visible, 0 = fully gone. Skip if ≤ 0.</param>
    /// <param name="spinnerAngleDeg">Current rotation angle of the leading arc (0–360°, driven by a Stopwatch).</param>
    /// <param name="pillHeight">Pill height in physical px — used to size the spinner and label.</param>
    public void DrawLookingContent(
        D2D.ID2D1DeviceContext ctx,
        float cardCenterXpx, float cardCenterYpx,
        float lookAlpha, float spinnerAngleDeg,
        int pillHeight)
    {
        if (!_initialized) return;
        if (lookAlpha <= 0f) return;
        EnsureFormats(pillHeight);
        if (_lookingFormat is null) return;

        // ---- Size constants (all tunable by adjusting the coefficients) --------
        // Spinner radius: ~7.5px at h=60. Stroke 2px, so outer radius = 7.5, inner = 5.5.
        float spinR   = pillHeight * 0.125f;  // ≈7.5px at h=60  (tunable)
        float stroke  = 2f;                   // ring stroke width (px)  (tunable)
        float gap     = 9f;                   // gap between spinner right-edge and label left (px) (tunable)

        // ---- Measure the label so we can center the {spinner + gap + label} group ----
        const string LabelText = "Looking into it…"; // "Looking into it…"
        float maxLabelW = 400f; // generous layout width — we only need the measured width
        float labelH    = pillHeight * 0.38f; // layout rect height (≈ pill height, for v-centering)

        float labelW;
        using (var layout = _dwriteFactory!.CreateTextLayout(LabelText, _lookingFormat, maxLabelW, labelH))
        {
            var metrics = layout.Metrics;
            labelW = metrics.WidthIncludingTrailingWhitespace;
        }

        // Total group width: spinner diameter + gap + label.
        float spinDiam  = spinR * 2f;
        float groupW    = spinDiam + gap + labelW;

        // Group left edge, so the group is horizontally centered on cardCenterXpx.
        float groupLeft = cardCenterXpx - groupW * 0.5f;

        // Spinner center.
        float spinCx = groupLeft + spinR;
        float spinCy = cardCenterYpx;

        // Label rect: left-aligned, vertically centered.
        float labelLeft = groupLeft + spinDiam + gap;
        float labelTop  = cardCenterYpx - labelH * 0.5f;

        // ---- Apply lookAlpha to brushes (set Opacity; reset after draw) --------
        // We multiply into the base alpha of each brush so the track stays at 25%
        // and the label at 86% — both fade proportionally.
        float prevTrackOp  = _spinnerTrackBrush!.Opacity;
        float prevArcOp    = _spinnerArcBrush!.Opacity;
        float prevLabelOp  = _lookingLabelBrush!.Opacity;

        _spinnerTrackBrush.Opacity  = 0.25f * lookAlpha;
        _spinnerArcBrush.Opacity    = 1.00f * lookAlpha;
        _lookingLabelBrush.Opacity  = 0.86f * lookAlpha;

        try
        {
            // ---- Spinner: faint full-circle track --------------------------------
            var trackEllipse = new D2D.Ellipse(new System.Numerics.Vector2(spinCx, spinCy), spinR, spinR);
            ctx.DrawEllipse(trackEllipse, _spinnerTrackBrush, stroke);

            // ---- Spinner: bright leading arc (~110° sweep) ----------------------
            // We build the arc as a path geometry each frame (same pattern as DrawMicGeometry).
            // The arc starts at spinnerAngleDeg and sweeps 110° clockwise.
            const float SweepDeg = 110f; // leading arc sweep angle (tunable)
            float startRad = MathF.PI / 180f * spinnerAngleDeg;
            float endRad   = MathF.PI / 180f * (spinnerAngleDeg + SweepDeg);

            float startX = spinCx + spinR * MathF.Cos(startRad);
            float startY = spinCy + spinR * MathF.Sin(startRad);
            float endX   = spinCx + spinR * MathF.Cos(endRad);
            float endY   = spinCy + spinR * MathF.Sin(endRad);

            using (var arcPath = ctx.Factory.CreatePathGeometry())
            {
                using (var sink = arcPath.Open())
                {
                    sink.BeginFigure(new System.Numerics.Vector2(startX, startY), D2D.FigureBegin.Hollow);
                    sink.AddArc(new D2D.ArcSegment
                    {
                        Point         = new System.Numerics.Vector2(endX, endY),
                        Size          = new Vortice.Mathematics.Size(spinR, spinR),
                        RotationAngle = 0f,
                        SweepDirection = D2D.SweepDirection.Clockwise,
                        ArcSize       = D2D.ArcSize.Small, // 110° < 180° → always Small
                    });
                    sink.EndFigure(D2D.FigureEnd.Open);
                    sink.Close();
                }
                ctx.DrawGeometry(arcPath, _spinnerArcBrush, stroke);
            }

            // ---- Label: "Looking into it…" --------------------------------------
            var labelRect = new Vortice.RawRectF(labelLeft, labelTop, labelLeft + labelW + 2f, labelTop + labelH);
            ctx.DrawText(LabelText, _lookingFormat, labelRect, _lookingLabelBrush);
        }
        finally
        {
            // Restore original opacities so other draw passes are unaffected.
            _spinnerTrackBrush.Opacity  = prevTrackOp;
            _spinnerArcBrush.Opacity    = prevArcOp;
            _lookingLabelBrush.Opacity  = prevLabelOp;
        }
    }

    /// <summary>
    /// Draws the settings panel content (Task 8) inside the morphed card rect: three section labels
    /// (Base URL, API Key, Model) each over a rounded field box with its text and — in the focused
    /// field — a caret, then the model list (highlighting the selection, or the notice when empty),
    /// and a "Press Enter to save · Esc to cancel" hint at the foot.
    ///
    /// <para>Coordinate basis: <paramref name="panelLeft"/>/<paramref name="panelTop"/> and the
    /// width/height are TARGET px (the card rect the host derives from the shader geometry). All
    /// internal sizes scale off <paramref name="pillHeight"/> so the panel matches the overlay.</para>
    ///
    /// <para>The API key arrives already masked as dots in <see cref="SettingsView.ApiKeyMasked"/> —
    /// the overlay never receives the plaintext key.</para>
    /// </summary>
    public void DrawSettingsPanel(D2D.ID2D1DeviceContext ctx, int pillHeight, SettingsView view,
                                  float panelLeft, float panelTop, float panelWidth, float panelHeight)
    {
        if (!_initialized) return;
        EnsureFormats(pillHeight);
        if (_settingsFieldFormat is null) return;

        // Single layout source shared with the host hit-test (so draw + hit-test can't drift).
        var lay = new SettingsLayout(pillHeight, panelLeft, panelTop, panelWidth, panelHeight);
        float left = lay.Left, right = lay.Right;
        float labelH = lay.LabelH, boxH = lay.BoxH, rowH = lay.RowH;
        float boxRadius = lay.BoxRadius, textPadX = lay.TextPadX;

        // ---- Base URL field ---------------------------------------------------------------
        float y = lay.BaseUrlBoxTop - labelH;
        DrawFieldLabel(ctx, "Base URL", left, y, labelH);
        y += labelH;
        DrawFieldBox(ctx, view.BaseUrlText, view.BaseUrlCaret, view.BaseUrlFocused,
                     left, right, y, boxH, boxRadius, textPadX);

        // ---- API Key field (text is already masked to dots by the host) --------------------
        y = lay.ApiKeyBoxTop - labelH;
        DrawFieldLabel(ctx, "API Key", left, y, labelH);
        y += labelH;
        DrawFieldBox(ctx, view.ApiKeyMasked, view.ApiKeyCaret, view.ApiKeyFocused,
                     left, right, y, boxH, boxRadius, textPadX);

        // ---- Model label + list -----------------------------------------------------------
        DrawFieldLabel(ctx, "Model", left, lay.ModelListTop - labelH, labelH);
        y = lay.ModelListTop;

        // Reserve room for the hint at the foot; the list fills the gap between here and it.
        float hintH    = lay.HintH;
        float hintTop  = lay.HintTop;
        float listBottom = lay.ListBottom;

        if (view.Models.Count == 0)
        {
            // No models fetched yet — show the notice (or a neutral hint) in place of the list.
            string msg = view.Notice ?? "No models available.";
            var noticeRect = new Vortice.RawRectF(left, y, right, y + rowH);
            ctx.DrawText(msg, _settingsHintFormat!, noticeRect, _settingsHintBrush!);
        }
        else
        {
            float ry = y;
            for (int i = 0; i < view.Models.Count && ry + rowH <= listBottom; i++)
            {
                bool selected = i == view.SelectedModel;
                if (selected)
                {
                    var selRect = new D2D.RoundedRectangle(
                        new Vortice.RawRectF(left, ry, right, ry + rowH), boxRadius, boxRadius);
                    // Brighten the selection a touch more when the list itself is focused.
                    float prev = _settingsSelBrush!.Opacity;
                    _settingsSelBrush.Opacity = view.ModelFocused ? prev : prev * 0.6f;
                    ctx.FillRoundedRectangle(selRect, _settingsSelBrush);
                    _settingsSelBrush.Opacity = prev;
                }
                var rowRect = new Vortice.RawRectF(left + textPadX, ry, right - textPadX, ry + rowH);
                ctx.DrawText(view.Models[i], _settingsFieldFormat!, rowRect, _settingsTextBrush!);
                ry += rowH;
            }

            // If a notice is also present (e.g. fetch fell back to the saved model), surface it
            // under the list when there's room.
            if (view.Notice is { Length: > 0 } && ry + rowH <= listBottom)
            {
                var noticeRect = new Vortice.RawRectF(left, ry, right, ry + rowH);
                ctx.DrawText(view.Notice, _settingsHintFormat!, noticeRect, _settingsHintBrush!);
            }
        }

        // ---- Save / cancel hint at the foot -----------------------------------------------
        var hintRect = new Vortice.RawRectF(left, hintTop, right, hintTop + hintH);
        ctx.DrawText("Press Enter to save · Esc to cancel", _settingsHintFormat!, hintRect, _settingsHintBrush!);
    }

    /// <summary>Draws a small section label at the given top-left band.</summary>
    private void DrawFieldLabel(D2D.ID2D1DeviceContext ctx, string text, float left, float top, float labelH)
    {
        var rect = new Vortice.RawRectF(left, top, left + 1000f, top + labelH);
        ctx.DrawText(text, _settingsLabelFormat!, rect, _settingsLabelBrush!);
    }

    /// <summary>
    /// Draws one editable field box: a rounded fill (brighter when focused), the text, and a simple
    /// caret bar at the caret index when focused. The caret X is measured via a throw-away text
    /// layout of the prefix (same technique as the query caret in <see cref="Draw"/>).
    /// </summary>
    private void DrawFieldBox(D2D.ID2D1DeviceContext ctx, string text, int caretIndex, bool focused,
                              float left, float right, float top, float boxH, float radius, float textPadX)
    {
        var boxRect = new Vortice.RawRectF(left, top, right, top + boxH);
        var rounded = new D2D.RoundedRectangle(boxRect, radius, radius);
        ctx.FillRoundedRectangle(rounded, focused ? _settingsBoxFocusBrush! : _settingsBoxBrush!);

        float textLeft = left + textPadX;
        float textRight = right - textPadX;
        var textRect = new Vortice.RawRectF(textLeft, top, textRight, top + boxH);
        if (text.Length > 0)
            ctx.DrawText(text, _settingsFieldFormat!, textRect, _settingsTextBrush!);

        if (!focused) return;

        // Caret X: measure the prefix up to caretIndex via a throw-away layout.
        float caretX = textLeft;
        if (_dwriteFactory is not null && _settingsFieldFormat is not null)
        {
            float layoutW = MathF.Max(1f, textRight - textLeft);
            int ci = Math.Clamp(caretIndex, 0, text.Length);
            using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
                text, _settingsFieldFormat, layoutW, boxH);
            layout.HitTestTextPosition((uint)ci, false, out float cx, out float _cy, out _);
            caretX = textLeft + cx;
        }

        // Simple bright caret bar (reuse the prismatic gradient brush so the caret matches the query
        // caret's look). Falls back to the text brush if the gradient brush isn't available.
        float caretH = boxH * 0.60f;
        float caretTop = top + (boxH - caretH) * 0.5f;
        float caretW = 3f; // tunable
        var caretRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretX - caretW * 0.5f, caretTop, caretX + caretW * 0.5f, caretTop + caretH),
            caretW * 0.5f, caretW * 0.5f);
        if (_caretBrush is not null)
        {
            _caretBrush.StartPoint = new Vector2(caretX, caretTop);
            _caretBrush.EndPoint = new Vector2(caretX, caretTop + caretH);
            ctx.FillRoundedRectangle(caretRect, _caretBrush);
        }
        else
        {
            ctx.FillRoundedRectangle(caretRect, _settingsTextBrush!);
        }
    }

    /// <summary>
    /// Geometry fallback for the microphone when no Segoe icon font is installed: a
    /// rounded-rect capsule body, an arc cradle, a short stem, and a base line — all in the
    /// light-grey text colour. Drawn with the device context's stroke primitives.
    /// </summary>
    private void DrawMicGeometry(D2D.ID2D1DeviceContext ctx, float left, float right, float pillTop, float h, float micSize)
    {
        var brush = _micGeomBrush!;
        float cx = (left + right) * 0.5f;
        float cy = pillTop + h * 0.5f;

        float bodyW = micSize * 0.42f;
        float bodyH = micSize * 0.62f;
        float bodyTop = cy - micSize * 0.46f;
        float bodyBottom = bodyTop + bodyH;
        float bodyLeft = cx - bodyW * 0.5f;
        float bodyRight = cx + bodyW * 0.5f;
        float bodyRadius = bodyW * 0.5f;
        float stroke = MathF.Max(2f, micSize * 0.055f);

        // Capsule body (filled).
        var body = new D2D.RoundedRectangle(
            new Vortice.RawRectF(bodyLeft, bodyTop, bodyRight, bodyBottom),
            bodyRadius, bodyRadius);
        ctx.FillRoundedRectangle(body, brush);

        // Arc cradle (open U beneath the body) built as a path geometry.
        float cradleR = bodyW * 0.95f;
        float cradleCy = bodyBottom - bodyW * 0.15f;
        using (var cradle = ctx.Factory.CreatePathGeometry())
        {
            using (var sink = cradle.Open())
            {
                sink.BeginFigure(new Vector2(cx - cradleR, cradleCy), D2D.FigureBegin.Hollow);
                sink.AddArc(new D2D.ArcSegment
                {
                    Point = new Vector2(cx + cradleR, cradleCy),
                    Size = new Vortice.Mathematics.Size(cradleR, cradleR),
                    RotationAngle = 0f,
                    SweepDirection = D2D.SweepDirection.CounterClockwise,
                    ArcSize = D2D.ArcSize.Small,
                });
                sink.EndFigure(D2D.FigureEnd.Open);
                sink.Close();
            }
            ctx.DrawGeometry(cradle, brush, stroke);
        }

        // Short vertical stem from the cradle down to the base.
        float stemTop = cradleCy + cradleR * 0.18f;
        float baseY = cy + micSize * 0.5f;
        ctx.DrawLine(new Vector2(cx, stemTop), new Vector2(cx, baseY), brush, stroke);

        // Base line.
        float baseHalf = bodyW * 0.6f;
        ctx.DrawLine(new Vector2(cx - baseHalf, baseY), new Vector2(cx + baseHalf, baseY), brush, stroke);
    }

    public void Dispose()
    {
        _settingsHintBrush?.Dispose();
        _settingsSelBrush?.Dispose();
        _settingsBoxFocusBrush?.Dispose();
        _settingsBoxBrush?.Dispose();
        _settingsTextBrush?.Dispose();
        _settingsLabelBrush?.Dispose();
        _settingsHintFormat?.Dispose();
        _settingsFieldFormat?.Dispose();
        _settingsLabelFormat?.Dispose();
        _gearFormat?.Dispose();
        _lookingLabelBrush?.Dispose();
        _spinnerArcBrush?.Dispose();
        _spinnerTrackBrush?.Dispose();
        _lookingFormat?.Dispose();
        _citationBrush?.Dispose();
        _errorBrush?.Dispose();
        _answerBrush?.Dispose();
        _answerFormat?.Dispose();
        _micGeomBrush?.Dispose();
        _caretBlueBrush?.Dispose();
        _caretRedBrush?.Dispose();
        _caretBrush?.Dispose();
        _caretStops?.Dispose();
        _textBrush?.Dispose();
        _micFormat?.Dispose();
        _textFormat?.Dispose();
        _dwriteFactory?.Dispose();
        _initialized = false;
    }
}
