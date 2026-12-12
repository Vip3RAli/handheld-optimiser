using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

public class LaunchFocusTests
{
    private static readonly DateTime Start = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Waits_while_game_has_no_window()
    {
        var focus = new LaunchFocus(Start);

        var action = focus.Step(Start.AddSeconds(1), libraryInFront: true, gameWindow: 0, foregroundWindow: 100, foregroundIsGame: false);

        Assert.Equal(LaunchFocusAction.Wait, action);
        Assert.False(focus.GameReachedFront);
        Assert.False(focus.IsDone);
    }

    [Fact]
    public void Switches_to_game_when_library_remains_in_front_of_new_window()
    {
        var focus = new LaunchFocus(Start);

        var action = focus.Step(Start.AddSeconds(2), libraryInFront: true, gameWindow: 200, foregroundWindow: 100, foregroundIsGame: false);

        Assert.Equal(LaunchFocusAction.SwitchToGame, action);
        Assert.False(focus.GameReachedFront);
        Assert.False(focus.IsDone);
    }

    [Fact]
    public void Caps_switch_attempts_per_window_without_looping()
    {
        var focus = new LaunchFocus(Start);

        for (var i = 0; i < LaunchFocus.MaxAttemptsPerWindow; i++)
        {
            Assert.Equal(
                LaunchFocusAction.SwitchToGame,
                focus.Step(Start.AddSeconds(i + 1), libraryInFront: true, gameWindow: 200, foregroundWindow: 100, foregroundIsGame: false));
        }

        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(5), libraryInFront: true, gameWindow: 200, foregroundWindow: 100, foregroundIsGame: false));
        Assert.False(focus.IsDone);
    }

    [Fact]
    public void Stops_when_player_returns_to_library_after_game_reached_front()
    {
        var focus = new LaunchFocus(Start);

        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(2), libraryInFront: false, gameWindow: 0, foregroundWindow: 200, foregroundIsGame: true));
        Assert.True(focus.GameReachedFront);

        var action = focus.Step(Start.AddSeconds(5), libraryInFront: true, gameWindow: 200, foregroundWindow: 100, foregroundIsGame: false);

        Assert.Equal(LaunchFocusAction.Stop, action);
        Assert.True(focus.IsDone);
    }

    [Fact]
    public void Switches_to_new_game_window_after_splash_window_closes()
    {
        var focus = new LaunchFocus(Start);

        // Splash window H1 reaches the front, then closes and the library regains focus before H2 opens.
        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(2), libraryInFront: false, gameWindow: 0, foregroundWindow: 201, foregroundIsGame: true));
        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(4), libraryInFront: true, gameWindow: 0, foregroundWindow: 100, foregroundIsGame: false));

        // Main game window H2 opens behind the library: it has not been seen in front yet, so switch to it.
        var action = focus.Step(Start.AddSeconds(5), libraryInFront: true, gameWindow: 202, foregroundWindow: 100, foregroundIsGame: false);

        Assert.Equal(LaunchFocusAction.SwitchToGame, action);
        Assert.False(focus.IsDone);
    }

    [Fact]
    public void Stops_after_game_stays_in_front_for_settle_duration()
    {
        var focus = new LaunchFocus(Start);

        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(2), libraryInFront: false, gameWindow: 0, foregroundWindow: 200, foregroundIsGame: true));
        Assert.Equal(
            LaunchFocusAction.Wait,
            focus.Step(Start.AddSeconds(10), libraryInFront: false, gameWindow: 0, foregroundWindow: 200, foregroundIsGame: true));

        var action = focus.Step(
            Start.AddSeconds(2) + LaunchFocus.SettledInFrontFor,
            libraryInFront: false,
            gameWindow: 0,
            foregroundWindow: 200,
            foregroundIsGame: true);

        Assert.Equal(LaunchFocusAction.Stop, action);
        Assert.True(focus.IsDone);
    }

    [Fact]
    public void Stops_when_watch_window_expires()
    {
        var focus = new LaunchFocus(Start);

        var action = focus.Step(Start + LaunchFocus.MaxWatch, libraryInFront: true, gameWindow: 0, foregroundWindow: 100, foregroundIsGame: false);

        Assert.Equal(LaunchFocusAction.Stop, action);
        Assert.True(focus.IsDone);
    }

    [Fact]
    public void Cancel_stops_future_steps()
    {
        var focus = new LaunchFocus(Start);
        focus.Cancel();

        Assert.True(focus.IsDone);
        Assert.Equal(
            LaunchFocusAction.Stop,
            focus.Step(Start.AddSeconds(1), libraryInFront: true, gameWindow: 200, foregroundWindow: 100, foregroundIsGame: false));
    }

    [Fact]
    public void PickMainWindow_prefers_largest_visible_non_minimised_window()
    {
        var picked = GameSession.PickMainWindow(
        [
            (101, Visible: false, Minimised: false, Area: 1920 * 1080),
            (102, Visible: true, Minimised: true, Area: 1920 * 1080),
            (103, Visible: true, Minimised: false, Area: 400 * 300),
            (104, Visible: true, Minimised: false, Area: 1920 * 1080)
        ]);

        Assert.Equal((nint)104, picked);
    }

    [Fact]
    public void PickMainWindow_falls_back_to_minimised_window_when_none_are_visible()
    {
        var picked = GameSession.PickMainWindow(
        [
            (101, Visible: true, Minimised: true, Area: 0),
            (102, Visible: false, Minimised: false, Area: 0)
        ]);

        Assert.Equal((nint)101, picked);
    }

    [Fact]
    public void PickMainWindow_returns_zero_when_no_handles_exist()
    {
        var picked = GameSession.PickMainWindow(
        [
            (0, Visible: true, Minimised: false, Area: 1920 * 1080)
        ]);

        Assert.Equal((nint)0, picked);
    }
}
