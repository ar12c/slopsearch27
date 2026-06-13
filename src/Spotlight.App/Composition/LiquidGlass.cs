// LiquidGlass.cs — Liquid-glass material + bloom animation helpers (Tier 1).
// Isolated composition helper: no dependency on MainWindow, ViewModel, or XAML
// resource dictionaries. Palette constants mirror GlassStyles.xaml so they stay
// in sync without needing a runtime XAML lookup.
//
// Prerequisites (already in Spotlight.App.csproj):
//   Microsoft.WindowsAppSDK 2.2.0   → Microsoft.UI.Composition
//   Microsoft.Graphics.Win2D 1.4.0  → Microsoft.Graphics.Canvas.Effects

using System.Numerics;
using Microsoft.Graphics.Canvas;         // CanvasComposite enum — used by CompositeEffect.Mode
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Windows.UI;

namespace Spotlight.App.Composition;

/// <summary>
/// Static helpers that build the liquid-glass Composition material and the
/// bloom open/collapse animations described in the overlay redesign spec §4–§5.
/// </summary>
/// <remarks>
/// <para>
/// Most methods are stateless on the compositor — callers own every object
/// returned and are responsible for disposal.  The exception is
/// <see cref="GetOrBuildGlassFactory"/>, which mutates the static
/// <c>_glassFactory</c> / <c>_cachedCompositor</c> cache fields.
/// </para>
/// <para>
/// The effect-factory cache (<see cref="_glassFactory"/>) is keyed on the
/// (compositor, blurRadius, saturation, tintAlpha) 4-tuple; a new factory is
/// built only when those parameters differ from the last call.  In the common
/// single-surface case the factory is created once and reused for every
/// <c>CreateGlassBrush</c> call.
/// </para>
/// </remarks>
public static class LiquidGlass
{
    // ------------------------------------------------------------------
    // Palette — mirrors GlassStyles.xaml; update both if the design changes.
    // ------------------------------------------------------------------

    /// <summary>Near-black glass base: <c>#FF0C0C0E</c>.</summary>
    private static readonly Color GlassBaseColor = Color.FromArgb(0xFF, 0x0C, 0x0C, 0x0E);

    /// <summary>Strong white rim at ~25% alpha: <c>#40FFFFFF</c>.</summary>
    private static readonly Color RimStrongColor = Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF);

    /// <summary>Weak white rim at ~15% alpha: <c>#26FFFFFF</c>.</summary>
    private static readonly Color RimWeakColor = Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF);

    /// <summary>Transparent white (used as gradient stops that fade to nothing).</summary>
    private static readonly Color TransparentWhite = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);

    /// <summary>Drop-shadow color: very dark, ~70% alpha.</summary>
    private static readonly Color ShadowColor = Color.FromArgb(0xB3, 0x00, 0x00, 0x00);

    // ------------------------------------------------------------------
    // Bloom geometry defaults
    // ------------------------------------------------------------------

    /// <summary>
    /// Collapsed (seed) state: 18 px circle fused under the search pill.
    /// Corner radius = half of size so it renders as a perfect circle.
    /// </summary>
    private const float CollapsedCircleDiameter = 18f;

    /// <summary>Corner radius of the expanded drawer surface.</summary>
    private const float ExpandedCornerRadius = 24f;

    // ------------------------------------------------------------------
    // Effect-factory cache (last-used parameters + factory instance).
    // ------------------------------------------------------------------

    private static CompositionEffectFactory? _glassFactory;
    private static Compositor?               _cachedCompositor;
    private static float _cachedBlur;
    private static float _cachedSaturation;
    private static float _cachedTintAlpha;

    // Internal name used to bind the compositor backdrop brush to the graph.
    private const string BackdropSourceName = "Backdrop";

    // ------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------

    /// <summary>
    /// Creates the Apple ease-out cubic-bezier easing function
    /// <c>cubic-bezier(0.2, 0.7, 0.3, 1.0)</c> used by all bloom animations.
    /// </summary>
    /// <param name="compositor">The compositor that owns the returned object.</param>
    /// <returns>A <see cref="CubicBezierEasingFunction"/> for use in key-frame animations.</returns>
    public static CubicBezierEasingFunction CreateAppleEase(Compositor compositor)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        // Apple's signature spring-like ease-out: fast start, smooth landing.
        return compositor.CreateCubicBezierEasingFunction(
            controlPoint1: new Vector2(0.2f, 0.7f),
            controlPoint2: new Vector2(0.3f, 1.0f));
    }

    /// <summary>
    /// Creates a per-surface backdrop-glass brush: desktop pixels blurred,
    /// saturated for a vivid "liquid" look, and composited over a near-black tint.
    /// </summary>
    /// <remarks>
    /// The underlying <see cref="CompositionEffectFactory"/> is cached on the
    /// last-used (blurRadius, saturation, tintAlpha) triple, so the expensive
    /// effect-graph compilation only happens once in the common case where all
    /// surfaces share the same material parameters.
    /// </remarks>
    /// <param name="compositor">The compositor that owns the returned brush.</param>
    /// <param name="blurRadius">Gaussian blur radius in DIPs (default 36).</param>
    /// <param name="saturation">Saturation multiplier — 1.0 = unchanged, 1.6 = vivid (default).</param>
    /// <param name="tintAlpha">Alpha of the near-black tint overlay (0–1, default 0.55).</param>
    /// <returns>
    /// A <see cref="CompositionEffectBrush"/> whose <c>Backdrop</c> source is
    /// wired to the real compositor backdrop brush.  Assign this as a visual's
    /// <c>Brush</c> to paint live blurred desktop content beneath it.
    /// The returned brush internally holds a compositor backdrop brush; both are
    /// released when the caller disposes the returned effect brush.
    /// </returns>
    public static CompositionEffectBrush CreateGlassBrush(
        Compositor compositor,
        float blurRadius = 36f,
        float saturation = 1.6f,
        float tintAlpha = 0.55f)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        var factory = GetOrBuildGlassFactory(compositor, blurRadius, saturation, tintAlpha);
        var brush = factory.CreateBrush();

        // Bind the live backdrop to the named input slot in the effect graph.
        brush.SetSourceParameter(BackdropSourceName, compositor.CreateBackdropBrush());

        return brush;
    }

    /// <summary>
    /// Creates a top-weighted specular rim brush: a vertical linear gradient
    /// from a strong white at the top (~25% alpha) through a weak band (~15%)
    /// fading to transparent by 30% of the height — matching the rim highlight
    /// in the design spec and GlassStyles.xaml.
    /// </summary>
    /// <param name="compositor">The compositor that owns the returned brush.</param>
    /// <returns>A <see cref="CompositionLinearGradientBrush"/> suitable for a thin border or overlay visual.</returns>
    public static CompositionLinearGradientBrush CreateRimBrush(Compositor compositor)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        var rim = compositor.CreateLinearGradientBrush();

        // Top → bottom (StartPoint default is (0,0); EndPoint default is (1,0)
        // which gives left→right — override to top→bottom).
        rim.StartPoint = new Vector2(0.5f, 0f);
        rim.EndPoint   = new Vector2(0.5f, 1f);

        // Strong white at very top.
        var stop0 = compositor.CreateColorGradientStop();
        stop0.Offset = 0.00f;
        stop0.Color  = RimStrongColor;

        // Softer at ~12% — brief glow band.
        var stop1 = compositor.CreateColorGradientStop();
        stop1.Offset = 0.12f;
        stop1.Color  = RimWeakColor;

        // Fully transparent by 30% — no bottom shade on the rim layer itself.
        var stop2 = compositor.CreateColorGradientStop();
        stop2.Offset = 0.30f;
        stop2.Color  = TransparentWhite;

        rim.ColorStops.Add(stop0);
        rim.ColorStops.Add(stop1);
        rim.ColorStops.Add(stop2);

        return rim;
    }

    /// <summary>
    /// Creates a soft dark drop shadow suitable for a floating glass drawer:
    /// blur radius ~30, Y offset ~16, using the design's dark shadow color.
    /// </summary>
    /// <param name="compositor">The compositor that owns the returned shadow.</param>
    /// <returns>
    /// A <see cref="DropShadow"/> ready to assign to a <see cref="SpriteVisual"/>'s
    /// or <see cref="ShapeVisual"/>'s <c>Shadow</c> property.
    /// </returns>
    public static DropShadow CreateGlassShadow(Compositor compositor)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        var shadow = compositor.CreateDropShadow();
        shadow.BlurRadius = 30f;
        shadow.Offset     = new Vector3(0f, 16f, 0f);
        shadow.Color      = ShadowColor;
        shadow.Mask       = null; // Full shadow; caller can set a mask if needed.

        return shadow;
    }

    /// <summary>
    /// Animates a glass drawer surface from the collapsed 18 px seed-circle state
    /// to the specified expanded dimensions, using the Apple ease-out curve at
    /// ~360 ms (Tier 1 bloom — no metaball bridge).
    /// </summary>
    /// <remarks>
    /// The method explicitly seeds the collapsed state at entry
    /// (<c>geometry.Size</c>, <c>geometry.CornerRadius</c>, and <c>surface.Offset</c>
    /// are all set to the 18 px circle values before the animations start), so
    /// callers do not need to pre-position the surface.  The animation then
    /// simultaneously drives:
    /// <list type="bullet">
    ///   <item><see cref="CompositionRoundedRectangleGeometry.Size"/> (Vector2 key-frame)</item>
    ///   <item><see cref="CompositionRoundedRectangleGeometry.CornerRadius"/> (Vector2 key-frame)</item>
    ///   <item><see cref="Visual.Offset"/> on the <see cref="ShapeVisual"/> (Vector3 key-frame)</item>
    /// </list>
    /// All three share the same cubic-bezier easing so the surface morphs as one
    /// cohesive shape.
    /// </remarks>
    /// <param name="surface">The <see cref="ShapeVisual"/> whose <c>Offset</c> is animated.</param>
    /// <param name="geometry">The <see cref="CompositionRoundedRectangleGeometry"/> whose <c>Size</c> and <c>CornerRadius</c> are animated.</param>
    /// <param name="expandedSize">Target <c>Size</c> of the expanded drawer (e.g. 520 × content-height).</param>
    /// <param name="expandedOffset">Target <c>Offset</c> of the visual in the parent coordinate space.</param>
    /// <param name="expandedCornerRadius">Target corner radius (same value applied to X and Y, default 24).</param>
    /// <param name="collapsedOffset">Starting <c>Offset</c> — where the seed circle is anchored.</param>
    /// <param name="duration">Total animation duration; defaults to 360 ms.</param>
    public static void AnimateBloomOpen(
        ShapeVisual surface,
        CompositionRoundedRectangleGeometry geometry,
        Vector2 expandedSize,
        Vector3 expandedOffset,
        float   expandedCornerRadius = ExpandedCornerRadius,
        Vector3 collapsedOffset      = default,
        TimeSpan? duration           = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(geometry);

        var compositor = surface.Compositor;
        var dur        = duration ?? TimeSpan.FromMilliseconds(360);
        var ease       = CreateAppleEase(compositor);

        var collapsedSize   = new Vector2(CollapsedCircleDiameter, CollapsedCircleDiameter);
        var collapsedRadius = new Vector2(CollapsedCircleDiameter / 2f, CollapsedCircleDiameter / 2f);
        var expandedRadius  = new Vector2(expandedCornerRadius, expandedCornerRadius);

        // Deterministically seed the collapsed state so the bloom always starts
        // from the 18 px circle regardless of whatever state the surface was in.
        geometry.Size         = collapsedSize;
        geometry.CornerRadius = collapsedRadius;
        surface.Offset        = collapsedOffset;

        // -- Size --
        var sizeAnim = compositor.CreateVector2KeyFrameAnimation();
        sizeAnim.Duration = dur;
        sizeAnim.InsertKeyFrame(0f, collapsedSize, ease);
        sizeAnim.InsertKeyFrame(1f, expandedSize,  ease);

        // -- Corner radius --
        var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
        radiusAnim.Duration = dur;
        radiusAnim.InsertKeyFrame(0f, collapsedRadius, ease);
        radiusAnim.InsertKeyFrame(1f, expandedRadius,  ease);

        // -- Offset --
        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Duration = dur;
        offsetAnim.InsertKeyFrame(0f, collapsedOffset, ease);
        offsetAnim.InsertKeyFrame(1f, expandedOffset,  ease);

        geometry.StartAnimation(nameof(CompositionRoundedRectangleGeometry.Size),         sizeAnim);
        geometry.StartAnimation(nameof(CompositionRoundedRectangleGeometry.CornerRadius), radiusAnim);
        surface.StartAnimation(nameof(Visual.Offset),                                     offsetAnim);
    }

    /// <summary>
    /// Animates a glass drawer surface from its current state (wherever it is,
    /// including mid-open) back to the collapsed 18 px seed-circle, using the
    /// Apple ease-out curve at ~220 ms (slightly faster than open, per spec).
    /// </summary>
    /// <remarks>
    /// Keyframe 0 uses an expression keyframe (<c>"this.StartingValue"</c>) so
    /// the collapse always starts smoothly from the surface's current animated
    /// position — preventing a pop if triggered during an in-progress open.
    /// </remarks>
    /// <param name="surface">The <see cref="ShapeVisual"/> whose <c>Offset</c> is animated.</param>
    /// <param name="geometry">The <see cref="CompositionRoundedRectangleGeometry"/> whose <c>Size</c> and <c>CornerRadius</c> are animated.</param>
    /// <param name="collapsedOffset">Target <c>Offset</c> — where the seed circle should land.</param>
    /// <param name="duration">Total animation duration; defaults to 220 ms.</param>
    public static void AnimateBloomCollapse(
        ShapeVisual surface,
        CompositionRoundedRectangleGeometry geometry,
        Vector3   collapsedOffset = default,
        TimeSpan? duration        = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(geometry);

        var compositor = surface.Compositor;
        var dur        = duration ?? TimeSpan.FromMilliseconds(220);
        var ease       = CreateAppleEase(compositor);

        var collapsedSize   = new Vector2(CollapsedCircleDiameter, CollapsedCircleDiameter);
        var collapsedRadius = new Vector2(CollapsedCircleDiameter / 2f, CollapsedCircleDiameter / 2f);

        // -- Size --
        var sizeAnim = compositor.CreateVector2KeyFrameAnimation();
        sizeAnim.Duration = dur;
        sizeAnim.InsertExpressionKeyFrame(0f, "this.StartingValue", ease);
        sizeAnim.InsertKeyFrame(1f, collapsedSize, ease);

        // -- Corner radius --
        var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
        radiusAnim.Duration = dur;
        radiusAnim.InsertExpressionKeyFrame(0f, "this.StartingValue", ease);
        radiusAnim.InsertKeyFrame(1f, collapsedRadius, ease);

        // -- Offset --
        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Duration = dur;
        offsetAnim.InsertExpressionKeyFrame(0f, "this.StartingValue", ease);
        offsetAnim.InsertKeyFrame(1f, collapsedOffset, ease);

        geometry.StartAnimation(nameof(CompositionRoundedRectangleGeometry.Size),         sizeAnim);
        geometry.StartAnimation(nameof(CompositionRoundedRectangleGeometry.CornerRadius), radiusAnim);
        surface.StartAnimation(nameof(Visual.Offset),                                     offsetAnim);
    }

    /// <summary>
    /// Convenience factory: builds a fully configured rounded-rect glass
    /// <see cref="ShapeVisual"/> — geometry, sprite shape, and glass fill brush —
    /// ready to insert into the Composition tree.
    /// </summary>
    /// <remarks>
    /// The returned visual has its <c>Size</c> set to match the geometry so it
    /// clips correctly.  The caller is responsible for setting <c>Offset</c>,
    /// attaching a <see cref="DropShadow"/> (via <see cref="CreateGlassShadow"/>),
    /// and parenting the visual.
    /// </remarks>
    /// <param name="compositor">The compositor that owns the returned objects.</param>
    /// <param name="size">Initial size of the surface in DIPs.</param>
    /// <param name="cornerRadius">Uniform corner radius; defaults to 24 (drawer expanded state).</param>
    /// <returns>
    /// A tuple of the <see cref="ShapeVisual"/> (insert into the tree) and its
    /// backing <see cref="CompositionRoundedRectangleGeometry"/> (animate to morph it).
    /// </returns>
    public static (ShapeVisual Visual, CompositionRoundedRectangleGeometry Geometry)
        CreateGlassSurface(
            Compositor compositor,
            Vector2    size,
            float      cornerRadius = ExpandedCornerRadius)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        var radius = new Vector2(cornerRadius, cornerRadius);

        // Geometry — the animatable rounded-rect shape descriptor.
        var geometry = compositor.CreateRoundedRectangleGeometry();
        geometry.Size         = size;
        geometry.CornerRadius = radius;

        // Sprite shape — wraps the geometry and holds the fill brush.
        var shape = compositor.CreateSpriteShape(geometry);
        shape.FillBrush = CreateGlassBrush(compositor);

        // ShapeVisual — the actual composition node that gets inserted into the tree.
        var visual = compositor.CreateShapeVisual();
        visual.Size = size;
        visual.Shapes.Add(shape);

        return (visual, geometry);
    }

    // ------------------------------------------------------------------
    // Private helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Returns a cached <see cref="CompositionEffectFactory"/> for the given
    /// (blurRadius, saturation, tintAlpha) triple, building a new one if the
    /// parameters differ from the last call.
    /// </summary>
    private static CompositionEffectFactory GetOrBuildGlassFactory(
        Compositor compositor,
        float blurRadius,
        float saturation,
        float tintAlpha)
    {
        // Fast path: same compositor and same parameters as last time → reuse.
        if (_glassFactory is not null
            && ReferenceEquals(_cachedCompositor, compositor)
            && _cachedBlur       == blurRadius
            && _cachedSaturation == saturation
            && _cachedTintAlpha  == tintAlpha)
        {
            return _glassFactory;
        }

        // Build the Win2D effect graph:
        //
        //   [BackdropBrush]
        //        │
        //   GaussianBlurEffect  (BlurAmount = blurRadius)
        //        │
        //   SaturationEffect    (Saturation = saturation)
        //        │                         ╲
        //   CompositeEffect ←──── ColorSourceEffect (near-black tint at tintAlpha)
        //        │  (SourceOver: tint is drawn over blurred/saturated desktop)
        //      output

        var blur = new GaussianBlurEffect
        {
            Name        = "Blur",
            BlurAmount  = blurRadius,
            BorderMode  = EffectBorderMode.Hard,
            Source      = new CompositionEffectSourceParameter(BackdropSourceName),
        };

        var sat = new SaturationEffect
        {
            Name       = "Saturation",
            Saturation = saturation,
            Source     = blur,
        };

        // Near-black tint colour baked from the palette constant at the requested alpha.
        var tintColor = Color.FromArgb(
            (byte)Math.Clamp(tintAlpha * 255f, 0f, 255f),
            GlassBaseColor.R,
            GlassBaseColor.G,
            GlassBaseColor.B);

        var tint = new ColorSourceEffect
        {
            Name  = "Tint",
            Color = tintColor,
        };

        // Composite: tint (source) over saturated blur (destination).
        // CanvasComposite.SourceOver places tint on top of the blurred desktop.
        var composite = new CompositeEffect
        {
            Name = "GlassComposite",
            Mode = CanvasComposite.SourceOver,
        };
        composite.Sources.Add(sat);  // destination (bottom layer — blurred desktop)
        composite.Sources.Add(tint); // source      (top layer  — semi-opaque tint)

        _glassFactory     = compositor.CreateEffectFactory(composite);
        _cachedCompositor = compositor;
        _cachedBlur       = blurRadius;
        _cachedSaturation = saturation;
        _cachedTintAlpha  = tintAlpha;

        return _glassFactory;
    }
}
