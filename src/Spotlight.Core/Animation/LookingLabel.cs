namespace Spotlight.Core.Animation;

/// <summary>
/// The label shown on the loading pill while an answer is in flight. It advances from an initial
/// acknowledgement to a "working" state after a short dwell. Pure: a function of elapsed time only.
/// </summary>
public static class LookingLabel
{
    /// <summary>Shown immediately when the loading phase begins.</summary>
    public const string Initial = "Looking into it";

    /// <summary>Shown after <see cref="SwitchAfterSeconds"/> have elapsed.</summary>
    public const string Working = "Working";

    /// <summary>Dwell before switching from <see cref="Initial"/> to <see cref="Working"/>.</summary>
    public const double SwitchAfterSeconds = 1.2;

    /// <summary>The label for the given seconds since the loading phase began. Negative inputs
    /// are treated as 0 (show <see cref="Initial"/>).</summary>
    public static string ForElapsed(double secondsSinceLooking)
        => secondsSinceLooking >= SwitchAfterSeconds ? Working : Initial;
}
