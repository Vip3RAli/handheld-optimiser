using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed partial class GameSessionController
{
    // ===== Quick Resume =====

    // Games mute or pause themselves as they lose the focus; that is let happen before they are frozen.
    private static readonly TimeSpan PauseDelay = TimeSpan.FromSeconds(1.5);

    // How long a game asked to close may take, for saving, before it is ended.
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(8);

    // How long the second press that closes a paused game, to start another, stays armed.
    private static readonly TimeSpan CloseArmedFor = TimeSpan.FromSeconds(10);

    private nint _foregroundHook;
    private bool _pausing;

    // Counts the returns to the game, so a pause that finishes after the player went back is undone.
    private int _returns;

    // The game already told why it keeps running, so that is said once a game, not on every return.
    private GameSession? _toldNotPaused;

    // Another game's tile, pressed once while a game is paused: pressed again in time, the paused game
    // is closed and this one starts.
    private (string Key, DateTime Until)? _closeArmed;

    /// <summary>Pauses the game being played, now the library is in front. Runs on every activation.</summary>
    private async void PauseOnReturn()
    {
        if (!LibrarySettings.QuickResume || _pausing || _session is not { StartedAt: not null, IsPaused: false } session)
        {
            return;
        }

        _pausing = true;
        try
        {
            await Task.Delay(PauseDelay);
            if (!_window.IsActive || !ReferenceEquals(_session, session) || !LibrarySettings.QuickResume)
            {
                return;
            }

            var returns = _returns;
            var outcome = await Task.Run(session.Pause);

            // Back in the game, or on to another, while it was being paused.
            if (outcome == PauseOutcome.Paused && (!_window.IsActive || returns != _returns || !ReferenceEquals(_session, session)))
            {
                session.Resume();
                return;
            }

            ReportPause(session, outcome);
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Pause on return failed for {session.Game.Key}: {ex.Message}");
        }
        finally
        {
            _pausing = false;
        }
    }

    private void ReportPause(GameSession session, PauseOutcome outcome)
    {
        var title = session.Game.Title;
        switch (outcome)
        {
            case PauseOutcome.Paused:
                WatchForeground();
                ShowAbout(session.Game, $"{title} is paused. Press A on it to carry on.");
                SyncTileStates();
                _continue.Update();
                break;

            case PauseOutcome.AntiCheat when !ReferenceEquals(_toldNotPaused, session):
                _toldNotPaused = session;
                ShowAbout(session.Game, $"{title} keeps running behind the library: it uses {session.AntiCheat}, and pausing it could get you flagged.");
                break;

            case PauseOutcome.Refused when !ReferenceEquals(_toldNotPaused, session):
                _toldNotPaused = session;
                ShowAbout(session.Game, $"{title} keeps running behind the library: Windows would not let it be paused.");
                break;
        }
    }

    /// <summary>Resumes the game if it is paused, for anything that brings it back or ends it.</summary>
    public void ResumeGame(GameSession session)
    {
        StopWatchingForeground();
        if (session.Resume())
        {
            SyncTileStates();
            _continue.Update();
        }
    }

    /// <summary>
    /// Back into the game being played: resumed, and its window put in front. Windows only allows that
    /// while the library is in front.
    /// </summary>
    /// <returns>False when the game has no window to go back to.</returns>
    private async Task<bool> ReturnToGameAsync(GameSession session)
    {
        _returns++;
        ResumeGame(session);

        // Looking through the running programs takes a moment, so it stays off the UI thread.
        var window = await Task.Run(session.MainWindow);
        if (window == 0 || !ReferenceEquals(_session, session) || !_window.IsActive)
        {
            return false;
        }

        return Native.SwitchTo(window, new WindowInteropHelper(_window).Handle);
    }

    /// <summary>A on the game being played: straight back into it, rather than starting it through its store again.</summary>
    private async Task BackToGameAsync(GameSession session, GameTile tile)
    {
        if (await ReturnToGameAsync(session))
        {
            Program.Log($"Back to {session.Game.Key}");
            return;
        }

        // Closing as A was pressed, or its window is hidden: started the usual way, which a running game shrugs off.
        _launchBlockedUntil = DateTime.MinValue;
        if (_window.IsActive && ReferenceEquals(_session, session))
        {
            StartGame(tile);
        }
    }

    /// <summary>
    /// A on another game while one is paused. The first press says the paused one will close; the second
    /// closes it and starts the new one.
    /// </summary>
    private void ConfirmClosePaused(GameSession paused, GameTile tile)
    {
        if (_closeArmed is not { } armed || armed.Key != tile.Game.Key || DateTime.UtcNow > armed.Until)
        {
            _closeArmed = (tile.Game.Key, DateTime.UtcNow + CloseArmedFor);
            // On the card for as long as the second press counts.
            _notices.Show($"{paused.Game.Title} is paused. Press A again to close it and start {tile.Title}. Anything not saved in it is lost.",
                tile, CloseArmedFor);
            return;
        }

        _closeArmed = null;
        _ = CloseThenStartAsync(paused, tile);
    }

    private async Task CloseThenStartAsync(GameSession paused, GameTile tile)
    {
        _launchBlockedUntil = DateTime.MaxValue;
        try
        {
            await CloseGameAsync(paused);

            // Its time is counted now. What was changed for it is put back, or carried over, as the new game starts.
            if (ReferenceEquals(_session, paused))
            {
                StopFollowing();
            }
        }
        finally
        {
            _launchBlockedUntil = DateTime.MinValue;
        }

        StartGame(tile);
    }

    /// <summary>Asks a game to close, and ends it when it does not.</summary>
    public async Task CloseGameAsync(GameSession session)
    {
        _notices.Show($"Closing {session.Game.Title}...");
        StopWatchingForeground();
        await Task.Run(() => session.Close(CloseWait));
        _notices.Show($"{session.Game.Title} closed.");
        _continue.Update();
    }

    /// <summary>Whether this is the game paused right now.</summary>
    public bool IsPaused(GameTile tile) => _session is { IsPaused: true } session && session.Game.Key == tile.Game.Key;

    // ----- Going back to a paused game some other way -----

    private void WatchForeground()
    {
        if (_foregroundHook != 0)
        {
            return;
        }

        Native.ForegroundChanged += OnForegroundChanged;
        _foregroundHook = Native.WatchForeground();
        if (_foregroundHook == 0)
        {
            Native.ForegroundChanged -= OnForegroundChanged;
            Program.Log("Could not watch for the paused game coming to the front");
        }
    }

    public void StopWatchingForeground()
    {
        if (_foregroundHook == 0)
        {
            return;
        }

        Native.StopWatchingForeground(_foregroundHook);
        Native.ForegroundChanged -= OnForegroundChanged;
        _foregroundHook = 0;
    }

    /// <summary>
    /// The paused game brought to the front some other way, as with Alt+Tab or the taskbar: resumed at
    /// once, before Windows decides it has stopped responding.
    /// </summary>
    private void OnForegroundChanged(nint window)
    {
        if (_session is not { IsPaused: true } session)
        {
            StopWatchingForeground();
            return;
        }

        if (session.IsPausedProcess(Native.WindowProcess(window)) || Native.IsGhostWindow(window))
        {
            _returns++;
            ResumeGame(session);
        }
    }

    // ===== Back to your game after sleep =====

    // Unlocking can take a while, so the game is put back if the library comes to the front within this.
    private static readonly TimeSpan ResumeWithin = TimeSpan.FromMinutes(2);

    // Windows puts the lock screen up, or the last program back in front, just after waking.
    private static readonly TimeSpan SettleAfterWake = TimeSpan.FromSeconds(2);

    private HwndSource? _hwndSource;
    private nint _displayNotification;
    private bool _displayOff;

    // When the device last woke, while it still counts as just woken. Null once the game is back in front,
    // or when the player pressed the home button to come to the library.
    private DateTime? _wokeAt;
    private bool _resuming;

    /// <summary>Whether the device woke a moment ago and the game is still to be put back in front.</summary>
    private bool JustWoke => _wokeAt is { } woke && DateTime.UtcNow - woke <= ResumeWithin;

    /// <summary>Starts listening for the device waking and the screen going off and on, once the window has a handle.</summary>
    public void WatchWake()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(OnWindowMessage);
        _displayNotification = Native.RegisterPowerSettingNotification(handle, Native.ConsoleDisplayState, 0);
    }

    public void StopWatchingWake()
    {
        _hwndSource?.RemoveHook(OnWindowMessage);
        if (_displayNotification != 0)
        {
            Native.UnregisterPowerSettingNotification(_displayNotification);
            _displayNotification = 0;
        }
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != Native.WmPowerBroadcast)
        {
            return 0;
        }

        switch ((int)wParam)
        {
            case Native.PbtApmResumeAutomatic or Native.PbtApmResumeSuspend:
                OnWake();
                break;

            case Native.PbtPowerSettingChange when lParam != 0:
                var setting = Marshal.PtrToStructure<Native.PowerBroadcastSetting>(lParam);
                if (setting.PowerSetting == Native.ConsoleDisplayState && setting.DataLength >= sizeof(uint))
                {
                    // 0 is off, 1 is on and 2 is dimmed, which is still on.
                    if (setting.Data == 0)
                    {
                        _displayOff = true;
                        OnDisplayOff();
                    }
                    else if (setting.Data == 1 && _displayOff)
                    {
                        _displayOff = false;
                        OnDisplayOn();
                        OnWake();
                    }
                }

                break;
        }

        return 0;
    }

    /// <summary>
    /// Nobody can see the library with the screen off, and on a Modern Standby device it stays running
    /// then: the controller is polled every 16 ms while it is in front, which kept the processor from
    /// resting the whole time the device was asleep. Polling and the clock stop until the screen is back.
    /// </summary>
    private void OnDisplayOff()
    {
        _session?.SetDisplayOff(true);
        _screenOff();
    }

    /// <summary>Starts again what <see cref="OnDisplayOff"/> stopped, if the library is still in front.</summary>
    private void OnDisplayOn()
    {
        _session?.SetDisplayOff(false);
        if (!_window.IsActive)
        {
            return;
        }

        _screenOn();
    }

    private async void OnWake()
    {
        if (!LibrarySettings.ResumeAfterSleep || _session is null)
        {
            return;
        }

        try
        {
            _wokeAt = DateTime.UtcNow;
            await Task.Delay(SettleAfterWake);
            await ResumeGameAsync();
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Resume after sleep failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Puts the game being played back in front, if the device has just woken and the library is in front.
    /// When the library is not in front, the game already is, or the lock screen is: this runs again
    /// when the library is next activated.
    /// </summary>
    private async Task ResumeGameAsync()
    {
        if (_wokeAt is not { } woke || DateTime.UtcNow - woke > ResumeWithin || _resuming)
        {
            return;
        }

        if (!_window.IsActive || _session is not { StartedAt: not null } session)
        {
            return;
        }

        // One go only: if the player comes back to the library after this, that is where they want to be.
        _wokeAt = null;
        _resuming = true;
        try
        {
            // Resumed first, if Quick Resume paused it.
            if (await ReturnToGameAsync(session))
            {
                Program.Log($"Back to {session.Game.Key} after waking up");
            }
        }
        finally
        {
            _resuming = false;
        }
    }

    // ===== The Armoury Crate button =====

    /// <summary>
    /// The Armoury Crate button, passed on by a second start of the launcher. Pressed while the library is
    /// in front it sends the player back, as Armoury Crate did; otherwise it brings the library forward.
    /// </summary>
    public void OnArmouryCrateButton()
    {
        CancelLaunchFocus();
        var game = _session is { StartedAt: not null } session ? session : null;
        var fullScreen = Native.IsFullScreenExperience();
        var action = ButtonPress.Decide(_window.IsActive, game is not null, fullScreen);

        // Logged so that a press that goes wrong can be told apart from one that went right.
        Program.Log($"Armoury Crate button: {action} (library in front: {_window.IsActive}, game: {game?.Game.Key ?? "none"}, Xbox mode: {fullScreen})");
        switch (action)
        {
            case ButtonAction.ShowLibrary:
                _ = ShowOverGameAsync(game);
                break;

            case ButtonAction.BackToGame:
                _ = BackToGameFromButtonAsync(game!);
                break;

            case ButtonAction.Minimise:
                _window.WindowState = WindowState.Minimized;
                break;

            case ButtonAction.Stay:
                break;
        }
    }

    /// <summary>
    /// Brings the library forward, over the game if one is running. A full screen game such as Fortnite
    /// keeps its picture on top even after the library takes the focus (seen on the Ally on 2026-10-18),
    /// so its window is minimised first, as Alt+Tab does. Going back into the game restores it.
    /// </summary>
    private async Task ShowOverGameAsync(GameSession? game)
    {
        if (game is not null)
        {
            // Looking through the running programs takes a moment, so it stays off the UI thread.
            var window = await Task.Run(game.MainWindow);
            if (window != 0)
            {
                Native.Minimise(window);
            }
            else
            {
                Program.Log($"Armoury Crate button: no window found for {game.Game.Key}, so it was not minimised");
            }
        }

        _showLibrary();
        BringToFront();
    }

    /// <summary>Back into the game, or out of the way when it has no window to go back to.</summary>
    private async Task BackToGameFromButtonAsync(GameSession session)
    {
        if (await ReturnToGameAsync(session))
        {
            Program.Log($"Back to {session.Game.Key} from the Armoury Crate button");
            return;
        }

        // In Xbox mode there is no desktop behind the library, so it stays rather than leave a blank screen.
        if (ButtonPress.WhenGameWillNotReturn(Native.IsFullScreenExperience()) == ButtonAction.Stay)
        {
            Program.Log($"Armoury Crate button: could not go back to {session.Game.Key} in Xbox mode, so the library stayed");
            return;
        }

        Program.Log($"Armoury Crate button: could not go back to {session.Game.Key} (library in front: {_window.IsActive}), so the library was minimised");
        _window.WindowState = WindowState.Minimized;
    }

    /// <summary>
    /// Takes the foreground for this window. Started by TDP Engine's service, the library does not own it,
    /// and Windows only lets it be taken right after input, so this runs as the window is first drawn.
    /// </summary>
    public void BringToFront()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        if (handle != 0)
        {
            Native.BringToFront(handle);
        }
    }
}
