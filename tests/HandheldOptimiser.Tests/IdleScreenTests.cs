using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>When the library rests after being left alone, and what wakes it.</summary>
public class IdleScreenTests
{
    private static readonly DateTime Start = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Rests_only_once_left_alone_for_the_chosen_time()
    {
        var clock = new IdleClock();
        clock.Input(Start);

        Assert.False(clock.Tick(Start.AddSeconds(59), 60, allowed: true));
        Assert.True(clock.Tick(Start.AddSeconds(60), 60, allowed: true));
        Assert.True(clock.Resting);
        Assert.False(clock.Tick(Start.AddSeconds(90), 60, allowed: true));
    }

    [Fact]
    public void The_input_that_wakes_says_so_once()
    {
        var clock = new IdleClock();
        clock.Input(Start);
        clock.Tick(Start.AddSeconds(30), 30, allowed: true);

        Assert.True(clock.Input(Start.AddSeconds(40)));
        Assert.False(clock.Input(Start.AddSeconds(41)));
        Assert.False(clock.Resting);
    }

    [Fact]
    public void Never_rests_when_off()
    {
        var clock = new IdleClock();
        clock.Input(Start);

        Assert.False(clock.Tick(Start.AddHours(1), 0, allowed: true));
        Assert.False(clock.Resting);
    }

    [Fact]
    public void Something_over_the_page_starts_the_wait_again_and_wakes()
    {
        var clock = new IdleClock();
        clock.Input(Start);
        clock.Tick(Start.AddSeconds(100), 60, allowed: false);

        Assert.False(clock.Tick(Start.AddSeconds(130), 60, allowed: true));
        Assert.True(clock.Tick(Start.AddSeconds(160), 60, allowed: true));
        Assert.True(clock.Tick(Start.AddSeconds(161), 60, allowed: false));
        Assert.False(clock.Resting);
    }

    [Theory]
    [InlineData(1, "cdab")]
    [InlineData(3, "abcd")]
    [InlineData(-1, "abcd")]
    public void Goes_through_the_other_games_before_coming_back_to_the_picked_one(int picked, string expected) =>
        Assert.Equal(expected, string.Concat(IdleClock.After(["a", "b", "c", "d"], picked)));

    [Theory]
    [InlineData(0, "Off")]
    [InlineData(30, "30 s")]
    [InlineData(180, "3 min")]
    public void Describes_times_as_the_menu_shows_them(int seconds, string expected) =>
        Assert.Equal(expected, IdleClock.Describe(seconds));
}
