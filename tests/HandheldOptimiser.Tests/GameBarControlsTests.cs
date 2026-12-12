using HandheldOptimiser.HomeLauncher.Library;
using HandheldOptimiser.PowerService;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>
/// Game Bar is worked with the controller as a gamepad, so in Desktop mode the controller is a gamepad
/// for as long as Game Bar is open, and then back to the mode the player saved.
/// </summary>
public class GameBarControlsTests
{
    [Fact]
    public void Desktop_mode_is_held_as_a_gamepad_while_Game_Bar_is_open() =>
        Assert.Equal(AutoTdpProtocol.GamepadMode, GameBarControls.ModeWhileOpen(
            new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.DesktopMode)));

    [Fact]
    public void Gamepad_mode_is_left_as_it_is() =>
        Assert.Null(GameBarControls.ModeWhileOpen(
            new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.GamepadMode)));

    [Fact]
    public void Nothing_changes_when_Armoury_Crate_is_not_replaced() =>
        Assert.Null(GameBarControls.ModeWhileOpen(
            new AutoTdpStatus(true, Replacing: false, ControllerMode: AutoTdpProtocol.DesktopMode)));

    [Fact]
    public void Nothing_changes_when_TDP_Engine_did_not_answer() =>
        Assert.Null(GameBarControls.ModeWhileOpen(null));

    [Fact]
    public async Task OpenAsync_holds_gamepad_mode_in_desktop_mode_and_releases_after_close()
    {
        var events = new List<string>();
        var states = new Queue<bool?>([true, true, false]);

        var opened = await GameBarControls.OpenAsync(
            readStatus: () => Task.FromResult<AutoTdpStatus?>(
                new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.DesktopMode)),
            setControllerMode: (mode, temporary) =>
            {
                events.Add($"set:{mode}:{temporary}");
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            releaseControllerMode: () =>
            {
                events.Add("release");
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            openOnWidget: _ =>
            {
                events.Add("open-widget");
                return Task.FromResult(true);
            },
            pressWinG: () =>
            {
                events.Add("win-g");
                return true;
            },
            isOpen: () => states.Count > 0 ? states.Dequeue() : false,
            delay: (_, _) => Task.CompletedTask);

        Assert.True(opened);
        Assert.Equal(["set:gamepad:True", "open-widget", "release"], events);
    }

    [Fact]
    public async Task OpenAsync_releases_controller_mode_when_open_fails_or_throws()
    {
        var released = 0;

        var opened = await GameBarControls.OpenAsync(
            readStatus: () => Task.FromResult<AutoTdpStatus?>(
                new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.DesktopMode)),
            setControllerMode: (_, _) => Task.FromResult<AutoTdpStatus?>(null),
            releaseControllerMode: () =>
            {
                released++;
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            openOnWidget: _ => Task.FromResult(false),
            pressWinG: () => false,
            isOpen: () => false,
            delay: (_, _) => Task.CompletedTask);

        Assert.False(opened);
        Assert.Equal(1, released);

        await Assert.ThrowsAsync<InvalidOperationException>(() => GameBarControls.OpenAsync(
            readStatus: () => Task.FromResult<AutoTdpStatus?>(
                new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.DesktopMode)),
            setControllerMode: (_, _) => Task.FromResult<AutoTdpStatus?>(null),
            releaseControllerMode: () =>
            {
                released++;
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            openOnWidget: _ => throw new InvalidOperationException("boom"),
            pressWinG: () => false,
            isOpen: () => false,
            delay: (_, _) => Task.CompletedTask));

        Assert.Equal(2, released);
    }

    [Fact]
    public async Task OpenAsync_does_not_touch_controller_mode_when_already_gamepad()
    {
        var modeCalls = 0;

        var opened = await GameBarControls.OpenAsync(
            readStatus: () => Task.FromResult<AutoTdpStatus?>(
                new AutoTdpStatus(true, Replacing: true, ControllerMode: AutoTdpProtocol.GamepadMode)),
            setControllerMode: (_, _) =>
            {
                modeCalls++;
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            releaseControllerMode: () =>
            {
                modeCalls++;
                return Task.FromResult<AutoTdpStatus?>(null);
            },
            openOnWidget: _ => Task.FromResult(false),
            pressWinG: () => true,
            isOpen: () => false,
            delay: (_, _) => Task.CompletedTask);

        Assert.True(opened);
        Assert.Equal(0, modeCalls);
    }
}
