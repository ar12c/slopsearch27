using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

using Spotlight.Shell.Motion;
using Spotlight.Core.Animation;
using Spotlight.Core.Markdown;
using Vortice.Mathematics;
using Vortice.DirectWrite;
using D2D = Vortice.Direct2D1;

namespace Spotlight.Shell.Render;

/// <summary>
/// A single answer row handed to the overlay for rendering. <see cref="Text"/> is the DISPLAY text
/// (block markers already stripped by the view model). <see cref="Block"/> selects block styling
/// (heading size, bullet/quote decoration, code-block background) and <see cref="OrderedNumber"/> is
/// the list number for <see cref="MarkdownBlock.Ordered"/> rows. Decoupled from the App-layer view
/// model so the renderer has no upward dependency.
/// </summary>
internal readonly record struct RenderRow(string Text, bool IsError, bool IsCitation,
    MarkdownBlock Block = MarkdownBlock.Paragraph, int OrderedNumber = 0);

/// <summary>Which settings text field a hit-test landed in (Render-side; the host maps its own
/// <c>SettingsPanel.Field</c> to this so Render keeps no upward dependency on App).</summary>
internal enum SettingsField { BaseUrl, ApiKey }

/// <summary>
/// A text selection spanning the streamed answer rows: from (<see cref="StartRow"/>,
/// <see cref="StartChar"/>) to (<see cref="EndRow"/>, <see cref="EndChar"/>), each char index an
/// insertion-point within that row's text. The pair may be "backwards" (anchor after caret) while
/// dragging up/left; <see cref="Normalized"/> returns it in document order.
/// </summary>
internal readonly record struct AnswerSelection(int StartRow, int StartChar, int EndRow, int EndChar)
{
    /// <summary>True when start == end (nothing selected).</summary>
    public bool IsEmpty => StartRow == EndRow && StartChar == EndChar;

    /// <summary>Returns the selection ordered so start ≤ end in document order.</summary>
    public AnswerSelection Normalized()
        => (StartRow < EndRow || (StartRow == EndRow && StartChar <= EndChar))
            ? this
            : new AnswerSelection(EndRow, EndChar, StartRow, StartChar);
}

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

    // The placeholder string actually drawn this frame. Defaults to PlaceholderText (top pill /
    // Idle); the renderer sets it to "Ask" for the answered-panel follow-up bar before calling Draw.
    private string _activePlaceholder = PlaceholderText;

    /// <summary>Placeholder prompt for the NEXT <see cref="Draw"/> (empty field). Set per-call by the
    /// renderer: "Search or Ask" for the top pill, "Ask" for the answered-panel follow-up bar.</summary>
    public string ActivePlaceholder
    {
        get => _activePlaceholder;
        set => _activePlaceholder = string.IsNullOrEmpty(value) ? PlaceholderText : value;
    }

    // Segoe Fluent Icons / Segoe MDL2 microphone glyph.
    private const string MicGlyph = "";

    // Segoe Fluent Icons / Segoe MDL2 settings (gear) glyph — used ONLY for the answer-panel chrome
    // gear button (DrawGlassButton / DrawCardChrome). The Ask-bar left glyph is now the paperclip.
    private const string GearGlyph = "";

    // Segoe Fluent Icons Attach glyph (U+E723), drawn to the LEFT of the mic in the Ask bar as
    // the attach-files affordance (Task 4). Same icon font as GearGlyph/MicGlyph; same size factor as
    // the old Ask-bar paperclip/attach so the layout is unchanged. The chrome gear (DrawGlassButton) is unaffected.
    private const string PaperclipGlyph = "";

    // Paperclip/attach and chrome-gear icon glyph size as a fraction of the Ask-bar pill height
    // (slightly smaller than the mic). Used in EnsureFormats (_gearFormat size) and the Ask-bar
    // paperclip draw pass so format and draw stay in sync. The chrome gear reuses _gearFormat.
    private const float GearIconFactor = 0.30f;

    // ---- Device-independent (DirectWrite) -------------------------------------
    private IDWriteFactory3? _dwriteFactory;
    private IDWriteTextFormat? _textFormat;     // typed query text
    private float _queryLineH = 1f;             // measured height of ONE wrapped query line (px); set in EnsureFormats
    private float _queryScrollY;                // vertical scroll offset (px) of the query text once it exceeds QueryMaxLines
    // Mic + gear fade: 1 = fully shown (empty field), 0 = hidden (typing). Eased toward the target
    // each Draw so the icons fade out/in instead of popping. _iconFadeLastSec carries dt.
    private float _iconFade = 1f;
    private double _iconFadeLastSec = -1.0;
    // The query pill grows to at most this many lines; beyond that the text scrolls inside it.
    private const int QueryMaxLines = 6;
    private IDWriteTextFormat? _placeholderFormat; // "Search or Ask" prompt (bold)
    private IDWriteTextFormat? _micFormat;      // microphone icon glyph
    private bool _micFontAvailable;

    // ---- Task 8: settings panel (gear glyph + editable fields + model list) ----
    // The gear shares the icon font + availability probe with the mic. Section labels, field text,
    // model rows, and the save/cancel hint use dedicated formats so their sizes scale independently.
    private IDWriteTextFormat? _gearFormat;       // gear icon glyph (icon font; falls back with the mic)
    private IDWriteTextFormat? _settingsLabelFormat; // small section labels ("Base URL", "API Key", "Model")
    private IDWriteTextFormat? _settingsFieldFormat; // editable field + model-row body text
    private IDWriteTextFormat? _settingsHintFormat;  // "Press Enter to save · Esc to cancel" hint
    // Attach-button rect in TARGET px, valid after Draw. Exposed as AttachRect so a later task can
    // wire it to a file picker (Task 5). Updated unconditionally (regardless of field text) since
    // attaching files makes sense whether or not the user has already typed text.
    private Vortice.RawRectF _attachRect;

    /// <summary>The paperclip/attach button's bounding rect in TARGET px. Valid only after
    /// <see cref="Draw"/> has run for the current frame; exposed for future file-picker wiring.</summary>
    public Vortice.RawRectF AttachRect => _attachRect;

    // ---- Task 5: attachment chip row (above the Ask bar) ----------------------
    // Per-chip ✕ remove hit rects in TARGET px, set during DrawAttachmentChips and exposed so the
    // host can hit-test a remove click (index i → RemoveAttachment(i)). Cleared by
    // ClearAttachChipRects when no chips draw, mirroring ClearChromeRects.
    private readonly List<Vortice.RawRectF> _attachChipRemoveRects = new();

    /// <summary>Per-chip ✕ remove hit rects in TARGET px (index == attachment index). Valid only after
    /// <see cref="DrawAttachmentChips"/> ran this frame; emptied by <see cref="ClearAttachChipRects"/>
    /// when no chip row is drawn. The host hit-tests these to remove an attachment.</summary>
    public IReadOnlyList<Vortice.RawRectF> AttachChipRemoveRects => _attachChipRemoveRects;

    /// <summary>Clears the chip ✕ hit rects so a stale rect can't be clicked when no chips are shown.</summary>
    public void ClearAttachChipRects() => _attachChipRemoveRects.Clear();

    // Close/settings button rects in TARGET px, valid after DrawCardChrome — the host hit-tests these.
    private Vortice.RawRectF _closeRect;
    private Vortice.RawRectF _settingsRect;

    /// <summary>The close (✕) button's rect in TARGET px. Valid only after <see cref="DrawCardChrome"/>;
    /// reset to default by <see cref="ClearChromeRects"/> when the answer panel isn't shown.</summary>
    public Vortice.RawRectF CloseRect => _closeRect;
    /// <summary>The settings (⚙ gear) button's rect in TARGET px. See <see cref="CloseRect"/>.</summary>
    public Vortice.RawRectF SettingsRect => _settingsRect;

    /// <summary>Clears the chrome hit rects so stale rects can't be clicked when the panel is hidden.</summary>
    public void ClearChromeRects() { _closeRect = default; _settingsRect = default; }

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
    /// <param name="BaseUrlSelStart">Selection start index in Base URL (-1 / == end when no selection).</param>
    /// <param name="BaseUrlSelEnd">Selection end index in Base URL.</param>
    /// <param name="ApiKeySelStart">Selection start index in the masked API key.</param>
    /// <param name="ApiKeySelEnd">Selection end index in the masked API key.</param>
    public readonly record struct SettingsView(
        string BaseUrlText, int BaseUrlCaret, bool BaseUrlFocused,
        string ApiKeyMasked, int ApiKeyCaret, bool ApiKeyFocused,
        IReadOnlyList<string> Models, int SelectedModel, bool ModelFocused,
        string? Notice,
        int BaseUrlSelStart = -1, int BaseUrlSelEnd = -1,
        int ApiKeySelStart = -1, int ApiKeySelEnd = -1,
        float ModelScrollOffset = 0f);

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
    // Vertical grey gradient (bright grey top → darker grey bottom) for the pill's query/placeholder
    // text and the mic/gear icon glyphs. Endpoints are set per-Draw to span the text/icon band.
    private D2D.ID2D1GradientStopCollection? _textGradientStops;
    private D2D.ID2D1LinearGradientBrush? _textGradientBrush;
    private D2D.ID2D1GradientStopCollection? _caretStops;
    private D2D.ID2D1LinearGradientBrush? _caretBrush;
    // Faint chromatic offset copies of the caret (reddish / bluish) at low opacity.
    private D2D.ID2D1SolidColorBrush? _caretRedBrush;
    private D2D.ID2D1SolidColorBrush? _caretBlueBrush;
    // Fallback mic geometry brush (used only if the icon font is unavailable).
    private D2D.ID2D1SolidColorBrush? _micGeomBrush;

    // ---- Answer rows (Task 4: plain text below the pill) ----------------------
    private IDWriteTextFormat? _answerFormat;   // answer body rows
    private IDWriteTextFormat? _questionFormat; // regular-weight text inside the question chat bubble
    private D2D.ID2D1SolidColorBrush? _answerBrush;    // normal answer text (near-white)
    private D2D.ID2D1SolidColorBrush? _errorBrush;     // red-ish error rows
    private D2D.ID2D1SolidColorBrush? _citationBrush;  // dimmed citation chips
    // Question chat-bubble glass: a subtle white-tint fill with a slightly brighter 1px rim, drawn as
    // a right-aligned rounded "user message" bubble at the card top (replaces the old bold title).
    private D2D.ID2D1SolidColorBrush? _bubbleFillBrush; // subtle white tint fill
    private D2D.ID2D1SolidColorBrush? _bubbleRimBrush;  // slightly brighter rim
    private D2D.ID2D1SolidColorBrush? _bubbleTextBrush; // white question text
    // Markdown block decoration brushes (Task 8 — styled answer rendering):
    //   _codeBlockBgBrush — subtle translucent fill behind a fenced code-block line.
    //   _quoteBarBrush     — thin vertical accent bar in the gutter of a blockquote line.
    // Both legible over the dark glass; opacities chosen to stay subordinate to the body text.
    private D2D.ID2D1SolidColorBrush? _codeBlockBgBrush;
    private D2D.ID2D1SolidColorBrush? _quoteBarBrush;

    // Monospace family for inline `code` runs and CodeBlock rows. Consolas ships on every
    // supported Windows; DirectWrite substitutes a mono fallback if it were ever absent.
    private const string MonoFontFamily = "Consolas";

    // ---- Task 5: "Looking into it…" orb cluster + label (crossfades out as LookToAnswer→1) -----
    // Orb cluster: 6 orbs driven by OrbLoader.Compute from elapsed seconds.
    //   _orbGlowBrush — faint wide glow halo painted behind each orb
    //   _orbCoreBrush — bright filled core of each orb
    // Label:  ~14.5px Segoe UI, rgba(255,255,255,.86), single line, no wrap.
    // All sizes are tunable — they are expressed as pill-height fractions so they scale
    // with the looking pill, which is smaller than the answer card.
    private IDWriteTextFormat? _lookingFormat;          // "Looking into it…" label
    private D2D.ID2D1SolidColorBrush? _orbGlowBrush;  // faint wide glow halo around each orb
    private D2D.ID2D1SolidColorBrush? _orbCoreBrush;  // bright filled core of each orb
    private D2D.ID2D1SolidColorBrush? _lookingLabelBrush; // label text

    // Answer-panel chrome (close/settings) — pure-glass buttons: white, opacity set per sub-draw
    // (faint fill, brighter rim, bright glyph) so the buttons read as glass with NO black gradient.
    private D2D.ID2D1SolidColorBrush? _chromeBrush;

    // ---- Task 8: settings panel brushes -------------------------------------
    // All legible over the dark glass. Tunable colours; opacities chosen for hierarchy.
    private D2D.ID2D1SolidColorBrush? _settingsLabelBrush;  // section labels (dim grey)
    private D2D.ID2D1SolidColorBrush? _settingsTextBrush;   // field + row body (near-white)
    private D2D.ID2D1SolidColorBrush? _settingsBoxBrush;    // field-box fill (faint white)
    private D2D.ID2D1SolidColorBrush? _settingsBoxFocusBrush; // focused field-box fill (brighter)
    private D2D.ID2D1SolidColorBrush? _settingsSelBrush;    // selected model-row highlight fill
    private D2D.ID2D1SolidColorBrush? _settingsHintBrush;   // save/cancel hint + notice (dim)

    // Text-selection highlight band, drawn behind selected text in the query field, settings
    // fields, and answer rows (translucent blue so the text reads through it).
    private D2D.ID2D1SolidColorBrush? _selectionBrush;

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

    // Cache of measured wrapped row heights, keyed on "intWrapWidth|text". Avoids rebuilding a
    // DirectWrite layout for every settled row every frame; only the streaming last row misses.
    // Cleared whenever the row set resets (new query) and defensively bounded so it can't grow
    // without limit as the final row's text streams in.
    private readonly Dictionary<string, float> _rowHeightCache = new();

    // Single-entry memo for the question bubble's raw text measure. The question only changes on
    // Submit and cardW/pillH are stable per-frame, so hit-rate is ~100%. Storing W+H alongside the
    // key lets MeasureQuestionBubbleHeight and DrawQuestionBubble share one IDWriteTextLayout per
    // submit event rather than one per caller per frame. DrawQuestionBubble still creates its own
    // draw layout per frame (like the per-row layouts in DrawAnswerRows); only the measured width+height
    // is cached here in _bubbleCache. Tuple field order matches the EnsureBubbleMeasure check order so
    // key and value fields stay visually grouped and can never go partially stale.
    private (string? Question, int PillH, float CardW, float W, float H) _bubbleCache;

    // Answer-card text padding as a fraction of pill height. Used for the LEFT inset (here) AND the
    // TOP inset (GlassRenderer._rowsTopPx references this same constant) so the answer text sits with
    // equal padding from the card's top and left edges. The right inset uses it too → symmetric
    // horizontal padding. Tunable.
    public const float AnswerPadFrac = 0.30f;

    // Private DirectWrite collection holding the bundled Satoshi fonts (loaded from files next to the
    // exe, not installed system-wide) and the family name to request from it. Null + "Segoe UI" if
    // loading failed, in which case all text formats fall back to the system font.
    private IDWriteFontCollection? _appFontCollection;
    private string _appFontFamily = "Segoe UI";

    // Per-row reveal tuning constants (all tunable by adjusting the values; the
    // web-demo reference is in web-demo/spotlight-demo.html, .row + @keyframes rowReveal).
    // Rise: from 16 logical px down to 0 (Spring curve overshoots past 0 → small rebound,
    //       then settles to 0). Pushed larger than the original 9px for a more pronounced lift.
    private const float RevealRiseFrom    = 16f;   // start Y offset (logical px, positive = below)  (tunable)
    private const float RevealDuration    = 0.55f; // total rise duration in seconds — slower settle  (tunable)
    private const float RevealOpacityDur  = 0.34f; // opacity ramp duration                           (tunable)
    // Stagger: rows that appear in the same frame get a per-index stagger so they cascade
    // rather than all appearing at once. ~110ms per index gives a clearer line-by-line cascade.
    private const float RevealStagger     = 0.11f; // seconds between consecutive row start times     (tunable)
    // Blur approximation: for the first BlurFraction of the reveal draw the text twice
    // more with tiny ±1.5px Y offsets at BlurAlphaScale fraction of the row's current opacity.
    // This fakes a directional motion-blur/softness during the rise without a real GPU blur.
    // Set BlurAlphaScale = 0f to disable the faked blur and use pure opacity+rise only.
    private const float BlurFraction      = 0.55f; // portion of reveal where the fake blur is active (tunable)
    private const float BlurAlphaScale    = 0.30f; // opacity of each extra ghost pass              (tunable)
    private const float BlurOffsetPx      = 1.5f;  // Y offset for each ghost pass (px)              (tunable)

    /// <summary>
    /// Creates the DirectWrite factory + text formats (device-independent) and the
    /// Direct2D brushes (device-dependent) from the passed-in device context.
    /// </summary>
    public void Initialize(D2D.ID2D1DeviceContext ctx)
    {
        if (_initialized) return;

        // ---- DirectWrite (device-independent) ---------------------------------
        // IDWriteFactory3 (Win8.1+) gives us the font-set/collection APIs used to load the bundled
        // Satoshi fonts without installing them system-wide.
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory3>();
        TryLoadAppFonts();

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

        // Bright-grey (top) → darker-grey (bottom) vertical gradient for the pill text + icons.
        var textGradStops = new D2D.GradientStop[]
        {
            new() { Position = 0f, Color = new Color4(0.98f, 0.98f, 1.00f, 1f) }, // bright grey (top)
            new() { Position = 1f, Color = new Color4(0.50f, 0.51f, 0.56f, 1f) }, // darker grey (bottom)
        };
        _textGradientStops = ctx.CreateGradientStopCollection(textGradStops);
        _textGradientBrush = ctx.CreateLinearGradientBrush(
            new D2D.LinearGradientBrushProperties
            {
                StartPoint = new Vector2(0f, 0f),
                EndPoint = new Vector2(0f, 1f),
            },
            _textGradientStops);

        // Vertical PALE rainbow gradient for the prismatic caret (pastel — each hue mixed
        // ~halfway to white so the caret reads soft, not neon):
        //   top    -> pale peach/yellow
        //   middle -> pale mint / cyan
        //   bottom -> pale periwinkle / lavender
        var stops = new D2D.GradientStop[]
        {
            new() { Position = 0.00f, Color = new Color4(1.00f, 0.80f, 0.58f, 1f) }, // pale peach
            new() { Position = 0.22f, Color = new Color4(1.00f, 0.92f, 0.62f, 1f) }, // pale yellow
            new() { Position = 0.45f, Color = new Color4(0.64f, 0.95f, 0.77f, 1f) }, // pale mint
            new() { Position = 0.62f, Color = new Color4(0.62f, 0.92f, 0.97f, 1f) }, // pale cyan
            new() { Position = 0.82f, Color = new Color4(0.64f, 0.77f, 1.00f, 1f) }, // pale periwinkle
            new() { Position = 1.00f, Color = new Color4(0.80f, 0.67f, 1.00f, 1f) }, // pale lavender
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

        // Question chat-bubble glass (right-aligned user bubble): a subtle white-tint fill with a
        // slightly brighter 1px rim, and crisp white text. Opacities are tunable.
        _bubbleFillBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.14f)); // tunable
        _bubbleRimBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.22f)); // tunable
        _bubbleTextBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 1.0f));  // tunable

        // Markdown block decorations: faint white code-block panel + a soft accent bar for quotes.
        _codeBlockBgBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.06f)); // tunable
        _quoteBarBrush    = ctx.CreateSolidColorBrush(new Color4(0.62f, 0.68f, 0.86f, 0.55f)); // tunable

        // Task 5 — orb cluster brushes (opacity tuned per-draw from lookAlpha).
        // Glow: white at 25% base opacity (wide halo). Core: full white (opacity applied per-draw). Label: white at 86%.
        _orbGlowBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.25f));
        _orbCoreBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 1.0f));
        _lookingLabelBrush  = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 0.86f));
        _chromeBrush = ctx.CreateSolidColorBrush(new Color4(1.0f, 1.0f, 1.0f, 1.0f));

        // Task 8 — settings panel brushes (all tunable; chosen to read over the dark glass).
        _settingsLabelBrush     = ctx.CreateSolidColorBrush(new Color4(0.70f, 0.72f, 0.78f, 0.85f)); // dim label
        _settingsTextBrush      = ctx.CreateSolidColorBrush(new Color4(0.95f, 0.95f, 0.97f, 1.00f)); // body text
        _settingsBoxBrush       = ctx.CreateSolidColorBrush(new Color4(1.00f, 1.00f, 1.00f, 0.07f)); // field box
        _settingsBoxFocusBrush  = ctx.CreateSolidColorBrush(new Color4(1.00f, 1.00f, 1.00f, 0.14f)); // focused box
        _settingsSelBrush       = ctx.CreateSolidColorBrush(new Color4(0.35f, 0.55f, 1.00f, 0.30f)); // selected row
        _settingsHintBrush      = ctx.CreateSolidColorBrush(new Color4(0.66f, 0.68f, 0.74f, 0.80f)); // hint / notice

        // Selection highlight band (translucent blue) used by all three text surfaces.
        _selectionBrush         = ctx.CreateSolidColorBrush(new Color4(0.40f, 0.60f, 1.00f, 0.40f));

        _initialized = true;
    }

    private int _builtForHeight;

    /// <summary>
    /// Loads the bundled Satoshi fonts (copied next to the exe under <c>Fonts/</c> by the .csproj)
    /// into a private DirectWrite font collection and records the font's family name. The collection
    /// is passed to <c>CreateTextFormat</c> so the app renders in Satoshi without the fonts being
    /// installed system-wide. Any failure (missing files, unsupported OS) leaves
    /// <see cref="_appFontCollection"/> null and the family at "Segoe UI" — the app still runs.
    /// </summary>
    private void TryLoadAppFonts()
    {
        try
        {
            string dir = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Fonts");
            string[] files =
            {
                System.IO.Path.Combine(dir, "Satoshi-Variable.ttf"),
                System.IO.Path.Combine(dir, "Satoshi-VariableItalic.ttf"),
            };

            IDWriteFontSet fontSet;
            using (IDWriteFontSetBuilder builder = _dwriteFactory!.CreateFontSetBuilder())
            using (IDWriteFontSetBuilder1 builder1 = builder.QueryInterface<IDWriteFontSetBuilder1>())
            {
                bool added = false;
                foreach (string path in files)
                {
                    if (!System.IO.File.Exists(path)) continue;
                    using IDWriteFontFile file = _dwriteFactory!.CreateFontFileReference(path);
                    builder1.AddFontFile(file);
                    added = true;
                }
                if (!added) return; // no font files found — keep the Segoe UI fallback
                fontSet = builder1.CreateFontSet();
            }

            using (fontSet)
            {
                IDWriteFontCollection1 collection = _dwriteFactory!.CreateFontCollectionFromFontSet(fontSet);
                if (collection.FontFamilyCount == 0) { collection.Dispose(); return; }

                using (IDWriteFontFamily family = collection.GetFontFamily(0))
                using (IDWriteLocalizedStrings names = family.FamilyNames)
                {
                    if (names.Count > 0) _appFontFamily = names.GetString(0);
                }
                _appFontCollection = collection;
            }
        }
        catch
        {
            _appFontCollection = null;
            _appFontFamily = "Segoe UI";
        }
    }

    /// <summary>
    /// Builds a text format in the app font (the loaded Satoshi collection when available, else the
    /// system "Segoe UI"). Centralises the collection-vs-no-collection CreateTextFormat overload pick.
    /// </summary>
    private IDWriteTextFormat MakeAppTextFormat(FontWeight weight, FontStyle style, FontStretch stretch, float size)
        => _appFontCollection is not null
            ? _dwriteFactory!.CreateTextFormat(_appFontFamily, _appFontCollection, weight, style, stretch, size)
            : _dwriteFactory!.CreateTextFormat(_appFontFamily, weight, style, stretch, size);

    /// <summary>
    /// Caret blink envelope for a wall-clock time (seconds): a ~1.1s cycle that fades the caret in,
    /// holds it on, fades it out, and holds it off — short fades give soft edges so the glow eases
    /// rather than hard-popping. Returns 0 (hidden) … 1 (fully visible).
    /// </summary>
    private static float BlinkAlpha(double tSec)
    {
        const float period = 1.1f;   // full on+off cycle (s)
        const float fade   = 0.12f;  // fade length at each on→off / off→on transition (s)
        float p = (float)(tSec % period);
        float half = period * 0.5f;
        if (p < half)                       // ON phase: fade in, then hold fully visible
            return p < fade ? p / fade : 1f;
        float q = p - half;                 // OFF phase: fade out, then hold hidden
        return q < fade ? 1f - q / fade : 0f;
    }

    /// <summary>
    /// (Re)builds the DirectWrite text formats for the given pill height. Cheap to call;
    /// only rebuilds when the height changes. Probes for an icon font so the mic falls back
    /// to drawn geometry if neither Segoe icon font is installed.
    /// </summary>
    private void EnsureFormats(int height)
    {
        if (_builtForHeight == height && _textFormat is not null) return;

        _textFormat?.Dispose();
        _placeholderFormat?.Dispose();
        _micFormat?.Dispose();
        _answerFormat?.Dispose();
        _questionFormat?.Dispose();

        float bodySize = height * 0.30f; // ~45px at h=150

        // Match the placeholder ("Search or Ask") weight so typed text reads identically — Medium (500).
        _textFormat = MakeAppTextFormat(
            FontWeight.Medium,
            FontStyle.Normal,
            FontStretch.Normal,
            bodySize);
        // Top-aligned (Near) + word-wrap so a long query flows onto new lines and the pill grows
        // downward to fit (the host measures the same wrap via MeasureQueryPillHeight). A single line
        // still appears vertically centred because Draw insets the text rect by QueryTopPad(h).
        _textFormat.TextAlignment = TextAlignment.Leading;
        _textFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _textFormat.WordWrapping = WordWrapping.Wrap;

        // Height of ONE query line at this font — used to centre a single line and to compute the
        // symmetric top/bottom padding as the pill grows. Measured once per format (re)build.
        using (IDWriteTextLayout probe = _dwriteFactory!.CreateTextLayout("Ag", _textFormat, 10000f, 1000f))
            _queryLineH = probe.Metrics.Height;

        // Placeholder prompt ("Search or Ask") — same size/layout as the typed text, weight 500 (Medium).
        _placeholderFormat = MakeAppTextFormat(
            FontWeight.Medium,
            FontStyle.Normal,
            FontStretch.Normal,
            bodySize);
        _placeholderFormat.TextAlignment = TextAlignment.Leading;
        _placeholderFormat.ParagraphAlignment = ParagraphAlignment.Center;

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
        _answerFormat = MakeAppTextFormat(
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            answerSize);
        _answerFormat.TextAlignment = TextAlignment.Leading;
        _answerFormat.ParagraphAlignment = ParagraphAlignment.Near;
        // Wrap answer rows within the card width. EmergencyBreak wraps at word boundaries
        // AND breaks an overlong unbreakable token (e.g. a raw URL) so nothing runs off the
        // right edge. Pair it with a UNIFORM line pitch equal to the legacy single-line row
        // height (h*0.26) so single-line rows keep their exact vertical rhythm and wrapped
        // visual lines stack at the same pitch. baseline ≈ 80% of the line box (Segoe UI).
        _answerFormat.WordWrapping = WordWrapping.EmergencyBreak;
        float answerLineH = height * 0.26f;
        _answerFormat.SetLineSpacing(LineSpacingMethod.Uniform, answerLineH, answerLineH * 0.8f);

        // Question chat-bubble text (macOS / Apple-Intelligence user bubble). Regular weight — NOT the
        // old bold title — sized between the query (0.30) and answer body (0.20). Wraps within the
        // bubble's content width so a long question grows the bubble downward (the renderer measures
        // the same wrap to offset the rows below the bubble).
        float questionSize = height * 0.22f;
        _questionFormat = MakeAppTextFormat(
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            questionSize);
        _questionFormat.TextAlignment = TextAlignment.Leading;
        _questionFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _questionFormat.WordWrapping = WordWrapping.Wrap;

        // Task 5 — "Looking into it…" label format.
        // ~14.5px at a 60px pill height (height * 0.242). Tune the coefficient for visual weight.
        // Single line, horizontally/vertically centred — the layout rect is sized to the label.
        _lookingFormat?.Dispose();
        float lookingSize = height * 0.242f; // ≈14.5px at h=60  (tunable)
        _lookingFormat = MakeAppTextFormat(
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
        float gearSize = height * GearIconFactor; // slightly smaller than the mic (tunable)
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
        _settingsLabelFormat = MakeAppTextFormat(FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, labelSize);
        _settingsLabelFormat.TextAlignment = TextAlignment.Leading;
        _settingsLabelFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _settingsLabelFormat.WordWrapping = WordWrapping.NoWrap;

        float fieldSize = height * 0.165f; // editable field + model rows (tunable)
        _settingsFieldFormat = MakeAppTextFormat(FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, fieldSize);
        _settingsFieldFormat.TextAlignment = TextAlignment.Leading;
        _settingsFieldFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _settingsFieldFormat.WordWrapping = WordWrapping.NoWrap;

        float hintSize = height * 0.12f; // save/cancel hint + notice (tunable)
        _settingsHintFormat = MakeAppTextFormat(FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, hintSize);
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
                     float pillLeft = 0f, float pillTop = 0f,
                     int querySelStart = -1, int querySelEnd = -1)
    {
        if (!_initialized) return;
        EnsureFormats(height);

        float h = height;
        float w = width;

        bool hasText = queryText.Length > 0;

        // ---- Query text geometry (wrap + top-aligned, grows downward) --------
        // Left edge ~ h*0.52; right leaves room for the mic/gear. Offsets are relative to the
        // pill's top-left. h is the BASE (single-line) pill height so fonts/padding/icons stay a
        // constant size as the pill GROWS taller — the grown height is a pure geometry concern.
        float textLeft  = pillLeft + QueryTextLeftOffset(h);
        float textRight = pillLeft + w - QueryTextRightInset(h);
        float wrapW = MathF.Max(1f, textRight - textLeft);

        // A single line sits vertically centred in the base height; extra wrapped lines flow
        // downward from this same top while the pill grows to keep the bottom padding symmetric.
        float topPad  = MathF.Max(0f, (h - _queryLineH) * 0.5f);
        float textTop = pillTop + topPad;

        // Build ONE layout for the query and reuse it for caret hit-testing, the selection band,
        // and drawing — so all three agree on exactly where each glyph/line falls.
        // When the query exceeds QueryMaxLines, the pill stops growing and the text SCROLLS inside
        // it: _queryScrollY is nudged each frame to keep the caret's line within the visible band.
        float visibleH = QueryMaxLines * _queryLineH;   // text region height once the pill is capped
        IDWriteTextLayout? queryLayout = null;
        float caretCx, caretLineTop, contentH, scrollY = 0f;
        if (hasText && _dwriteFactory is not null && _textFormat is not null)
        {
            int ci = Math.Clamp(caretIndex, 0, queryText.Length);
            queryLayout = _dwriteFactory.CreateTextLayout(queryText, _textFormat, wrapW, 100000f);
            contentH = queryLayout.Metrics.Height;

            // isTrailingHit=false → leading edge of the char at ci. caretY is the top of that
            // glyph's visual LINE (relative to the layout origin), so multi-line carets land right.
            queryLayout.HitTestTextPosition((uint)ci, false,
                out float caretX, out float caretY, out _);

            // Keep the caret's line visible: minimal scroll up/down, clamped to the content.
            if (contentH > visibleH + 0.5f)
            {
                float maxScroll = contentH - visibleH;
                if (caretY < _queryScrollY) _queryScrollY = caretY;
                else if (caretY + _queryLineH > _queryScrollY + visibleH) _queryScrollY = caretY + _queryLineH - visibleH;
                _queryScrollY = Math.Clamp(_queryScrollY, 0f, maxScroll);
            }
            else _queryScrollY = 0f;
            scrollY = _queryScrollY;

            caretCx = textLeft + caretX;
            caretLineTop = textTop + caretY - scrollY;   // drawn caret line top (scrolled)
        }
        else
        {
            contentH = _queryLineH;
            _queryScrollY = 0f;
            // Placeholder mode: sit just left of the placeholder text (small gap before it).
            caretCx = pillLeft + h * 0.47f;
            caretLineTop = pillTop + (h - _queryLineH) * 0.5f;
        }

        // ---- Caret geometry (centred within its own line) --------------------
        float caretH = h * 0.30f;   // short bar (tunable)
        float caretW = 4f;
        float caretTop    = caretLineTop + (_queryLineH - caretH) * 0.5f;
        float caretBottom = caretTop + caretH;
        float caretLeft   = caretCx - caretW * 0.5f;
        float caretRight  = caretCx + caretW * 0.5f;
        float caretRadius = caretW * 0.5f;

        // Grey text/icon gradient spans the VISIBLE text band (bright top → dark bottom) so every
        // wrapped line carries the same shading whether or not the text is scrolled. Reused for the
        // mic/gear glyphs below.
        _textGradientBrush!.StartPoint = new Vector2(0f, textTop);
        _textGradientBrush!.EndPoint   = new Vector2(0f, textTop + MathF.Min(MathF.Max(_queryLineH, contentH), visibleH));

        // ---- Draw text or placeholder ----------------------------------------
        if (hasText && queryLayout is not null)
        {
            // Clip the text/selection to the visible band when scrolling so scrolled-off lines
            // are hidden (and the rounded pill never shows text past its capped height).
            bool clip = contentH > visibleH + 0.5f;
            if (clip)
                ctx.PushAxisAlignedClip(
                    new Vortice.RawRectF(pillLeft, textTop, pillLeft + w, textTop + visibleH),
                    D2D.AntialiasMode.Aliased);

            float drawTop = textTop - scrollY;

            // Selection highlight: one rounded band per visual line the selection covers
            // (HitTestTextRange returns a metrics rect per line, so it follows wrapped lines).
            if (querySelStart >= 0 && querySelEnd > querySelStart && _selectionBrush is not null)
            {
                int a = Math.Clamp(querySelStart, 0, queryText.Length);
                int b = Math.Clamp(querySelEnd,   0, queryText.Length);
                if (b > a)
                {
                    foreach (HitTestMetrics m in queryLayout.HitTestTextRange(
                                 (uint)a, (uint)(b - a), textLeft, drawTop))
                    {
                        if (m.Width <= 0f) continue;
                        var band = new D2D.RoundedRectangle(
                            new Vortice.RawRectF(m.Left, m.Top, m.Left + m.Width, m.Top + m.Height), 3f, 3f);
                        ctx.FillRoundedRectangle(band, _selectionBrush);
                    }
                }
            }
            // Typed query text uses a FLAT colour (no vertical gradient) — the gradient is kept
            // only for the placeholder prompt and the mic/gear glyphs.
            ctx.DrawTextLayout(new Vector2(textLeft, drawTop), queryLayout,
                (D2D.ID2D1Brush)_textBrush!, D2D.DrawTextOptions.None);

            if (clip) ctx.PopAxisAlignedClip();
        }
        else
        {
            // Placeholder: bold prompt, vertically centred in the base height, same grey gradient.
            var phRect = new Vortice.RawRectF(textLeft, pillTop, textRight, pillTop + h);
            ctx.DrawText(_activePlaceholder, _placeholderFormat ?? _textFormat!, phRect,
                _textGradientBrush ?? (D2D.ID2D1Brush)_textBrush!);
        }
        queryLayout?.Dispose();

        // ---- Prismatic caret: pale rainbow, soft glow, blinking ---------------
        _caretBrush!.StartPoint = new Vector2(caretCx, caretTop);
        _caretBrush!.EndPoint   = new Vector2(caretCx, caretBottom);

        // Blink envelope (0 hidden … 1 visible). Scales every caret pass below so the whole
        // caret — glow included — fades on and off rather than hard-popping.
        float caretAlpha = BlinkAlpha(_revealClock.Elapsed.TotalSeconds);

        // Glow: a smooth rainbow bloom built from MANY fine, low-opacity halos. A few coarse
        // halos looked blocky and the per-halo gradient clamped into hard colour bands at the bar
        // edges. Fix: span the gradient over the FULL glow extent (so colours blend continuously
        // through the halo instead of clamping) and stack many thin layers whose overlaps sum to a
        // bright core with a soft, banding-free falloff. Opacity also carries the blink factor.
        const int   GlowLayers = 16;
        const float glowMax    = 6f;    // outermost halo expansion (px) — tighter bloom
        _caretBrush.StartPoint = new Vector2(caretCx, caretTop - glowMax);
        _caretBrush.EndPoint   = new Vector2(caretCx, caretBottom + glowMax);
        for (int g = GlowLayers; g >= 1; g--)
        {
            float e = glowMax * (g / (float)GlowLayers);
            _caretBrush.Opacity = 0.11f * caretAlpha;   // low per-layer → overlaps build a smooth bloom
            var glowRect = new D2D.RoundedRectangle(
                new Vortice.RawRectF(caretLeft - e, caretTop - e, caretRight + e, caretBottom + e),
                caretRadius + e, caretRadius + e);
            ctx.FillRoundedRectangle(glowRect, _caretBrush);
        }
        // Restore the gradient span to the bar itself for the crisp, full-saturation rainbow below.
        _caretBrush.StartPoint = new Vector2(caretCx, caretTop);
        _caretBrush.EndPoint   = new Vector2(caretCx, caretBottom);

        // Faint chromatic offset copies (reddish +1px right, bluish -1px left) — a prismatic edge.
        _caretRedBrush!.Opacity  = caretAlpha;
        _caretBlueBrush!.Opacity = caretAlpha;
        var caretRedRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft + 1f, caretTop, caretRight + 1f, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretRedRect, _caretRedBrush!);

        var caretBlueRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft - 1f, caretTop, caretRight - 1f, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretBlueRect, _caretBlueBrush!);

        // Crisp pale-rainbow bar on top.
        _caretBrush.Opacity = caretAlpha;
        var caretRect = new D2D.RoundedRectangle(
            new Vortice.RawRectF(caretLeft, caretTop, caretRight, caretBottom),
            caretRadius, caretRadius);
        ctx.FillRoundedRectangle(caretRect, _caretBrush!);

        // Restore opacities so later consumers (e.g. the settings field caret) are unaffected.
        _caretBrush.Opacity = 1f;
        _caretRedBrush!.Opacity = 1f;
        _caretBlueBrush!.Opacity = 1f;

        // ---- Mic + paperclip: fade out while typing, fade back in when the field is empty ----
        // Ease _iconFade toward 1 (empty) or 0 (has text) using a small time constant so the icons
        // dissolve rather than pop. Frame-rate independent (exp smoothing on the blink clock's dt).
        {
            double nowSec = _revealClock.Elapsed.TotalSeconds;
            float dt = _iconFadeLastSec < 0.0 ? 0f : (float)Math.Clamp(nowSec - _iconFadeLastSec, 0.0, 0.1);
            _iconFadeLastSec = nowSec;
            float target = hasText ? 0f : 1f;
            const float tau = 0.11f; // ~110 ms fade feel
            float k = dt <= 0f ? 1f : 1f - MathF.Exp(-dt / tau);
            _iconFade += (target - _iconFade) * k;
            if (MathF.Abs(target - _iconFade) < 0.004f) _iconFade = target;
        }

        // Geometry is computed regardless; drawing is gated on visibility, the click target on state.
        float micSize     = h * 0.34f;
        float micRightEdge = pillLeft + w - h * 0.42f;   // smaller right margin → icons sit a bit further right
        float micLeft     = micRightEdge - micSize;

        float gearSize = h * GearIconFactor;   // matches the paperclip/chrome-gear format size (tunable)
        float attachGap  = h * 0.10f;           // gap between paperclip/attach and mic (tunable)
        float attachRightEdge = micLeft - attachGap;
        float attachLeft = attachRightEdge - gearSize;
        var attachIconRect = new Vortice.RawRectF(attachLeft, pillTop, attachRightEdge, pillTop + h);

        // The paperclip/attach button is exposed unconditionally — attaching files makes sense
        // whether or not the user has typed text (unlike the old gear which was settings-only).
        _attachRect = attachIconRect;

        if (_iconFade > 0.01f)
        {
            // Apply the fade as brush opacity across both the glyph path (_textGradientBrush /
            // _textBrush) and the geometry fallback (_textGradientBrush / _micGeomBrush).
            float prevGrad = _textGradientBrush?.Opacity ?? 1f;
            float prevText = _textBrush?.Opacity ?? 1f;
            float prevGeom = _micGeomBrush?.Opacity ?? 1f;
            if (_textGradientBrush is not null) _textGradientBrush.Opacity = _iconFade;
            if (_textBrush is not null)         _textBrush.Opacity = _iconFade;
            if (_micGeomBrush is not null)      _micGeomBrush.Opacity = _iconFade;

            // ---- Microphone (right side) ----
            var micRect = new Vortice.RawRectF(micLeft, pillTop, micRightEdge, pillTop + h);
            if (_micFontAvailable)
                ctx.DrawText(MicGlyph, _micFormat!, micRect, _textGradientBrush ?? (D2D.ID2D1Brush)_textBrush!);
            else
                DrawMicGeometry(ctx, micLeft, micRightEdge, pillTop, h, micSize);

            // ---- Paperclip/attach (left of the mic) — Ask-bar attach-files affordance ----
            // Uses PaperclipGlyph (U+E723); the chrome gear (DrawGlassButton) still draws GearGlyph.
            if (_micFontAvailable)
                ctx.DrawText(PaperclipGlyph, _gearFormat!, attachIconRect, _textGradientBrush ?? (D2D.ID2D1Brush)_textBrush!);

            // Restore opacities so later consumers (placeholder gradient, answer text, etc.) are unaffected.
            if (_textGradientBrush is not null) _textGradientBrush.Opacity = prevGrad;
            if (_textBrush is not null)         _textBrush.Opacity = prevText;
            if (_micGeomBrush is not null)      _micGeomBrush.Opacity = prevGeom;
        }
    }

    // ---- Query wrap geometry (shared by Draw, MeasureQueryPillHeight, HitTestQuery) ------
    // The query text band: left inset from the pill's left, and a right inset reserving the
    // mic+gear column. h is the BASE single-line pill height. Centralised so the draw pass, the
    // host's pill-height measurement, and hit-testing never drift apart.
    private static float QueryTextLeftOffset(float h) => h * 0.52f;
    private static float QueryTextRightInset(float h) => h * 0.5f + h * 0.34f;
    private static float QueryWrapWidth(float pillWidth, float h)
        => MathF.Max(1f, pillWidth - QueryTextLeftOffset(h) - QueryTextRightInset(h));

    /// <summary>
    /// Total pill height (target px) needed to show <paramref name="text"/> wrapped at the given
    /// pill width, with the base single-line height as the floor. The host springs the pill toward
    /// this so the bar grows downward as the query wraps onto new lines. Mirrors the top/bottom
    /// padding <see cref="Draw"/> applies, so the grown pill frames the text symmetrically. Returns
    /// the base height before the formats exist (first frame) or for empty text.
    /// </summary>
    public float MeasureQueryPillHeight(string text, int pillWidth, int baseHeight)
    {
        if (!_initialized || _textFormat is null || _dwriteFactory is null) return baseHeight;
        EnsureFormats(baseHeight);
        if (string.IsNullOrEmpty(text)) return baseHeight;
        float h = baseHeight;
        float wrapW = QueryWrapWidth(pillWidth, h);
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(text, _textFormat, wrapW, 100000f);
        float contentH = layout.Metrics.Height;
        float topPad = MathF.Max(0f, (h - _queryLineH) * 0.5f);
        // Cap growth at QueryMaxLines; beyond that the pill stays put and the text scrolls (Draw).
        float maxPillH = h + (QueryMaxLines - 1) * _queryLineH;
        return Math.Clamp(contentH + topPad * 2f, h, maxPillH);
    }

    /// <summary>
    /// Maps the query caret to the index one visual line above/below its current line, holding the
    /// same X where possible (Up/Down arrow navigation across wrapped lines). Returns 0 when moving
    /// up off the first line, the end when moving down off the last. The host feeds the result to
    /// <c>TextInputField.SetCaret</c>.
    /// </summary>
    public int CaretIndexForLineMove(string text, int pillWidth, int baseHeight, int caretIndex, bool down)
    {
        if (!_initialized || _textFormat is null || _dwriteFactory is null || string.IsNullOrEmpty(text))
            return caretIndex;
        float h = baseHeight;
        float wrapW = QueryWrapWidth(pillWidth, h);
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(text, _textFormat, wrapW, 100000f);
        int ci = Math.Clamp(caretIndex, 0, text.Length);
        layout.HitTestTextPosition((uint)ci, false, out float cx, out float cy, out HitTestMetrics m);
        float lineH = m.Height > 0f ? m.Height : _queryLineH;
        float targetY = down ? cy + lineH * 1.5f : cy - lineH * 0.5f;
        if (targetY < 0f) return 0;   // already on the first line → caret to start
        HitTestMetrics hit = layout.HitTestPoint(cx, targetY,
            out SharpGen.Runtime.RawBool isTrailing, out _);
        int idx = (int)hit.TextPosition + (isTrailing ? 1 : 0);
        return Math.Clamp(idx, 0, text.Length);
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
                               float pillLeft, float rowsTop,
                               AnswerSelection? selection = null)
    {
        if (!_initialized || _answerFormat is null || rows.Count == 0)
        {
            // If rows went to zero (new query), reset reveal state so the next answer
            // set animates fresh from the beginning.
            if (rows.Count == 0 && _trackedRowCount > 0)
            {
                _rowRevealTimes.Clear();
                _rowHeightCache.Clear();
                _trackedRowCount = 0;
            }
            return;
        }
        EnsureFormats(pillHeight);

        float h = pillHeight;
        float left  = pillLeft + h * AnswerPadFrac;             // equals the TOP inset (GlassRenderer._rowsTopPx)
        float right = pillLeft + pillWidth - h * AnswerPadFrac; // symmetric right padding
        float lineH = h * 0.26f;                    // single-line row pitch (matches uniform line spacing)
        float baseSize = AnswerBaseSize(h);         // base answer font size (heading sizes scale off it)
        float wrapW = MathF.Max(1f, right - left);  // wrap width for measuring + laying out rows

        // ---- Detect reset (shrink) or growth and update reveal start times ------
        int currentCount = rows.Count;

        if (currentCount < _trackedRowCount)
        {
            // Row count shrank — a new query started. Clear everything so the fresh
            // answer set plays the full reveal animation.
            _rowRevealTimes.Clear();
            _rowHeightCache.Clear();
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
                // Blank row (paragraph break): advance Y by one line without drawing.
                y += lineH;
                continue;
            }

            // Build the fully-styled layout for this row ONCE — block + inline styling applied. The
            // same layout (well, the same BuildRowLayout geometry) drives the measured height, the
            // selection band, and the draw, so they cannot drift. `display` is the inline-stripped
            // text the layout indexes into; `textIndent` is the gutter width the text was shifted by.
            float rowH;
            IDWriteTextLayout layout;
            string display;
            float textIndent;
            using (layout = BuildRowLayout(row, wrapW, baseSize, lineH, out display, out textIndent))
            {
                rowH = layout.Metrics.Height;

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

                float textX = left + textIndent;   // text origin (past the gutter / quote bar)

                // --- Selection highlight band behind this row (if the selection spans it) ---
                // Indices are into `display` (the inline-stripped string); the selection chars from
                // the view model are likewise display-space, so they map directly.
                if (selection is { } selRaw)
                {
                    AnswerSelection sel = selRaw.Normalized();
                    if (i >= sel.StartRow && i <= sel.EndRow)
                    {
                        int selA = (i == sel.StartRow) ? sel.StartChar : 0;
                        int selB = (i == sel.EndRow) ? sel.EndChar : display.Length;
                        DrawAnswerSelectionBandLayout(ctx, layout, display, textX, y, selA, selB);
                    }
                }

                // Y offset: SpringEvaluator.Value(RevealRiseFrom=16, 0, elapsed, RevealDuration=0.55s, Spring).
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
                bool settled = elapsed >= RevealDuration && opacity >= 1f;

                D2D.ID2D1SolidColorBrush brush =
                    row.IsError    ? _errorBrush!
                    : row.IsCitation ? _citationBrush!
                    : _answerBrush!;

                float drawY = y + offsetY;   // apply the spring rise/rebound offset

                // --- Block decorations (gutter marker / code panel / quote bar) ---
                // Drawn with the SAME reveal opacity as the text so they fade in together. The code
                // panel sits behind the text; the bullet/number/quote bar sit in the gutter to the
                // left. Decorations follow the spring Y offset so they rise with the row.
                DrawBlockDecoration(ctx, row, left, right, textIndent, drawY, rowH, lineH, opacity);

                if (settled)
                {
                    // Settled row: zero offset, full opacity — draw the styled layout directly.
                    ctx.DrawTextLayout(new Vector2(textX, y), layout, brush, D2D.DrawTextOptions.None);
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

                        // --- Blur approximation (cheap, allocation-free) ---
                        // During the first BlurFraction of the reveal, draw two ghost passes at
                        // ±BlurOffsetPx Y offset with BlurAlphaScale of the current opacity to
                        // approximate the blur→sharp transition. The ghost strength fades to zero
                        // at BlurFraction of the animation so fully-risen rows are crisp.
                        float blurProgress = elapsed / (RevealDuration * BlurFraction); // 0→1 over blur window
                        if (BlurAlphaScale > 0f && blurProgress < 1f)
                        {
                            float ghostAlpha = prevOpacity * opacity * BlurAlphaScale * (1f - blurProgress);
                            float savedOp = brush.Opacity;
                            try
                            {
                                brush.Opacity = ghostAlpha;
                                // Ghost above (leads the motion) and below (trails) the rising text.
                                ctx.DrawTextLayout(new Vector2(textX, drawY - BlurOffsetPx), layout, brush, D2D.DrawTextOptions.None);
                                ctx.DrawTextLayout(new Vector2(textX, drawY + BlurOffsetPx), layout, brush, D2D.DrawTextOptions.None);
                            }
                            finally
                            {
                                brush.Opacity = savedOp;
                            }
                        }

                        // Draw the primary styled text at the animated Y position + reveal opacity.
                        ctx.DrawTextLayout(new Vector2(textX, drawY), layout, brush, D2D.DrawTextOptions.None);
                    }
                    finally
                    {
                        // Always restore the brush opacity so subsequent draw passes are unaffected.
                        brush.Opacity = prevOpacity;
                    }
                }
            }

            y += rowH;
        }
    }

    /// <summary>
    /// Draws the gutter / background decoration for a markdown block, at the given reveal
    /// <paramref name="opacity"/> so it fades in with the row's text:
    /// <list type="bullet">
    ///   <item><see cref="MarkdownBlock.CodeBlock"/> — a subtle rounded translucent panel spanning the
    ///         full answer width behind the (already mono) text.</item>
    ///   <item><see cref="MarkdownBlock.Bullet"/> — a "•" glyph centred in the left gutter.</item>
    ///   <item><see cref="MarkdownBlock.Ordered"/> — "{n}." in the left gutter.</item>
    ///   <item><see cref="MarkdownBlock.Quote"/> — a thin vertical accent bar in the left gutter.</item>
    /// </list>
    /// <paramref name="textIndent"/> is the gutter width (text starts at left+textIndent);
    /// <paramref name="top"/> is the row's (spring-offset) top, <paramref name="rowH"/> its wrapped height.
    /// </summary>
    private void DrawBlockDecoration(D2D.ID2D1DeviceContext ctx, RenderRow row,
                                     float left, float right, float textIndent,
                                     float top, float rowH, float baseLineH, float opacity)
    {
        switch (row.Block)
        {
            case MarkdownBlock.CodeBlock:
            {
                if (_codeBlockBgBrush is null) break;
                // Inset the panel a hair from the row top/bottom so consecutive code lines read as a
                // continuous block without hard seams. Full answer width.
                float pad = baseLineH * 0.06f;
                float prev = _codeBlockBgBrush.Opacity;
                _codeBlockBgBrush.Opacity = prev * opacity;
                float radius = baseLineH * 0.18f;
                var panel = new D2D.RoundedRectangle(
                    new Vortice.RawRectF(left, top + pad, right, top + rowH - pad), radius, radius);
                ctx.FillRoundedRectangle(panel, _codeBlockBgBrush);
                _codeBlockBgBrush.Opacity = prev;
                break;
            }
            case MarkdownBlock.Quote:
            {
                if (_quoteBarBrush is null) break;
                float prev = _quoteBarBrush.Opacity;
                _quoteBarBrush.Opacity = prev * opacity;
                float barW = MathF.Max(2f, baseLineH * 0.12f);
                float barX = left + textIndent * 0.30f;   // sits in the gutter, left of the text
                float barPad = baseLineH * 0.12f;
                var bar = new D2D.RoundedRectangle(
                    new Vortice.RawRectF(barX, top + barPad, barX + barW, top + rowH - barPad),
                    barW * 0.5f, barW * 0.5f);
                ctx.FillRoundedRectangle(bar, _quoteBarBrush);
                _quoteBarBrush.Opacity = prev;
                break;
            }
            case MarkdownBlock.Bullet:
            case MarkdownBlock.Ordered:
            {
                if (_answerBrush is null || _answerFormat is null || _dwriteFactory is null) break;
                string marker = row.Block == MarkdownBlock.Ordered
                    ? row.OrderedNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + "."
                    : "•";
                // Marker sits in the gutter [left, left+textIndent), baseline-aligned with the first
                // line of the text by reusing the base answer format (which carries the row pitch).
                float prev = _answerBrush.Opacity;
                _answerBrush.Opacity = prev * opacity;
                // Right-align the marker within the gutter with a small gap before the text.
                float gutterRight = left + textIndent - baseLineH * 0.25f;
                float gutterLeft  = left;
                using (IDWriteTextLayout mk = _dwriteFactory.CreateTextLayout(
                           marker, _answerFormat, MathF.Max(1f, gutterRight - gutterLeft), baseLineH))
                {
                    mk.TextAlignment = TextAlignment.Trailing;   // hug the text's left edge
                    ctx.DrawTextLayout(new Vector2(gutterLeft, top), mk, _answerBrush, D2D.DrawTextOptions.None);
                }
                _answerBrush.Opacity = prev;
                break;
            }
        }
    }

    // ---- Markdown block geometry (shared by measure, draw, hit-test, selection) ----------------
    // These constants tune the styled-answer rendering. All scale off the base answer font size or
    // pill height so they track the rest of the overlay. The single source of truth for "how big is
    // a heading" / "how far is the text indented" — measure and draw MUST read them through the same
    // helpers or the card-grow height and the drawn text drift apart.

    // Heading font-size multipliers relative to the base answer size (§ task: H1 1.5, H2 1.3, H3 1.15).
    private const float Head1Scale = 1.50f; // tunable
    private const float Head2Scale = 1.30f; // tunable
    private const float Head3Scale = 1.15f; // tunable

    /// <summary>Base answer font size (px) for a given pill height — the size <see cref="_answerFormat"/>
    /// is built at. Centralised so the per-range heading sizes scale off the exact same number.</summary>
    private static float AnswerBaseSize(float h) => h * 0.20f;   // mirrors EnsureFormats' answerSize

    /// <summary>Single-line row pitch (px) — the uniform line spacing baked into <see cref="_answerFormat"/>.</summary>
    private static float AnswerLineH(float h) => h * 0.26f;      // mirrors EnsureFormats' answerLineH

    /// <summary>The whole-line font size for a block: headings scale up, everything else uses the base.</summary>
    private static float BlockFontSize(MarkdownBlock block, float baseSize) => block switch
    {
        MarkdownBlock.Heading1 => baseSize * Head1Scale,
        MarkdownBlock.Heading2 => baseSize * Head2Scale,
        MarkdownBlock.Heading3 => baseSize * Head3Scale,
        _ => baseSize,
    };

    /// <summary>The line pitch a block uses. Headings scale their pitch with their font so the larger
    /// glyphs are not clipped by the format's uniform spacing; all other blocks keep the base pitch so
    /// they preserve the existing vertical rhythm.</summary>
    private static float BlockLineH(MarkdownBlock block, float baseLineH) => block switch
    {
        MarkdownBlock.Heading1 => baseLineH * Head1Scale,
        MarkdownBlock.Heading2 => baseLineH * Head2Scale,
        MarkdownBlock.Heading3 => baseLineH * Head3Scale,
        _ => baseLineH,
    };

    /// <summary>Left text indent (px) a block applies to its TEXT relative to the row's left edge. The
    /// bullet/number is drawn in the gutter to the left of this; quotes indent for the accent bar.
    /// Driven off the base line height so it tracks the type size.</summary>
    private static float BlockTextIndent(MarkdownBlock block, float baseLineH) => block switch
    {
        MarkdownBlock.Bullet or MarkdownBlock.Ordered => baseLineH * 1.2f, // gutter for the marker (tunable)
        MarkdownBlock.Quote => baseLineH * 0.7f,                            // gap past the accent bar (tunable)
        _ => 0f,
    };

    /// <summary>
    /// Builds the fully-styled DirectWrite layout for one answer row — the SINGLE place block + inline
    /// styling is applied, so measure / draw / hit-test / selection all share identical geometry.
    /// Returns the laid-out <paramref name="layout"/> (caller disposes), the <paramref name="display"/>
    /// string the layout was built on (inline markers stripped; == row.Text for code blocks), and the
    /// <paramref name="textIndent"/> the text was shifted by (the gutter width). Inline parsing is
    /// skipped for <see cref="MarkdownBlock.CodeBlock"/> rows (rendered verbatim, monospace).
    /// </summary>
    private IDWriteTextLayout BuildRowLayout(RenderRow row, float wrapW, float baseSize, float baseLineH,
                                             out string display, out float textIndent)
    {
        MarkdownBlock block = row.Block;
        textIndent = BlockTextIndent(block, baseLineH);
        float layoutW = MathF.Max(1f, wrapW - textIndent);

        // Error/citation rows and code blocks are rendered verbatim (no inline markdown). Code blocks
        // additionally force the mono family + keep block styling; the others fall through to plain.
        bool parseInline = !row.IsError && !row.IsCitation && block != MarkdownBlock.CodeBlock;
        display = parseInline ? MarkdownParser.StripInline(row.Text) : (row.Text ?? string.Empty);

        IDWriteTextLayout layout = _dwriteFactory!.CreateTextLayout(
            display, _answerFormat!, layoutW, 100000f);

        uint len = (uint)display.Length;
        var fullRange = new Vortice.DirectWrite.TextRange(0, len);

        // ---- Block-level styling over the whole line ----
        if (block is MarkdownBlock.Heading1 or MarkdownBlock.Heading2 or MarkdownBlock.Heading3)
        {
            float size = BlockFontSize(block, baseSize);
            float lineH = BlockLineH(block, baseLineH);
            layout.SetFontSize(size, fullRange);
            // Heavier weight for headings (H1 Bold, H2/H3 SemiBold for a gentler step-down).
            layout.SetFontWeight(
                block == MarkdownBlock.Heading1 ? Vortice.DirectWrite.FontWeight.Bold
                                                : Vortice.DirectWrite.FontWeight.SemiBold,
                fullRange);
            // Override the format's uniform pitch so the larger glyphs are not clipped; baseline at
            // ~80% of the line box matches the format's own ratio.
            layout.SetLineSpacing(LineSpacingMethod.Uniform, lineH, lineH * 0.8f);
        }
        else if (block == MarkdownBlock.CodeBlock)
        {
            // Whole line monospace; no inline parsing (display == row.Text verbatim).
            if (len > 0) layout.SetFontFamilyName(MonoFontFamily, fullRange);
        }

        // ---- Inline span styling (skipped for verbatim rows) ----
        if (parseInline && len > 0)
        {
            foreach (InlineSpan span in MarkdownParser.ParseInline(row.Text ?? string.Empty))
            {
                if (span.Style == InlineStyle.None || span.Length <= 0) continue;
                // Clamp defensively to the display length (spans tile [0,len) but guard anyway).
                int start = Math.Clamp(span.Start, 0, display.Length);
                int slen  = Math.Clamp(span.Length, 0, display.Length - start);
                if (slen <= 0) continue;
                var range = new Vortice.DirectWrite.TextRange((uint)start, (uint)slen);

                if ((span.Style & InlineStyle.Bold) != 0)
                    layout.SetFontWeight(Vortice.DirectWrite.FontWeight.Bold, range);
                if ((span.Style & InlineStyle.Italic) != 0)
                    layout.SetFontStyle(Vortice.DirectWrite.FontStyle.Italic, range);
                if ((span.Style & InlineStyle.Code) != 0)
                    layout.SetFontFamilyName(MonoFontFamily, range);
                if ((span.Style & InlineStyle.Link) != 0)
                    layout.SetUnderline(true, range);
            }
        }

        return layout;
    }

    /// <summary>
    /// Measures the wrapped height (target px) of one answer row, applying its block styling (heading
    /// size, gutter indent) so the card-grow height matches exactly what <see cref="DrawAnswerRows"/>
    /// draws. Results are cached on "block|intWrapWidth|text" (block-aware, since the same text at a
    /// different block kind has a different height).
    /// </summary>
    private float MeasureRowHeight(RenderRow row, float wrapW, float baseSize, float baseLineH)
    {
        string text = row.Text ?? string.Empty;
        if (_dwriteFactory is null || _answerFormat is null || text.Length == 0) return 0f;

        string key = (int)row.Block + "|" + ((int)wrapW) + "|" + text;
        if (_rowHeightCache.TryGetValue(key, out float cached)) return cached;

        using IDWriteTextLayout layout = BuildRowLayout(row, wrapW, baseSize, baseLineH, out _, out _);
        float measured = layout.Metrics.Height;

        // Defensive bound: the streaming last row produces a fresh key per frame, so cap growth.
        if (_rowHeightCache.Count > 512) _rowHeightCache.Clear();
        _rowHeightCache[key] = measured;
        return measured;
    }

    /// <summary>
    /// Total height (target px) the wrapped answer rows occupy. The host uses this to grow the
    /// answer card to fit its content. Mirrors the per-row advance in <see cref="DrawAnswerRows"/>:
    /// blank rows advance one line; text rows advance their measured (block-styled) wrapped height.
    /// Independent of the pill's left edge (the wrap width is pillWidth − h·AnswerPadFrac·2).
    /// </summary>
    public float MeasureAnswerContentHeight(IReadOnlyList<RenderRow> rows, int pillWidth, int pillHeight)
    {
        if (!_initialized || _answerFormat is null || rows.Count == 0) return 0f;
        float h = pillHeight;
        float wrapW = MathF.Max(1f, pillWidth - h * AnswerPadFrac * 2f);  // == right − left in DrawAnswerRows
        float baseSize = AnswerBaseSize(h);
        float lineH = AnswerLineH(h);
        float total = 0f;
        for (int i = 0; i < rows.Count; i++)
        {
            RenderRow row = rows[i];
            string text = row.Text ?? string.Empty;
            total += text.Length == 0 ? lineH : MeasureRowHeight(row, wrapW, baseSize, lineH);
        }
        return total;
    }

    /// <summary>
    /// Draws the selection highlight behind an answer row, one rounded rect per VISUAL line of the
    /// selected character range — so the band follows wrapped lines correctly. Operates on the row's
    /// ALREADY-STYLED <paramref name="layout"/> (built by <see cref="BuildRowLayout"/>) so the band
    /// tracks heading sizes and inline-styled glyph widths exactly. <paramref name="textLeft"/> is the
    /// text origin (left + gutter indent); <paramref name="top"/> the row's top in target px.
    /// Selection indices are into <paramref name="display"/> (the inline-stripped string).
    /// </summary>
    private void DrawAnswerSelectionBandLayout(D2D.ID2D1DeviceContext ctx, IDWriteTextLayout layout,
                                               string display, float textLeft, float top,
                                               int selStart, int selEnd)
    {
        if (_selectionBrush is null || display.Length == 0) return;
        if (selStart < 0 || selEnd < 0) return;
        int a = Math.Clamp(Math.Min(selStart, selEnd), 0, display.Length);
        int b = Math.Clamp(Math.Max(selStart, selEnd), 0, display.Length);
        if (a == b) return;

        HitTestMetrics[] runs = layout.HitTestTextRange((uint)a, (uint)(b - a), textLeft, top);
        foreach (HitTestMetrics m in runs)
        {
            if (m.Width <= 0f) continue;
            var rect = new D2D.RoundedRectangle(
                new Vortice.RawRectF(m.Left, m.Top, m.Left + m.Width, m.Top + m.Height), 3f, 3f);
            ctx.FillRoundedRectangle(rect, _selectionBrush);
        }
    }

    /// <summary>
    /// Measures the width (target px) of the looking-pill content group: orb cluster diameter +
    /// gap + measured label width + 2 * <paramref name="padX"/> symmetric horizontal padding.
    /// Use this to set the looking-pill glass half-width so the pill hugs its content and re-fits
    /// when the label changes (Looking into it -> Working). Mirrors the metrics
    /// <see cref="DrawLookingContent"/> uses so draw and measure always agree.
    /// </summary>
    /// <param name="pillHeight">Pill height in physical px (same as DrawLookingContent).</param>
    /// <param name="label">Current label text (e.g. "Looking into it" or "Working").</param>
    /// <param name="padX">Symmetric horizontal padding to add on each side of the content group.</param>
    public float MeasureLookingContentWidth(int pillHeight, string label, float padX)
    {
        if (!_initialized || _dwriteFactory is null) return 0f;
        EnsureFormats(pillHeight);
        if (_lookingFormat is null) return 0f;

        // Mirror DrawLookingContent constants exactly so draw and measure agree.
        float clusterRadius = pillHeight * 0.16f;   // orbit radius (tunable; mirrors DrawLookingContent)
        float orbBaseRadius = pillHeight * 0.05f;   // resting orb radius (tunable)
        float stageR = clusterRadius + orbBaseRadius * OrbLoader.ActiveScale; // half-extent incl. grown orb
        float gap    = 9f;                          // cluster-to-label gap px (mirrors DrawLookingContent)

        string labelText = string.IsNullOrEmpty(label) ? "Looking into it" : label;
        float maxLabelW = 400f;
        float labelH    = pillHeight * 0.38f;
        float labelW;
        using (var layout = _dwriteFactory.CreateTextLayout(labelText, _lookingFormat, maxLabelW, labelH))
            labelW = layout.Metrics.WidthIncludingTrailingWhitespace;

        float stageDiam = stageR * 2f;
        return stageDiam + gap + labelW + padX * 2f;
    }

    /// <summary>
    /// Draws the loading content (a 6-orb "opposite-pair swap" cluster + label) centered over the
    /// looking pill, fading out as <paramref name="lookAlpha"/> falls toward zero.
    ///
    /// <para>Coordinate basis: all parameters are TARGET px (top-left origin). The orb geometry is
    /// computed by <see cref="Spotlight.Core.Animation.OrbLoader"/> as a pure function of
    /// <paramref name="elapsedSeconds"/>, so motion is deterministic and resumable.</para>
    /// </summary>
    /// <param name="ctx">Active D2D device context (inside BeginDraw).</param>
    /// <param name="cardCenterXpx">Horizontal center of the card/pill in target px.</param>
    /// <param name="cardCenterYpx">Vertical center of the card/pill in target px.</param>
    /// <param name="lookAlpha">Crossfade alpha: 1 = fully visible, 0 = fully gone. Skip if ≤ 0.</param>
    /// <param name="elapsedSeconds">Seconds since the spinner clock started (drives the orb motion).</param>
    /// <param name="pillHeight">Pill height in physical px — used to size the cluster and label.</param>
    /// <param name="label">The label text to draw (e.g. "Looking into it" or "Working").</param>
    public void DrawLookingContent(
        D2D.ID2D1DeviceContext ctx,
        float cardCenterXpx, float cardCenterYpx,
        float lookAlpha, double elapsedSeconds,
        int pillHeight, string label)
    {
        if (!_initialized) return;
        if (lookAlpha <= 0f) return;
        EnsureFormats(pillHeight);
        if (_lookingFormat is null) return;

        // ---- Orb cluster sizing (scales off pill height so it tracks the pill) ----
        float clusterRadius = pillHeight * 0.16f;   // orbit radius of the cluster (tunable)
        float orbBaseRadius = pillHeight * 0.05f;   // resting orb radius (tunable)
        float stageR = clusterRadius + orbBaseRadius * OrbLoader.ActiveScale; // half-extent incl. a fully-grown orb
        float gap    = 9f;                          // gap between cluster right-edge and label (px)

        // ---- Measure label so we can center the {cluster + gap + label} group ----
        string labelText = string.IsNullOrEmpty(label) ? "Looking into it" : label;
        float maxLabelW = 400f;
        float labelH    = pillHeight * 0.38f;
        float labelW;
        using (var layout = _dwriteFactory!.CreateTextLayout(labelText, _lookingFormat, maxLabelW, labelH))
            labelW = layout.Metrics.WidthIncludingTrailingWhitespace;

        float stageDiam = stageR * 2f;
        float groupW    = stageDiam + gap + labelW;
        float groupLeft = cardCenterXpx - groupW * 0.5f;
        float stageCx   = groupLeft + stageR;
        float stageCy   = cardCenterYpx;
        float labelLeft = groupLeft + stageDiam + gap;
        float labelTop  = cardCenterYpx - labelH * 0.5f;

        // ---- Compute orb states (pure, deterministic in elapsed seconds) ----
        Span<OrbState> orbs = stackalloc OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(elapsedSeconds, clusterRadius, orbs);

        float prevCoreOp  = _orbCoreBrush!.Opacity;
        float prevGlowOp  = _orbGlowBrush!.Opacity;
        float prevLabelOp = _lookingLabelBrush!.Opacity;
        try
        {
            // Each orb: a faint wide glow under a bright core. Opacity tracks brightness * lookAlpha.
            foreach (var s in orbs)
            {
                float cx = stageCx + s.X;
                float cy = stageCy + s.Y;
                float r  = orbBaseRadius * s.Scale;

                _orbGlowBrush.Opacity = 0.35f * s.Brightness * lookAlpha; // tunable
                ctx.FillEllipse(new D2D.Ellipse(new System.Numerics.Vector2(cx, cy), r * 2.4f, r * 2.4f), _orbGlowBrush); // tunable

                _orbCoreBrush.Opacity = s.Brightness * lookAlpha;
                ctx.FillEllipse(new D2D.Ellipse(new System.Numerics.Vector2(cx, cy), r, r), _orbCoreBrush);
            }

            _lookingLabelBrush.Opacity = 0.86f * lookAlpha;
            var labelRect = new Vortice.RawRectF(labelLeft, labelTop, labelLeft + labelW + 2f, labelTop + labelH);
            ctx.DrawText(labelText, _lookingFormat, labelRect, _lookingLabelBrush);
        }
        finally
        {
            _orbCoreBrush.Opacity   = prevCoreOp;
            _orbGlowBrush.Opacity   = prevGlowOp;
            _lookingLabelBrush.Opacity = prevLabelOp;
        }
    }

    // ---- Question chat bubble (right-aligned user bubble at the card top) ------
    // The chrome row (close/settings) occupies inset + 2·r ≈ pillHeight·0.72 from the card top
    // (see DrawCardChrome: inset=0.20·h, r=0.26·h). The bubble begins just below it; the answer
    // rows begin below the bubble. These fractions keep bubble / rows / Ask-bar geometry in sync
    // across DrawQuestionBubble, MeasureQuestionBubbleHeight, and the renderer's rows-top + hit-tests.
    /// <summary>Fraction of the base pill height from the card top to the question bubble top (below the
    /// chrome row). The renderer reads this to place the answer rows below the bubble.</summary>
    public const float QuestionBubbleTopFrac = 0.78f;   // bubble top = cardTop + pillHeight·QuestionBubbleTopFrac
    /// <summary>Gap between the bubble bottom and the first answer row, as a fraction of the base
    /// pill height. Referenced by both <see cref="GlassRenderer"/> (draw) and
    /// <see cref="CompositorHost"/> (card-height reservation) so tuning it once keeps both in sync.</summary>
    public const float QuestionBubbleGapFrac = 0.10f;   // tunable

    /// <summary>Left/right inset of the card body the bubble lives in (matches the answer rows'
    /// <see cref="AnswerPadFrac"/>). The bubble's right edge sits at this inset; its left edge floats.</summary>
    private static float BubbleInset(float h) => h * AnswerPadFrac;

    // Bubble internal padding + shape (tunable; scale off the base pill height so they track type size).
    // At h≈150 these give ≈13px horizontal / ≈9px vertical padding and an ≈17px corner radius.
    private static float BubblePadX(float h)  => h * 0.087f; // horizontal text inset inside the bubble (tunable)
    private static float BubblePadY(float h)  => h * 0.060f; // vertical text inset inside the bubble   (tunable)
    private static float BubbleRadius(float h) => h * 0.113f; // corner radius                            (tunable)

    /// <summary>Fraction of the card body width the bubble may grow to before the question wraps to
    /// more lines (an iMessage-style "hug the text, cap the width" bubble).</summary>
    private const float BubbleMaxWidthFrac = 0.78f; // tunable. Coincidentally equal to QuestionBubbleTopFrac
                                                     // but semantically independent (width cap vs. vertical
                                                     // placement) — tune separately.

    /// <summary>Width (px) of the card body the bubble is laid out within (card width minus the two
    /// insets). Shared by draw and measure so they agree on the wrap/cap geometry.</summary>
    private static float BubbleBodyWidth(float cardWidth, float h)
        => MathF.Max(1f, cardWidth - BubbleInset(h) * 2f);

    /// <summary>
    /// Populates <see cref="_bubbleCache"/>.W / .H via a single-entry cache keyed on
    /// (pillHeight, cardWidth, question). A cache hit is free and allocates nothing;
    /// a miss calls <see cref="MeasureQuestionText"/> (one <c>IDWriteTextLayout</c>) and stores
    /// both dimensions so the measure layout is not re-allocated each frame.
    /// </summary>
    private void EnsureBubbleMeasure(string question, float cardWidth, int pillHeight)
    {
        // ReferenceEquals is sufficient for the question: the same string object is passed every
        // frame until the next Submit. cardWidth uses whole-pixel coarsening (1px tolerance) because
        // the Spring animation advances _bCard.X by sub-pixel increments each frame, producing
        // distinct float bit-patterns that would miss an exact == check on every frame of the card
        // open/close animation. Sub-pixel cardWidth differences do not shift the text layout.
        if (pillHeight == _bubbleCache.PillH
            && MathF.Abs(cardWidth - _bubbleCache.CardW) < 1f
            && ReferenceEquals(question, _bubbleCache.Question)) return;
        var (w, h) = MeasureQuestionText(question, cardWidth, pillHeight);
        _bubbleCache = (question, pillHeight, cardWidth, w, h);
    }

    /// <summary>
    /// Measures the question bubble's wrapped TEXT layout for <paramref name="question"/> in a card of
    /// the given width at base pill height <paramref name="pillHeight"/>, returning the laid-out text
    /// width and height (NOT including the bubble padding). The wrap width is capped so the bubble can
    /// grow no wider than <see cref="BubbleMaxWidthFrac"/> of the card body; longer questions wrap and
    /// grow taller. Returns (0,0) for an empty question. Shared by draw + height-measure so the bubble
    /// hugs the text identically in both.
    /// </summary>
    private (float w, float h) MeasureQuestionText(string question, float cardWidth, int pillHeight)
    {
        if (!_initialized || string.IsNullOrEmpty(question) || _dwriteFactory is null || _questionFormat is null)
            return (0f, 0f);
        float h = pillHeight;
        float maxBubbleW = BubbleBodyWidth(cardWidth, h) * BubbleMaxWidthFrac;
        float maxTextW   = MathF.Max(1f, maxBubbleW - BubblePadX(h) * 2f); // wrap width for the text
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(question, _questionFormat, maxTextW, 100000f);
        // WidthIncludingTrailingWhitespace so the bubble hugs the true line width; height already
        // reflects all wrapped lines. The text width never exceeds maxTextW (the layout wrap cap).
        float tw = MathF.Min(maxTextW, layout.Metrics.WidthIncludingTrailingWhitespace);
        return (tw, layout.Metrics.Height);
    }

    /// <summary>
    /// Measures the question bubble's full wrapped height (px) — text height plus the bubble's vertical
    /// padding — for <paramref name="question"/> in a card of the given width at base pill height
    /// <paramref name="pillHeight"/>. Returns 0 for an empty question. The renderer adds this to the
    /// bubble top to find where the answer rows begin. Memoised via a single-entry tuple cache keyed
    /// on (pillHeight, cardWidth, question) with identity comparison on the question string.
    /// </summary>
    public float MeasureQuestionBubbleHeight(string question, float cardWidth, int pillHeight)
    {
        if (!_initialized || string.IsNullOrEmpty(question)) return 0f;
        EnsureFormats(pillHeight);
        if (_questionFormat is null || _dwriteFactory is null) return 0f;
        EnsureBubbleMeasure(question, cardWidth, pillHeight);
        return _bubbleCache.H <= 0f ? 0f : _bubbleCache.H + BubblePadY(pillHeight) * 2f;
    }

    /// <summary>
    /// Draws the submitted question as a right-aligned rounded glass "chat bubble" (iMessage / Apple-
    /// Intelligence user-message style) at the top of the answer card, just below the chrome row. The
    /// bubble hugs the question text (width = text + horizontal padding, capped at
    /// <see cref="BubbleMaxWidthFrac"/> of the card body so a long question wraps and grows taller) and
    /// its right edge sits at the card body's right inset while its left edge floats. Mirrors
    /// <see cref="MeasureQuestionBubbleHeight"/> geometry so the rows that follow line up. The bubble is
    /// drawn immediately (it is NOT part of the answer-row reveal animation). No-op for an empty question.
    /// </summary>
    /// <param name="ctx">Active D2D device context (inside BeginDraw).</param>
    /// <param name="cardLeft">Card left edge in target px.</param>
    /// <param name="cardTop">Card top edge in target px.</param>
    /// <param name="cardWidth">Card width in target px.</param>
    /// <param name="pillHeight">Base pill height in target px — sizes the bubble font/padding/insets.</param>
    /// <param name="question">The submitted question.</param>
    public void DrawQuestionBubble(D2D.ID2D1DeviceContext ctx, float cardLeft, float cardTop,
                                   float cardWidth, int pillHeight, string question)
    {
        if (!_initialized || string.IsNullOrEmpty(question)) return;
        EnsureFormats(pillHeight);
        if (_questionFormat is null || _bubbleFillBrush is null || _bubbleRimBrush is null
            || _bubbleTextBrush is null || _dwriteFactory is null) return;

        float h = pillHeight;
        float padX = BubblePadX(h), padY = BubblePadY(h);

        EnsureBubbleMeasure(question, cardWidth, pillHeight);
        float textW = _bubbleCache.W, textH = _bubbleCache.H;
        if (textH <= 0f) return;

        // Bubble box hugs the text + padding; right edge pinned to the body's right inset, left floats.
        float bubbleW   = textW + padX * 2f;
        float bubbleH   = textH + padY * 2f;
        float bubbleRight = cardLeft + cardWidth - BubbleInset(h);
        float bubbleLeft  = bubbleRight - bubbleW;
        float bubbleTop   = cardTop + h * QuestionBubbleTopFrac;
        float radius = BubbleRadius(h);

        var box = new D2D.RoundedRectangle(
            new Vortice.RawRectF(bubbleLeft, bubbleTop, bubbleRight, bubbleTop + bubbleH), radius, radius);
        ctx.FillRoundedRectangle(box, _bubbleFillBrush);   // subtle white-tint glass fill
        ctx.DrawRoundedRectangle(box, _bubbleRimBrush, 1f); // slightly brighter 1px rim

        // Text inset by the bubble padding; wrapped at the SAME cap the measure used (maxTextW =
        // min(text, 0.78·body − 2·padX)) so draw and measure break lines identically. Wrapping at the
        // cached ink width textW instead could break a line differently at fractional-DPI boundaries and
        // overflow the box (which was sized from the measure). Each wrapped line's width is still ≤ textW,
        // so the text stays inside the rounded rect (box content width = bubbleW − 2·padX = textW).
        float maxTextW = MathF.Max(1f, BubbleBodyWidth(cardWidth, h) * BubbleMaxWidthFrac - padX * 2f);
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
            question, _questionFormat, maxTextW, 100000f);
        ctx.DrawTextLayout(new Vector2(bubbleLeft + padX, bubbleTop + padY), layout,
            (D2D.ID2D1Brush)_bubbleTextBrush, D2D.DrawTextOptions.None);
    }

    // ---- Task 5: attachment chips (a row of filename chips above the Ask bar) --
    // Each chip is a small rounded glass rect (subtle white-tint fill + 1px rim, matching the
    // question bubble / Ask-bar styling) holding a tiny kind indicator, the (truncated) filename,
    // and a small ✕ remove target at its right. The row sits directly above the bottom Ask bar; the
    // renderer reserves space for it so the answer rows never overlap it. All sizes scale off the
    // base pill height so chips track the rest of the overlay.
    private static float ChipRowHeight(float h) => h * 0.42f;      // chip band height (px)   (tunable)
    private static float ChipRowGap(float h)    => h * 0.10f;      // gap below the row → Ask bar (tunable)
    private static float ChipHeight(float h)    => h * 0.34f;      // single chip height       (tunable)
    private static float ChipPadX(float h)      => h * 0.10f;      // chip inner horizontal padding (tunable)
    private static float ChipGap(float h)       => h * 0.08f;      // gap between chips        (tunable)
    private static float ChipMaxWidth(float h)  => h * 2.6f;       // chip width cap (truncate the name) (tunable)

    /// <summary>
    /// Total height (target px) the attachment chip row + its gap below occupies, when there is at
    /// least one attachment. The renderer adds this to the bottom reservation (above the Ask bar) so
    /// the answer rows clear the chips. Returns 0 when there are no attachments.
    /// </summary>
    public static float AttachChipRowReserveHeight(int attachmentCount, int pillHeight)
        => attachmentCount <= 0 ? 0f : ChipRowHeight(pillHeight) + ChipRowGap(pillHeight);

    /// <summary>
    /// Draws the attachment chip row inside [<paramref name="left"/>, <paramref name="right"/>] with
    /// its BOTTOM at <paramref name="rowBottom"/> (the chips sit just above the Ask bar). Each chip
    /// shows a tiny kind indicator, the filename (truncated with … to <see cref="ChipMaxWidth"/>),
    /// and a ✕ remove target whose TARGET-px rect is recorded in <see cref="AttachChipRemoveRects"/>
    /// at the matching index. Chips that would overflow <paramref name="right"/> are dropped (their
    /// remove rect is recorded as default so the index space still lines up). The rects are cleared
    /// first, so a no-attachment frame leaves them empty (the caller may also call
    /// <see cref="ClearAttachChipRects"/>). No-op (rects cleared) when the list is empty.
    /// </summary>
    /// <param name="ctx">Active D2D device context (inside BeginDraw).</param>
    /// <param name="attachments">(filename, isImage) per pending attachment, in index order.</param>
    /// <param name="left">Chip-row left edge (target px) — matches the Ask-bar left inset.</param>
    /// <param name="right">Chip-row right edge (target px).</param>
    /// <param name="rowBottom">Bottom of the chip row (target px); chips are top-aligned within it.</param>
    /// <param name="pillHeight">Base pill height (target px) — sizes the chip font/padding/shape.</param>
    public void DrawAttachmentChips(D2D.ID2D1DeviceContext ctx,
                                    IReadOnlyList<(string name, bool isImage)> attachments,
                                    float left, float right, float rowBottom, int pillHeight)
    {
        _attachChipRemoveRects.Clear();
        if (!_initialized || attachments.Count == 0) return;
        EnsureFormats(pillHeight);
        if (_settingsHintFormat is null || _dwriteFactory is null
            || _bubbleFillBrush is null || _bubbleRimBrush is null
            || _bubbleTextBrush is null || _chromeBrush is null) return;

        float h = pillHeight;
        float chipH   = ChipHeight(h);
        float padX    = ChipPadX(h);
        float gap     = ChipGap(h);
        float rowH    = ChipRowHeight(h);
        float maxChipW = ChipMaxWidth(h);
        float radius  = chipH * 0.32f;            // chip corner radius (tunable)
        float chipTop = rowBottom - rowH + (rowH - chipH) * 0.5f; // vertically centre the chip in the row band

        // ✕ remove target: a small square at the chip's right, sized off the chip height.
        float xBox = chipH * 0.62f;
        float kindW = chipH * 0.46f;              // width reserved for the kind indicator at the chip left

        float x = left;
        for (int i = 0; i < attachments.Count; i++)
        {
            (string name, bool isImage) = attachments[i];
            string label = name ?? string.Empty;

            // Measure the (possibly truncated) label so the chip hugs its content up to the cap.
            float labelMaxW = MathF.Max(1f, maxChipW - padX * 3f - kindW - xBox);
            string shown = TruncateToWidth(label, _settingsHintFormat, labelMaxW, out float labelW);

            float chipW = padX + kindW + padX * 0.5f + labelW + padX * 0.5f + xBox + padX;
            chipW = MathF.Min(chipW, maxChipW);

            // Stop if this chip would overflow the row width; keep the index slot empty so a later
            // RemoveAttachment(i) index can never point at the wrong chip.
            if (x + chipW > right + 0.5f)
            {
                _attachChipRemoveRects.Add(default);
                continue;
            }

            var chipRect = new Vortice.RawRectF(x, chipTop, x + chipW, chipTop + chipH);
            var rounded = new D2D.RoundedRectangle(chipRect, radius, radius);
            ctx.FillRoundedRectangle(rounded, _bubbleFillBrush);    // subtle white-tint glass fill
            ctx.DrawRoundedRectangle(rounded, _bubbleRimBrush, 1f); // slightly brighter 1px rim

            // Kind indicator: a tiny rounded square (image) or two stacked lines (text doc) at the
            // chip left, drawn with the chrome brush so it reads as a faint glyph.
            float kindCx = x + padX + kindW * 0.5f;
            float kindCy = chipTop + chipH * 0.5f;
            float kindHalf = kindW * 0.34f;
            float prevChrome = _chromeBrush.Opacity;
            _chromeBrush.Opacity = 0.82f;
            if (isImage)
            {
                var sq = new D2D.RoundedRectangle(
                    new Vortice.RawRectF(kindCx - kindHalf, kindCy - kindHalf, kindCx + kindHalf, kindCy + kindHalf),
                    kindHalf * 0.4f, kindHalf * 0.4f);
                ctx.DrawRoundedRectangle(sq, _chromeBrush, 1.4f);
                // A small dot inside hints at "image".
                ctx.FillEllipse(new D2D.Ellipse(new Vector2(kindCx - kindHalf * 0.25f, kindCy + kindHalf * 0.1f), kindHalf * 0.28f, kindHalf * 0.28f), _chromeBrush);
            }
            else
            {
                // Text doc: an outlined rect with two short "text" lines.
                var rect = new Vortice.RawRectF(kindCx - kindHalf * 0.8f, kindCy - kindHalf, kindCx + kindHalf * 0.8f, kindCy + kindHalf);
                ctx.DrawRectangle(rect, _chromeBrush, 1.4f);
                ctx.DrawLine(new Vector2(rect.Left + kindHalf * 0.3f, kindCy - kindHalf * 0.3f), new Vector2(rect.Right - kindHalf * 0.3f, kindCy - kindHalf * 0.3f), _chromeBrush, 1.2f);
                ctx.DrawLine(new Vector2(rect.Left + kindHalf * 0.3f, kindCy + kindHalf * 0.3f), new Vector2(rect.Right - kindHalf * 0.3f, kindCy + kindHalf * 0.3f), _chromeBrush, 1.2f);
            }
            _chromeBrush.Opacity = prevChrome;

            // Filename text.
            float textLeft = x + padX + kindW + padX * 0.5f;
            float textRight = x + chipW - padX - xBox - padX * 0.5f;
            if (textRight > textLeft && shown.Length > 0)
            {
                var textRect = new Vortice.RawRectF(textLeft, chipTop, textRight, chipTop + chipH);
                ctx.DrawText(shown, _settingsHintFormat, textRect, _bubbleTextBrush);
            }

            // ✕ remove target at the chip's right; record its rect for the host hit-test.
            float xbLeft = x + chipW - padX - xBox;
            float xbTop  = chipTop + (chipH - xBox) * 0.5f;
            var removeRect = new Vortice.RawRectF(xbLeft, xbTop, xbLeft + xBox, xbTop + xBox);
            _attachChipRemoveRects.Add(removeRect);

            // Draw the ✕ glyph (two crossed lines) inside the remove box.
            float xcx = xbLeft + xBox * 0.5f, xcy = xbTop + xBox * 0.5f, g = xBox * 0.26f;
            float prevX = _chromeBrush.Opacity;
            _chromeBrush.Opacity = 0.88f;
            ctx.DrawLine(new Vector2(xcx - g, xcy - g), new Vector2(xcx + g, xcy + g), _chromeBrush, 1.6f);
            ctx.DrawLine(new Vector2(xcx - g, xcy + g), new Vector2(xcx + g, xcy - g), _chromeBrush, 1.6f);
            _chromeBrush.Opacity = prevX;

            x += chipW + gap;
        }
    }

    /// <summary>
    /// Returns <paramref name="text"/> truncated with a trailing "…" so it fits within
    /// <paramref name="maxW"/> px when laid out with <paramref name="format"/>, and reports the
    /// measured width of the result in <paramref name="measuredW"/>. Cheap (one throw-away layout,
    /// then a short binary-ish trim) — called once per chip on a draw, not in a tight loop.
    /// </summary>
    private string TruncateToWidth(string text, IDWriteTextFormat format, float maxW, out float measuredW)
    {
        measuredW = 0f;
        if (_dwriteFactory is null || string.IsNullOrEmpty(text) || maxW <= 1f) return string.Empty;

        float Measure(string s)
        {
            using IDWriteTextLayout l = _dwriteFactory.CreateTextLayout(s, format, 100000f, 1000f);
            return l.Metrics.WidthIncludingTrailingWhitespace;
        }

        float full = Measure(text);
        if (full <= maxW) { measuredW = full; return text; }

        // Drop characters from the end until "head…" fits. Linear from the end is fine for filenames.
        const string ell = "…";
        for (int len = text.Length - 1; len >= 1; len--)
        {
            string candidate = text.Substring(0, len) + ell;
            float w = Measure(candidate);
            if (w <= maxW) { measuredW = w; return candidate; }
        }
        measuredW = Measure(ell);
        return ell;
    }

    /// <summary>
    /// Draws the answer-panel chrome — a pure-glass close (✕) button at top-left and a
    /// settings (⚙ gear) button at top-right — and records their hit rects (target px). The buttons
    /// the SAME gear glyph + icon text format as the Ask-bar paperclip/attach so it reads identically.
    /// </summary>
    public void DrawCardChrome(D2D.ID2D1DeviceContext ctx, float cardLeft, float cardTop,
                               float cardWidth, int pillHeight)
    {
        if (!_initialized || _chromeBrush is null) return;

        float r     = pillHeight * 0.26f;   // button radius (tunable)
        float inset = pillHeight * 0.20f;   // gap from the card corner (tunable)
        float cy         = cardTop + inset + r;
        float closeCx    = cardLeft + inset + r;
        float settingsCx = cardLeft + cardWidth - inset - r;

        _closeRect    = new Vortice.RawRectF(closeCx - r, cy - r, closeCx + r, cy + r);
        _settingsRect = new Vortice.RawRectF(settingsCx - r, cy - r, settingsCx + r, cy + r);

        DrawGlassButton(ctx, closeCx, cy, r, isClose: true);
        DrawGlassButton(ctx, settingsCx, cy, r, isClose: false);
    }

    private void DrawGlassButton(D2D.ID2D1DeviceContext ctx, float cx, float cy, float r,
                                 bool isClose)
    {
        var center = new System.Numerics.Vector2(cx, cy);

        // Glass body: faint fill + bright rim (pure glass — no black gradient).
        _chromeBrush!.Opacity = 0.10f;                                  // fill (tunable)
        ctx.FillEllipse(new D2D.Ellipse(center, r, r), _chromeBrush);
        _chromeBrush.Opacity = 0.55f;                                   // rim (tunable)
        ctx.DrawEllipse(new D2D.Ellipse(center, r, r), _chromeBrush, 1.5f);

        // Glyph.
        _chromeBrush.Opacity = 0.92f;                                   // glyph (tunable)
        if (isClose)
        {
            float g = r * 0.42f;                                        // glyph half-size (tunable)
            ctx.DrawLine(new System.Numerics.Vector2(cx - g, cy - g), new System.Numerics.Vector2(cx + g, cy + g), _chromeBrush, 2f);
            ctx.DrawLine(new System.Numerics.Vector2(cx - g, cy + g), new System.Numerics.Vector2(cx + g, cy - g), _chromeBrush, 2f);
        }
        else
        {
            // Settings gear: the SAME glyph + icon text format the Ask-bar paperclip/attach uses, centred in the
            // button rect via _gearFormat (Center/Center). Drawn with the glass chrome brush so it
            // matches the close ✕. When the icon font is unavailable the gear simply doesn't draw —
            // there is no vector fallback for the gear (the glass rim still reads as a button).
            if (_gearFormat is not null && _micFontAvailable)
            {
                var glyphRect = new Vortice.RawRectF(cx - r, cy - r, cx + r, cy + r);
                ctx.DrawText(GearGlyph, _gearFormat, glyphRect, _chromeBrush);
            }
        }

        _chromeBrush.Opacity = 1f; // restore default for the next user of this brush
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
                     left, right, y, boxH, boxRadius, textPadX,
                     view.BaseUrlSelStart, view.BaseUrlSelEnd);

        // ---- API Key field (text is already masked to dots by the host) --------------------
        y = lay.ApiKeyBoxTop - labelH;
        DrawFieldLabel(ctx, "API Key", left, y, labelH);
        y += labelH;
        DrawFieldBox(ctx, view.ApiKeyMasked, view.ApiKeyCaret, view.ApiKeyFocused,
                     left, right, y, boxH, boxRadius, textPadX,
                     view.ApiKeySelStart, view.ApiKeySelEnd);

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
            float listTop = y;
            float listH   = MathF.Max(0f, listBottom - listTop);
            float contentH = view.Models.Count * rowH;
            float scroll  = Math.Clamp(view.ModelScrollOffset, 0f, MathF.Max(0f, contentH - listH));

            // Clip rows to the visible list band so scrolled rows don't spill over the label/hint.
            ctx.PushAxisAlignedClip(
                new Vortice.RawRectF(left, listTop, right, listBottom), D2D.AntialiasMode.Aliased);
            for (int i = 0; i < view.Models.Count; i++)
            {
                float ryTop = listTop - scroll + i * rowH;
                if (ryTop + rowH <= listTop || ryTop >= listBottom) continue; // outside the visible band

                if (i == view.SelectedModel)
                {
                    var selRect = new D2D.RoundedRectangle(
                        new Vortice.RawRectF(left, ryTop, right, ryTop + rowH), boxRadius, boxRadius);
                    // Brighten the selection a touch more when the list itself is focused.
                    float prev = _settingsSelBrush!.Opacity;
                    _settingsSelBrush.Opacity = view.ModelFocused ? prev : prev * 0.6f;
                    ctx.FillRoundedRectangle(selRect, _settingsSelBrush);
                    _settingsSelBrush.Opacity = prev;
                }
                var rowRect = new Vortice.RawRectF(left + textPadX, ryTop, right - textPadX, ryTop + rowH);
                ctx.DrawText(view.Models[i], _settingsFieldFormat!, rowRect, _settingsTextBrush!);
            }
            ctx.PopAxisAlignedClip();

            // Scrollbar thumb on the right edge — only when the list overflows its band.
            if (contentH > listH + 0.5f)
            {
                float thumbW = MathF.Max(3f, pillHeight * 0.025f);
                float thumbH = MathF.Max(rowH * 0.6f, listH * (listH / contentH));
                float maxScroll = contentH - listH;
                float thumbY = listTop + (maxScroll <= 0f ? 0f : (scroll / maxScroll) * (listH - thumbH));
                float thumbX = right - thumbW;
                var thumb = new D2D.RoundedRectangle(
                    new Vortice.RawRectF(thumbX, thumbY, thumbX + thumbW, thumbY + thumbH),
                    thumbW * 0.5f, thumbW * 0.5f);
                ctx.FillRoundedRectangle(thumb, _settingsBoxFocusBrush!);
            }

            // A fetch notice (e.g. fell back to the saved model) under the list, only when the list
            // fits without scrolling and there's room below it.
            if (view.Notice is { Length: > 0 } && contentH <= listH)
            {
                float ny = listTop + contentH;
                if (ny + rowH <= listBottom)
                {
                    var noticeRect = new Vortice.RawRectF(left, ny, right, ny + rowH);
                    ctx.DrawText(view.Notice, _settingsHintFormat!, noticeRect, _settingsHintBrush!);
                }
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
                              float left, float right, float top, float boxH, float radius, float textPadX,
                              int selStart = -1, int selEnd = -1)
    {
        var boxRect = new Vortice.RawRectF(left, top, right, top + boxH);
        var rounded = new D2D.RoundedRectangle(boxRect, radius, radius);
        ctx.FillRoundedRectangle(rounded, focused ? _settingsBoxFocusBrush! : _settingsBoxBrush!);

        float textLeft = left + textPadX;
        float textRight = right - textPadX;
        float visibleW = MathF.Max(1f, textRight - textLeft);

        // Caret X (prefix width, relative to text origin) — measured even when not focused so a long
        // value can reveal its tail. A long key would otherwise spill past the box.
        float caretX = 0f;
        if (_dwriteFactory is not null && _settingsFieldFormat is not null && text.Length > 0)
        {
            int ci = Math.Clamp(caretIndex, 0, text.Length);
            using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
                text, _settingsFieldFormat, 100000f, boxH);
            layout.HitTestTextPosition((uint)ci, false, out caretX, out float _cy, out _);
        }
        // Horizontal scroll so the caret stays just inside the right edge when the value is longer
        // than the box (keeps typing visible; reveals the tail of a long masked key).
        float scrollX = MathF.Max(0f, caretX - (visibleW - textPadX));
        float originX = textLeft - scrollX;
        float drawW   = scrollX + visibleW + 4f;

        // Clip the text / selection / caret to the box interior so nothing overflows the field.
        ctx.PushAxisAlignedClip(
            new Vortice.RawRectF(textLeft, top, textRight, top + boxH), D2D.AntialiasMode.Aliased);

        // Selection highlight band behind the field text (focused field only).
        if (focused && text.Length > 0)
        {
            float bandH = boxH * 0.62f;
            float bandTop = top + (boxH - bandH) * 0.5f;
            DrawSelectionBand(ctx, text, _settingsFieldFormat!, originX, drawW,
                              bandTop, bandTop + bandH, selStart, selEnd);
        }
        if (text.Length > 0)
        {
            var textRect = new Vortice.RawRectF(originX, top, originX + drawW, top + boxH);
            ctx.DrawText(text, _settingsFieldFormat!, textRect, _settingsTextBrush!);
        }

        if (focused)
        {
            // Caret bar (reuse the prismatic gradient brush so it matches the query caret).
            float caretScreenX = originX + caretX;
            float caretH = boxH * 0.60f;
            float caretTop = top + (boxH - caretH) * 0.5f;
            float caretW = 3f; // tunable
            var caretRect = new D2D.RoundedRectangle(
                new Vortice.RawRectF(caretScreenX - caretW * 0.5f, caretTop, caretScreenX + caretW * 0.5f, caretTop + caretH),
                caretW * 0.5f, caretW * 0.5f);
            if (_caretBrush is not null)
            {
                _caretBrush.StartPoint = new Vector2(caretScreenX, caretTop);
                _caretBrush.EndPoint = new Vector2(caretScreenX, caretTop + caretH);
                ctx.FillRoundedRectangle(caretRect, _caretBrush);
            }
            else
            {
                ctx.FillRoundedRectangle(caretRect, _settingsTextBrush!);
            }
        }

        ctx.PopAxisAlignedClip();
    }

    /// <summary>
    /// Fills a translucent highlight band behind the characters [selStart, selEnd) of
    /// <paramref name="text"/> drawn with <paramref name="format"/> at <paramref name="textLeft"/>.
    /// No-op when the range is empty/invalid. Start/end X are measured with the same
    /// <c>HitTestTextPosition</c> technique the carets use, so the band aligns exactly with glyphs.
    /// </summary>
    private void DrawSelectionBand(D2D.ID2D1DeviceContext ctx, string text, IDWriteTextFormat format,
                                   float textLeft, float layoutW, float top, float bottom,
                                   int selStart, int selEnd)
    {
        if (_dwriteFactory is null || _selectionBrush is null || text.Length == 0) return;
        if (selStart < 0 || selEnd < 0) return;
        int a = Math.Clamp(Math.Min(selStart, selEnd), 0, text.Length);
        int b = Math.Clamp(Math.Max(selStart, selEnd), 0, text.Length);
        if (a == b) return;

        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
            text, format, MathF.Max(1f, layoutW), MathF.Max(1f, bottom - top));
        layout.HitTestTextPosition((uint)a, false, out float xa, out _, out _);
        layout.HitTestTextPosition((uint)b, false, out float xb, out _, out _);
        float l = textLeft + MathF.Min(xa, xb);
        float r = textLeft + MathF.Max(xa, xb);
        var rect = new D2D.RoundedRectangle(new Vortice.RawRectF(l, top, r, bottom), 3f, 3f);
        ctx.FillRoundedRectangle(rect, _selectionBrush);
    }

    /// <summary>
    /// Maps a local X offset (px, relative to the text's left edge) to an insertion-point index
    /// within <paramref name="text"/> laid out with <paramref name="format"/>. Walks caret
    /// positions on a single throw-away layout and returns the index whose character cell the X
    /// falls into (snapping to the nearer edge). Used only on mouse events, so the per-click
    /// layout build is cheap.
    /// </summary>
    private int IndexFromX(string text, IDWriteTextFormat format, float layoutW, float localX)
    {
        if (_dwriteFactory is null || text.Length == 0 || localX <= 0f) return 0;
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(
            text, format, MathF.Max(1f, layoutW), 100f);
        float prevX = 0f;
        for (int i = 0; i <= text.Length; i++)
        {
            layout.HitTestTextPosition((uint)i, false, out float cx, out _, out _);
            if (i == 0) { prevX = cx; continue; }
            float mid = (prevX + cx) * 0.5f;   // char (i-1) spans [prevX, cx]
            if (localX < mid) return i - 1;
            prevX = cx;
        }
        return text.Length;
    }

    /// <summary>
    /// Maps a TARGET-px point to an insertion index in the query field, or null when the point is
    /// outside the field text band (or the field is empty). Mirrors the geometry in <see cref="Draw"/>.
    /// </summary>
    public int? HitTestQuery(float x, float y, int width, int height, string queryText,
                             float pillLeft, float pillTop)
    {
        if (!_initialized || _textFormat is null || _dwriteFactory is null || queryText.Length == 0) return null;
        float h = height;   // base single-line height (sizing reference)
        float textLeft = pillLeft + QueryTextLeftOffset(h);
        float wrapW = QueryWrapWidth(width, h);
        float topPad = MathF.Max(0f, (h - _queryLineH) * 0.5f);
        float textTop = pillTop + topPad;

        // Build the same wrapped layout the draw pass uses, then map the point to an index. The
        // grown pill can be taller than `height` (base), so the clickable band spans the measured
        // content, not just the base height.
        using IDWriteTextLayout layout = _dwriteFactory.CreateTextLayout(queryText, _textFormat, wrapW, 100000f);
        float contentH = layout.Metrics.Height;
        float visibleH = QueryMaxLines * _queryLineH;
        float shownH = MathF.Min(contentH, visibleH);    // text region actually drawn (capped → scrolled)
        if (y < pillTop || y > textTop + shownH + topPad) return null;

        float localX = MathF.Max(0f, x - textLeft);
        // Add the current scroll offset (set by the draw pass) so clicks map to the right line.
        float localY = Math.Clamp((y - textTop) + _queryScrollY, 0f, MathF.Max(0f, contentH - 1f));
        HitTestMetrics hit = layout.HitTestPoint(localX, localY,
            out SharpGen.Runtime.RawBool isTrailing, out _);
        int idx = (int)hit.TextPosition + (isTrailing ? 1 : 0);
        return Math.Clamp(idx, 0, queryText.Length);
    }

    /// <summary>
    /// Maps a TARGET-px point to a (settings field, insertion index) when it lands inside the Base
    /// URL or API Key box, else null. Rebuilds the shared <see cref="SettingsLayout"/> so hit-test
    /// and draw agree. The API key text passed here is already masked (equal length), so indices map.
    /// </summary>
    public (SettingsField field, int index)? HitTestSettingsText(
        float x, float y, int pillHeight,
        float panelLeft, float panelTop, float panelWidth, float panelHeight,
        string baseUrl, string apiKeyMasked)
    {
        if (!_initialized || _settingsFieldFormat is null) return null;
        var lay = new SettingsLayout(pillHeight, panelLeft, panelTop, panelWidth, panelHeight);
        if (x < lay.Left || x > lay.Right) return null;
        if (y >= lay.BaseUrlBoxTop && y < lay.BaseUrlBoxTop + lay.BoxH)
            return (SettingsField.BaseUrl, IndexInBox(baseUrl, lay, x));
        if (y >= lay.ApiKeyBoxTop && y < lay.ApiKeyBoxTop + lay.BoxH)
            return (SettingsField.ApiKey, IndexInBox(apiKeyMasked, lay, x));
        return null;
    }

    private int IndexInBox(string text, SettingsLayout lay, float x)
    {
        float textLeft = lay.Left + lay.TextPadX;
        float textRight = lay.Right - lay.TextPadX;
        if (x <= textLeft) return 0;
        return IndexFromX(text, _settingsFieldFormat!, MathF.Max(1f, textRight - textLeft), x - textLeft);
    }

    /// <summary>
    /// Maps a TARGET-px point to a (row index, insertion index) within the answer rows, or null
    /// when outside any row. Mirrors the geometry in <see cref="DrawAnswerRows"/>: walks rows using
    /// the SAME block-styled layout (heading sizes, gutter indent) so click-to-place lands correctly.
    /// The returned index is into the row's DISPLAY string (inline markers stripped) — the same space
    /// the selection band and the view-model's selection chars use.
    /// </summary>
    public (int row, int index)? HitTestAnswer(float x, float y, int pillWidth, int pillHeight,
                                               IReadOnlyList<RenderRow> rows, float pillLeft, float rowsTop)
    {
        if (!_initialized || _answerFormat is null || _dwriteFactory is null || rows.Count == 0) return null;
        float h = pillHeight;
        float left = pillLeft + h * AnswerPadFrac;
        float lineH = h * 0.26f;
        float baseSize = AnswerBaseSize(h);
        float wrapW = MathF.Max(1f, pillLeft + pillWidth - h * AnswerPadFrac - left);
        if (y < rowsTop) return null;

        // Rows have variable (wrapped, block-styled) heights, so walk them accumulating measured
        // heights rather than dividing by a fixed pitch.
        float rowTop = rowsTop;
        for (int i = 0; i < rows.Count; i++)
        {
            RenderRow row = rows[i];
            string text = row.Text ?? string.Empty;
            if (text.Length == 0)
            {
                if (y >= rowTop && y < rowTop + lineH) return (i, 0);
                rowTop += lineH;
                continue;
            }

            using IDWriteTextLayout layout = BuildRowLayout(row, wrapW, baseSize, lineH,
                                                            out string display, out float textIndent);
            float rowH = layout.Metrics.Height;
            if (y >= rowTop && y < rowTop + rowH)
            {
                float textX = left + textIndent;
                if (display.Length == 0 || x <= textX) return (i, 0);
                // HitTestPoint maps the (x,y) within the row's layout to a text position, handling
                // multi-line wrapped rows natively (the right Y picks the right line). X is relative
                // to the text origin (past the gutter indent).
                HitTestMetrics hm = layout.HitTestPoint(
                    x - textX, y - rowTop,
                    out SharpGen.Runtime.RawBool isTrailing, out _);
                int charIdx = (int)hm.TextPosition + (isTrailing ? 1 : 0);
                return (i, Math.Clamp(charIdx, 0, display.Length));
            }
            rowTop += rowH;
        }
        return null;
    }

    /// <summary>
    /// Geometry fallback for the microphone when no Segoe icon font is installed: a
    /// rounded-rect capsule body, an arc cradle, a short stem, and a base line — all in the
    /// light-grey text colour. Drawn with the device context's stroke primitives.
    /// </summary>
    private void DrawMicGeometry(D2D.ID2D1DeviceContext ctx, float left, float right, float pillTop, float h, float micSize)
    {
        // Use the grey text gradient (set by Draw to span the icon band) so the drawn-geometry mic
        // matches the icon-font glyphs; fall back to the solid brush if the gradient is unavailable.
        D2D.ID2D1Brush brush = _textGradientBrush ?? (D2D.ID2D1Brush)_micGeomBrush!;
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
        _selectionBrush?.Dispose();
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
        _orbCoreBrush?.Dispose();
        _orbGlowBrush?.Dispose();
        _chromeBrush?.Dispose();
        _lookingFormat?.Dispose();
        _citationBrush?.Dispose();
        _errorBrush?.Dispose();
        _codeBlockBgBrush?.Dispose();
        _quoteBarBrush?.Dispose();
        _answerBrush?.Dispose();
        _answerFormat?.Dispose();
        _bubbleTextBrush?.Dispose();
        _bubbleRimBrush?.Dispose();
        _bubbleFillBrush?.Dispose();
        _questionFormat?.Dispose();
        _micGeomBrush?.Dispose();
        _caretBlueBrush?.Dispose();
        _caretRedBrush?.Dispose();
        _caretBrush?.Dispose();
        _caretStops?.Dispose();
        _textBrush?.Dispose();
        _textGradientBrush?.Dispose();
        _textGradientStops?.Dispose();
        _micFormat?.Dispose();
        _textFormat?.Dispose();
        _placeholderFormat?.Dispose();
        _appFontCollection?.Dispose();
        _dwriteFactory?.Dispose();
        _initialized = false;
    }
}
