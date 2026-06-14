namespace Spotlight.Shell.Motion;

/// <summary>
/// Named easing curves that mirror the curves used in the web reference demo
/// (<c>web-demo/spotlight-demo.html</c>, spec §13b). Every curve maps a normalised
/// time in [0, 1] to a normalised progress value.
///
/// <list type="bullet">
///   <item><term><see cref="Spring"/></term>
///     <description>
///       <c>cubic-bezier(.32, 1.35, .5, 1)</c> — snappy spring with intentional
///       overshoot (the Y control-point 1.35 &gt; 1.0 lets progress exceed 1.0
///       briefly before settling). Used for the scale-up morph.
///     </description>
///   </item>
///   <item><term><see cref="EaseInOut"/></term>
///     <description>
///       <c>cubic-bezier(.42, 0, .58, 1)</c> — CSS <c>ease-in-out</c>.
///       Used for border-radius and opacity crossfades.
///     </description>
///   </item>
///   <item><term><see cref="EaseOut"/></term>
///     <description>
///       <c>cubic-bezier(0, 0, .58, 1)</c> — CSS <c>ease-out</c>.
///     </description>
///   </item>
///   <item><term><see cref="Linear"/></term>
///     <description>Identity mapping; used for the spinner rotation.</description>
///   </item>
/// </list>
/// </summary>
public enum Curve
{
    /// <summary>
    /// <c>cubic-bezier(.32, 1.35, .5, 1)</c> — spring with overshoot.
    /// Progress may briefly exceed 1.0 before settling.
    /// </summary>
    Spring,

    /// <summary><c>cubic-bezier(.42, 0, .58, 1)</c> — CSS ease-in-out.</summary>
    EaseInOut,

    /// <summary><c>cubic-bezier(0, 0, .58, 1)</c> — CSS ease-out.</summary>
    EaseOut,

    /// <summary>Linear — progress equals elapsed/duration with no easing.</summary>
    Linear,
}

/// <summary>
/// Pure, deterministic, allocation-free easing/spring evaluator for the
/// scale-up morph animation (spec §13b). No Windows or GPU dependencies —
/// callers supply elapsed time each frame; no clock is read internally.
///
/// <para>
/// The core algorithm is the standard CSS cubic-bezier solver:
/// a parametric cubic Bézier curve is defined on the unit square by two
/// interior control points <c>(x1,y1)</c> and <c>(x2,y2)</c>
/// (endpoints are implicitly (0,0) and (1,1)):
/// </para>
/// <code>
///   Bx(t) = 3(1-t)²t·x1 + 3(1-t)t²·x2 + t³        (x from parameter t)
///   By(t) = 3(1-t)²t·y1 + 3(1-t)t²·y2 + t³        (y = eased progress)
/// </code>
/// <para>
/// Given a normalised time <c>x ∈ [0,1]</c> we first find <c>t</c> such that
/// <c>Bx(t) = x</c> (Newton–Raphson with bisection fallback, ~8 iterations),
/// then evaluate <c>By(t)</c>. Because Y control-points are unconstrained,
/// <c>By(t)</c> may exceed 1.0 — that is the intentional overshoot of
/// <see cref="Curve.Spring"/>.
/// </para>
/// </summary>
public static class SpringEvaluator
{
    // -----------------------------------------------------------------------
    // Cubic-bezier control points for each named curve
    // -----------------------------------------------------------------------

    // Spring: cubic-bezier(.32, 1.35, .5, 1)
    private const float Sx1 = 0.32f, Sy1 = 1.35f, Sx2 = 0.50f, Sy2 = 1.00f;

    // ease-in-out: cubic-bezier(.42, 0, .58, 1)
    private const float Ex1 = 0.42f, Ey1 = 0.00f, Ex2 = 0.58f, Ey2 = 1.00f;

    // ease-out: cubic-bezier(0, 0, .58, 1)
    private const float Ox1 = 0.00f, Oy1 = 0.00f, Ox2 = 0.58f, Oy2 = 1.00f;

    // Newton–Raphson iteration limit and convergence epsilon (x domain)
    private const int   NewtonIterations = 8;
    private const float NewtonEpsilon    = 1e-7f;

    // Bisection fallback parameters
    private const int   BisectionIterations = 10;
    private const float BisectionEpsilon    = 1e-6f;

    // -----------------------------------------------------------------------
    // Public API
    // -----------------------------------------------------------------------

    /// <summary>
    /// Returns a normalised progress value for <paramref name="elapsedSeconds"/>
    /// through an animation of <paramref name="durationSeconds"/>.
    ///
    /// <list type="bullet">
    ///   <item>If <paramref name="durationSeconds"/> ≤ 0, returns 1.0 immediately.</item>
    ///   <item>If <paramref name="elapsedSeconds"/> ≥ <paramref name="durationSeconds"/>,
    ///         returns the settled end value (1.0 — never the overshoot).</item>
    ///   <item>If <paramref name="elapsedSeconds"/> &lt; 0, it is clamped to 0.</item>
    ///   <item>For <see cref="Curve.Spring"/> the return value may exceed 1.0
    ///         during the animation window before settling to exactly 1.0.</item>
    /// </list>
    /// </summary>
    /// <param name="elapsedSeconds">Seconds elapsed since the animation started. Clamped to ≥ 0.</param>
    /// <param name="durationSeconds">Total animation duration in seconds.</param>
    /// <param name="curve">Named easing curve to apply.</param>
    /// <returns>Normalised progress (may be &gt; 1.0 for <see cref="Curve.Spring"/> mid-flight).</returns>
    public static float Progress(float elapsedSeconds, float durationSeconds, Curve curve)
    {
        // Edge-cases: degenerate duration or animation finished
        if (durationSeconds <= 0f) return 1f;

        float t = elapsedSeconds < 0f ? 0f : elapsedSeconds;
        if (t >= durationSeconds)  return 1f;

        // Normalised time x ∈ (0, 1) — open interval (edge cases handled above)
        float x = t / durationSeconds;

        return curve switch
        {
            Curve.Linear    => x,
            Curve.Spring    => CubicBezierY(x, Sx1, Sy1, Sx2, Sy2),
            Curve.EaseInOut => CubicBezierY(x, Ex1, Ey1, Ex2, Ey2),
            Curve.EaseOut   => CubicBezierY(x, Ox1, Oy1, Ox2, Oy2),
            _               => x,
        };
    }

    /// <summary>
    /// Interpolates between <paramref name="from"/> and <paramref name="to"/> using
    /// <see cref="Progress"/>:
    /// <code>
    ///   result = from + (to - from) * Progress(elapsed, duration, curve)
    /// </code>
    /// For <see cref="Curve.Spring"/>, the result may briefly overshoot <paramref name="to"/>
    /// and then settle back to exactly <paramref name="to"/> at end-of-animation.
    /// </summary>
    /// <param name="from">Start value.</param>
    /// <param name="to">End (settled) value.</param>
    /// <param name="elapsedSeconds">Seconds elapsed since the animation started.</param>
    /// <param name="durationSeconds">Total animation duration in seconds.</param>
    /// <param name="curve">Named easing curve to apply.</param>
    /// <returns>Interpolated value; may exceed <paramref name="to"/> mid-animation for <see cref="Curve.Spring"/>.</returns>
    public static float Value(float from, float to, float elapsedSeconds, float durationSeconds, Curve curve)
        => from + (to - from) * Progress(elapsedSeconds, durationSeconds, curve);

    // -----------------------------------------------------------------------
    // Cubic-bezier solver (standard CSS algorithm)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Evaluates the Y output of a cubic Bézier defined by interior control points
    /// (x1,y1) and (x2,y2) at the normalised input time <paramref name="x"/>.
    ///
    /// <para>
    /// The curve is parameterised by <c>t ∈ [0,1]</c>:
    /// <code>
    ///   Bx(t) = 3(1-t)²t·x1 + 3(1-t)t²·x2 + t³
    ///   By(t) = 3(1-t)²t·y1 + 3(1-t)t²·y2 + t³
    /// </code>
    /// We solve <c>Bx(t) = x</c> for <c>t</c>, then return <c>By(t)</c>.
    /// </para>
    /// </summary>
    private static float CubicBezierY(float x, float x1, float y1, float x2, float y2)
    {
        // Precompute polynomial coefficients for the X component:
        //   Bx(t) = Cx·t + Bx·t² + Ax·t³
        // where the standard cubic-Bezier decomposition with P0=(0,0), P3=(1,1) gives:
        //   Cx = 3·x1
        //   Bx = 3·(x2 - x1) - Cx  = 3·x2 - 6·x1
        //   Ax = 1 - Cx - Bx        = 1 - 3·x2 + 3·x1
        float cx = 3f * x1;
        float bx = 3f * (x2 - x1) - cx;   // = 3·x2 - 6·x1
        float ax = 1f - cx - bx;            // = 1 - 3·x2 + 3·x1

        // Same for Y:
        float cy = 3f * y1;
        float by_ = 3f * (y2 - y1) - cy;
        float ay = 1f - cy - by_;

        // Find t such that Bx(t) = x using Newton–Raphson, with bisection fallback.
        float t = SolveCubicBezierT(x, ax, bx, cx);

        // Evaluate By(t) = ((ay·t + by_)·t + cy)·t  (Horner's method)
        return ((ay * t + by_) * t + cy) * t;
    }

    /// <summary>
    /// Evaluates the cubic polynomial <c>Bx(t) = ((ax·t + bx)·t + cx)·t</c>.
    /// </summary>
    private static float EvalBx(float t, float ax, float bx, float cx)
        => ((ax * t + bx) * t + cx) * t;

    /// <summary>
    /// Derivative <c>dBx/dt = (3·ax·t² + 2·bx·t + cx)</c>.
    /// </summary>
    private static float EvalBxDerivative(float t, float ax, float bx, float cx)
        => (3f * ax * t + 2f * bx) * t + cx;

    /// <summary>
    /// Finds the parameter <c>t ∈ [0,1]</c> such that <c>Bx(t) ≈ x</c>.
    ///
    /// Strategy:
    /// <list type="number">
    ///   <item>Start with a linear initial guess <c>t₀ = x</c>.</item>
    ///   <item>Run up to <see cref="NewtonIterations"/> Newton–Raphson steps:
    ///         <c>t ← t - (Bx(t)-x) / dBx/dt</c>.
    ///         If the derivative is too small (near-flat), skip to bisection.</item>
    ///   <item>If Newton has not converged to <see cref="NewtonEpsilon"/>, refine
    ///         with up to <see cref="BisectionIterations"/> bisection steps.</item>
    /// </list>
    /// </summary>
    private static float SolveCubicBezierT(float x, float ax, float bx, float cx)
    {
        // Initial guess: for well-behaved curves the linear approximation is good.
        float t = x;

        // --- Newton–Raphson phase ---
        for (int i = 0; i < NewtonIterations; i++)
        {
            float currentX = EvalBx(t, ax, bx, cx) - x;
            if (MathF.Abs(currentX) < NewtonEpsilon)
                return t;   // converged

            float slope = EvalBxDerivative(t, ax, bx, cx);
            if (MathF.Abs(slope) < 1e-9f)
                break;      // near-zero derivative — fall through to bisection

            t -= currentX / slope;
        }

        // Clamp after Newton — may have wandered slightly outside [0,1]
        t = MathF.Max(0f, MathF.Min(1f, t));

        // --- Bisection fallback (always converges, just slower) ---
        float lo = 0f, hi = 1f;
        // Re-seed from the Newton result (it's likely close)
        float mid = t;

        for (int i = 0; i < BisectionIterations; i++)
        {
            float midX = EvalBx(mid, ax, bx, cx) - x;
            if (MathF.Abs(midX) < BisectionEpsilon)
                return mid;

            if (midX < 0f) lo = mid;
            else           hi = mid;

            mid = (lo + hi) * 0.5f;
        }

        return mid;
    }
}
