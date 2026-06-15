using Spotlight.Core.Animation;

namespace Spotlight.Core.Tests;

public class LookingLabelTests
{
    // ---- 1. Constant values ------------------------------------------------

    [Fact]
    public void Initial_HasExpectedString()
        => Assert.Equal("Looking into it", LookingLabel.Initial);

    [Fact]
    public void Working_HasExpectedString()
        => Assert.Equal("Working", LookingLabel.Working);

    // ---- 2. ForElapsed label selection ------------------------------------

    [Theory]
    [InlineData(0.0)]        // start of loading phase
    [InlineData(1.19)]       // just before the switch threshold
    [InlineData(-3.0)]       // negative — treated as before-switch
    public void ForElapsed_BeforeThreshold_ReturnsInitial(double elapsed)
        => Assert.Equal(LookingLabel.Initial, LookingLabel.ForElapsed(elapsed));

    [Theory]
    [InlineData(1.2)]        // exactly at the threshold — inclusive
    [InlineData(5.0)]        // well past the threshold
    public void ForElapsed_AtOrAfterThreshold_ReturnsWorking(double elapsed)
        => Assert.Equal(LookingLabel.Working, LookingLabel.ForElapsed(elapsed));
}
