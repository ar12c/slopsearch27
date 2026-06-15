using Spotlight.Core.Animation;

namespace Spotlight.Core.Tests;

public class OrbLoaderTests
{
    private const float Radius = 20f;
    private const float PosTol = 1e-3f * Radius;   // 0.02f

    // ---- 1. Count & determinism --------------------------------------------

    [Fact]
    public void Compute_FillsSixOrbs()
    {
        // At a non-trivial time Compute must actually write all six slots — none may remain
        // at the default(OrbState) value of (0,0,0,0).  Scale is always >= RestScale > 0, so
        // Scale == 0 is the clearest sentinel for "slot was never written".
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(5.73, Radius, orbs);
        for (int i = 0; i < OrbLoader.OrbCount; i++)
            Assert.True(orbs[i].Scale >= OrbLoader.RestScale - 1e-3f,
                $"Orb {i} has default scale ({orbs[i].Scale}); Compute did not write it.");
    }

    [Fact]
    public void Compute_SameInputProducesIdenticalOutput()
    {
        var a = new OrbState[OrbLoader.OrbCount];
        var b = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(5.73, Radius, a);
        OrbLoader.Compute(5.73, Radius, b);
        for (int i = 0; i < OrbLoader.OrbCount; i++)
        {
            Assert.Equal(a[i].X, b[i].X);
            Assert.Equal(a[i].Y, b[i].Y);
            Assert.Equal(a[i].Scale, b[i].Scale);
            Assert.Equal(a[i].Brightness, b[i].Brightness);
        }
    }

    // ---- 2. Span too small throws ------------------------------------------

    [Fact]
    public void Compute_SpanTooSmall_ThrowsArgumentException()
    {
        var small = new OrbState[OrbLoader.OrbCount - 1];
        Assert.Throws<ArgumentException>(() => OrbLoader.Compute(0.0, Radius, small));
    }

    // ---- 3. Rest positions at t = 0 ----------------------------------------

    [Fact]
    public void Compute_AtT0_Orb0_AtNegativeXEnd()
    {
        // orb[0]: lead on axis 0°, startSign = -1, no delay, u = Frac(0/12) = 0
        // Env(0) = 1.0, frac = -1 * 1 = -1  => X = cos(0)*(-1)*radius = -radius, Y ~ 0
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(0.0, Radius, orbs);

        Assert.Equal(-Radius, orbs[0].X, precision: 2);
        Assert.Equal(0f, orbs[0].Y, precision: 2);
        Assert.InRange(orbs[0].Brightness, OrbLoader.RestBrightness - 1e-3f, OrbLoader.RestBrightness + 1e-3f);
        Assert.InRange(orbs[0].Scale,      OrbLoader.RestScale - 1e-3f,      OrbLoader.RestScale + 1e-3f);
    }

    [Fact]
    public void Compute_AtT0_Orb3_AtPositiveXEnd_OppositeOrb0()
    {
        // orb[3]: partner on axis 0°, startSign = +1, delay = 0.5s
        // At t=0: u = Frac((0 - 0.5)/12) = Frac(-0.0417) = 0.9583
        // Env(0.9583) = 1.0 (u >= 0.70 branch), frac = +1 * 1 = +1
        // => X = +radius, Y ~ 0
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(0.0, Radius, orbs);

        Assert.Equal(+Radius, orbs[3].X, precision: 2);
        Assert.Equal(0f, orbs[3].Y, precision: 2);
    }

    [Fact]
    public void Compute_AtT0_Orbs0And3_AreOpposite()
    {
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(0.0, Radius, orbs);

        // They should be at opposite ends of their axis
        Assert.InRange(orbs[0].X + orbs[3].X, -PosTol, PosTol);
        Assert.InRange(orbs[0].Y + orbs[3].Y, -PosTol, PosTol);
    }

    // ---- 4. Crossing: bright, large, centered ------------------------------

    [Fact]
    public void Compute_AtCrossing_Orb0_IsNearCenter_BrightAndLarge()
    {
        // t = 0.17 * SwapCycleSeconds = 0.17 * 12 = 2.04s
        // orb[0]: delay=0, u = Frac(2.04/12) = 0.17
        // Env(0.17): 0.10 <= 0.17 < 0.24 => Lerp(1, -1, (0.17-0.10)/0.14) = Lerp(1,-1, 0.5) = 0
        // Activity(0.17) = Window(0.17, 0.10, 0.24): mid=0.17, (0.17-0.17)/(0.17-0.10) = 0? No,
        //   mid=(0.10+0.24)/2 = 0.17, u==mid => both halves give 1.0
        // frac = -1 * 0 = 0  => X ~ 0, Y ~ 0
        double t = 0.17 * OrbLoader.SwapCycleSeconds;
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(t, Radius, orbs);

        float r = orbs[0].X * orbs[0].X + orbs[0].Y * orbs[0].Y;
        Assert.True(MathF.Sqrt(r) < 0.05f * Radius,
            $"Orb0 should be near center at crossing; got X={orbs[0].X}, Y={orbs[0].Y}");
        Assert.InRange(orbs[0].Brightness, 0.99f, 1.01f);
        Assert.InRange(orbs[0].Scale, OrbLoader.ActiveScale - 1e-3f, OrbLoader.ActiveScale + 1e-3f);
    }

    // ---- 5. Bounds over a sweep --------------------------------------------

    [Fact]
    public void Compute_BoundsHold_OverTimeSweep()
    {
        var orbs = new OrbState[OrbLoader.OrbCount];
        for (double t = 0.0; t <= 30.0; t += 0.25)
        {
            OrbLoader.Compute(t, Radius, orbs);
            for (int i = 0; i < OrbLoader.OrbCount; i++)
            {
                var o = orbs[i];
                Assert.InRange(o.Brightness, OrbLoader.RestBrightness - 1e-4f, OrbLoader.ActiveBrightness + 1e-4f);
                Assert.InRange(o.Scale,      OrbLoader.RestScale - 1e-4f,      OrbLoader.ActiveScale + 1e-4f);
                float dist = MathF.Sqrt(o.X * o.X + o.Y * o.Y);
                Assert.True(dist <= Radius + 1e-3f,
                    $"Orb {i} at t={t:F2} has dist={dist:F4} > radius={Radius} (X={o.X}, Y={o.Y})");
            }
        }
    }

    // ---- 6. Env/Activity helpers indirectly via Compute --------------------

    // Env(0) = 1.0 => orb[0] at t=0 is at -radius (already tested above)

    [Fact]
    public void Compute_Env_AtU040_OrbIsAtFullRadius_AndAtRest()
    {
        // For orb[0] (pair=0, lead, delay=0): u = Frac(t/12)
        // u = 0.40 => t = 0.40 * 12 = 4.8s
        // Env(0.40): 0.24 <= 0.40 < 0.56 => -1.0
        // frac = startSign(-1) * Env(-1) = -1 * -1 = +1 => distance == radius
        // Activity(0.40) = 0 => rest scale/brightness
        // NOTE: cluster rotates, so X != +radius in general; test axis-invariant distance instead.
        double t = 0.40 * OrbLoader.SwapCycleSeconds;
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(t, Radius, orbs);

        float dist = MathF.Sqrt(orbs[0].X * orbs[0].X + orbs[0].Y * orbs[0].Y);
        Assert.InRange(dist, Radius - PosTol, Radius + PosTol);
        Assert.InRange(orbs[0].Scale,      OrbLoader.RestScale - 1e-3f,      OrbLoader.RestScale + 1e-3f);
        Assert.InRange(orbs[0].Brightness, OrbLoader.RestBrightness - 1e-3f, OrbLoader.RestBrightness + 1e-3f);
    }

    [Fact]
    public void Compute_Env_AtU090_OrbIsAtFullRadius_AndAtRest()
    {
        // u = 0.90 => Env returns 1.0, frac = -1 * 1 = -1 => distance == radius
        // Activity(0.90) = 0 => rest scale/brightness
        // NOTE: cluster rotates, so X != -radius in general; test axis-invariant distance instead.
        double t = 0.90 * OrbLoader.SwapCycleSeconds;
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(t, Radius, orbs);

        float dist = MathF.Sqrt(orbs[0].X * orbs[0].X + orbs[0].Y * orbs[0].Y);
        Assert.InRange(dist, Radius - PosTol, Radius + PosTol);
        Assert.InRange(orbs[0].Scale,      OrbLoader.RestScale - 1e-3f,      OrbLoader.RestScale + 1e-3f);
        Assert.InRange(orbs[0].Brightness, OrbLoader.RestBrightness - 1e-3f, OrbLoader.RestBrightness + 1e-3f);
    }

    [Fact]
    public void Compute_Activity_AtU0_OrbIsAtRest()
    {
        // Activity(0) = 0 => scale=RestScale, brightness=RestBrightness
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(0.0, Radius, orbs);

        Assert.InRange(orbs[0].Scale,      OrbLoader.RestScale - 1e-3f,      OrbLoader.RestScale + 1e-3f);
        Assert.InRange(orbs[0].Brightness, OrbLoader.RestBrightness - 1e-3f, OrbLoader.RestBrightness + 1e-3f);
    }

    [Fact]
    public void Compute_Activity_AtCrossingPeak_OrbIsFullyActive()
    {
        // Activity(0.17) = 1.0 (peak of first crossing window)
        // Already verified in test 4, but confirmed here separately for clarity.
        double t = 0.17 * OrbLoader.SwapCycleSeconds;
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(t, Radius, orbs);

        Assert.InRange(orbs[0].Scale,      OrbLoader.ActiveScale - 1e-3f,      OrbLoader.ActiveScale + 1e-3f);
        Assert.InRange(orbs[0].Brightness, OrbLoader.ActiveBrightness - 1e-3f, OrbLoader.ActiveBrightness + 1e-3f);
    }

    // ---- 7. Env breakpoint continuity (indirect via Compute) ----------------

    // At each phase boundary (u = OutStart=0.10, OutEnd=0.24, BackStart=0.56, BackEnd=0.70)
    // Env returns exactly ±1, so |frac| = 1 and orb[0] sits exactly at the cluster radius.
    // Activity is 0 at these endpoints, so the orb is also at rest scale/brightness.
    [Theory]
    [InlineData(0.10)]  // home hold ends — Env → +1.0
    [InlineData(0.24)]  // ramp-out ends  — Env → -1.0
    [InlineData(0.56)]  // far hold ends  — Env → -1.0
    [InlineData(0.70)]  // ramp-back ends — Env → +1.0
    public void Compute_AtBreakpointU_Orb0_IsAtFullRadius_AndAtRest(double u)
    {
        // orb[0]: pair=0, lead, delay=0 => t = u * SwapCycleSeconds maps u directly
        double t = u * OrbLoader.SwapCycleSeconds;
        var orbs = new OrbState[OrbLoader.OrbCount];
        OrbLoader.Compute(t, Radius, orbs);

        float dist = MathF.Sqrt(orbs[0].X * orbs[0].X + orbs[0].Y * orbs[0].Y);
        Assert.InRange(dist, Radius - PosTol, Radius + PosTol);
        Assert.InRange(orbs[0].Scale,      OrbLoader.RestScale - 1e-3f,      OrbLoader.RestScale + 1e-3f);
        Assert.InRange(orbs[0].Brightness, OrbLoader.RestBrightness - 1e-3f, OrbLoader.RestBrightness + 1e-3f);
    }

    // ---- 8. Larger span is fine (extra slots untouched) --------------------

    [Fact]
    public void Compute_LargerSpan_WritesFirstSixSlots()
    {
        var orbs = new OrbState[OrbLoader.OrbCount + 4];
        OrbLoader.Compute(1.0, Radius, orbs);
        // First 6 slots should have valid non-default data
        // Default OrbState is 0,0,0,0 — scale should be >= RestScale > 0
        for (int i = 0; i < OrbLoader.OrbCount; i++)
            Assert.True(orbs[i].Scale >= OrbLoader.RestScale - 1e-3f);
    }
}
