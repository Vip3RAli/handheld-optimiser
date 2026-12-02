using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>When the pointer trail that keeps the pointer moving in Xbox mode is switched on.</summary>
public class PointerTrailTests
{
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, PointerTrail.Shortest, false)]
    [InlineData(true, 7, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    public void TurnsOnOnlyInXboxModeWithoutATrailOfThePlayersOwn(bool fullScreenExperience, int trails, bool expected) =>
        Assert.Equal(expected, PointerTrail.ShouldTurnOn(fullScreenExperience, trails));
}
