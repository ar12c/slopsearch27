namespace Spotlight.Core.Animation;

/// <summary>
/// One orb's rendered state at an instant, in a stage centered at (0,0).
/// X/Y are px offsets from the cluster center; Scale multiplies the orb's base radius;
/// Brightness is 0..1.
/// </summary>
public readonly record struct OrbState(float X, float Y, float Scale, float Brightness);

/// <summary>
/// Pure geometry for the 6-orb "opposite-pair swap" loading animation. Deterministic in elapsed
/// seconds: same input → same output (no Random, no DateTime/Stopwatch reads here).
/// </summary>
public static class OrbLoader
{
    public const int OrbCount = 6;
    public const float SwapCycleSeconds = 12f;            // one full out-and-back swap cycle
    public const float ClusterRotationSeconds = 9f;       // one full cluster revolution
    public const float PairStaggerSeconds = SwapCycleSeconds / 3f; // 4s — pairs take turns
    public const float LeadPartnerOffsetSeconds = 0.5f;   // partner follows the lead by this much
    public const float RestScale = 1f;
    public const float ActiveScale = 1.8f;
    public const float RestBrightness = 0.45f;
    public const float ActiveBrightness = 1f;

    // Phase fractions of SwapCycleSeconds (12s): OutStart ≈ 1.2s hold, OutEnd ≈ 2.88s,
    // BackStart ≈ 6.72s, BackEnd ≈ 8.4s.  OutEnd−OutStart = BackEnd−BackStart = 0.14 (ramp width).
    private const double OutStart  = 0.10;   // hold ends, ramp-out begins
    private const double OutEnd    = 0.24;   // ramp-out ends, far hold begins
    private const double BackStart = 0.56;   // far hold ends, ramp-back begins
    private const double BackEnd   = 0.70;   // ramp-back ends, home hold begins

    /// <summary>Fills <paramref name="into"/> (length must be >= OrbCount) with the 6 orb states
    /// at <paramref name="elapsedSeconds"/>, for a cluster of the given <paramref name="radius"/> px.</summary>
    public static void Compute(double elapsedSeconds, float radius, Span<OrbState> into)
    {
        if (into.Length < OrbCount)
            throw new ArgumentException($"span must hold at least {OrbCount} orbs", nameof(into));

        double rot = (elapsedSeconds / ClusterRotationSeconds) * (2.0 * Math.PI);
        for (int i = 0; i < OrbCount; i++)
        {
            int pair = i % 3;                 // axes at 0°, 60°, 120°
            bool lead = i < 3;                // 0,1,2 lead; 3,4,5 are partners
            double startSign = lead ? -1.0 : 1.0;
            double delay = pair * PairStaggerSeconds + (lead ? 0.0 : LeadPartnerOffsetSeconds);
            double u = Frac((elapsedSeconds - delay) / SwapCycleSeconds);

            double frac = startSign * Env(u);     // signed position along the axis in [-1,1]
            double act  = Activity(u);            // 0..1 crossing activity
            double axisAngle = pair * (Math.PI / 3.0) + rot;

            float x = (float)(Math.Cos(axisAngle) * frac * radius);
            float y = (float)(Math.Sin(axisAngle) * frac * radius);
            float scale  = (float)(RestScale + (ActiveScale - RestScale) * act);
            float bright = (float)(RestBrightness + (ActiveBrightness - RestBrightness) * act);
            into[i] = new OrbState(x, y, scale, bright);
        }
    }

    // Fractional part in [0,1).
    internal static double Frac(double v) => v - Math.Floor(v);

    /// <summary>Position fraction in [-1,1] along the axis; +1 = the orb's own start end. Holds at
    /// the start end, ramps across to -1, holds, ramps back to +1.</summary>
    internal static double Env(double u)
    {
        if (u < OutStart)  return 1.0;
        if (u < OutEnd)    return Lerp(1.0, -1.0, (u - OutStart) / (OutEnd - OutStart));
        if (u < BackStart) return -1.0;
        if (u < BackEnd)   return Lerp(-1.0, 1.0, (u - BackStart) / (BackEnd - BackStart));
        return 1.0;
    }

    /// <summary>Crossing activity in [0,1] — a triangular pulse during each of the two crossings.</summary>
    internal static double Activity(double u)
        => Math.Max(Window(u, OutStart, OutEnd), Window(u, BackStart, BackEnd));

    private static double Window(double u, double lo, double hi)
    {
        if (u <= lo || u >= hi) return 0.0;
        double mid = (lo + hi) * 0.5;
        return u < mid ? (u - lo) / (mid - lo) : (hi - u) / (hi - mid);
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
