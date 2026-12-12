using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Playing a game from the library, from the press that starts it to the moment it closes.
///
/// The game being played is timed for its play time, held at its frame rate by TDP Engine, and switched to
/// its profile. Once it closes, its profile is undone, the programs closed for it are started again, and its
/// store's app is closed if the player asked for that.
///
/// Quick Resume: coming back to the library pauses the game, so it stops using the processor, the graphics
/// and the battery, and picking it again carries on exactly where it was. A paused game still holds its
/// memory, so only one is kept: starting another game closes it, on a second press. Games with anti-cheat
/// keep running, since pausing one could get the player thrown off. A paused game survives sleep and
/// hibernate, not a restart. Whatever brings it back to the front resumes it first.
///
/// Back to your game after sleep: when the device wakes with a game running and the library in front, the
/// game is put back in front. A Modern Standby device such as the Ally does not tell programs it is going to
/// sleep the old way; its screen turns off instead, so the screen going off and on again counts as sleep and
/// wake too.
///
/// And the Armoury Crate button, passed on by a second start of the launcher.
/// </summary>
internal sealed partial class GameSessionController
{
    // Guards against a second A press starting the game twice while its store client wakes up.
    private static readonly TimeSpan LaunchCooldown = TimeSpan.FromSeconds(5);

    private readonly Window _window;
    private readonly LibraryState _state;
    private readonly LibraryNavigation _navigation;
    private readonly NoticePresenter _notices;
    private readonly ContinuePresenter _continue;
    private readonly ILibraryHost _host;
    private readonly Action _screenOff;
    private readonly Action _screenOn;
    private readonly Action _showLibrary;

    private DateTime _launchBlockedUntil = DateTime.MinValue;

    /// <param name="screenOff">Stops what has no reason to run while the screen is off: the controller polling and the clock.</param>
    /// <param name="screenOn">Starts them again, and reads the clock and the battery.</param>
    /// <param name="showLibrary">Brings the library to the front, as the home button does.</param>
    public GameSessionController(Window window, LibraryState state, LibraryNavigation navigation, NoticePresenter notices,
        ContinuePresenter continuePresenter, ILibraryHost host, Action screenOff, Action screenOn, Action showLibrary)
    {
        _window = window;
        _state = state;
        _navigation = navigation;
        _notices = notices;
        _continue = continuePresenter;
        _host = host;
        _screenOff = screenOff;
        _screenOn = screenOn;
        _showLibrary = showLibrary;

        // Made active again, the library is at the top of the Z-order, so it is no longer lowered.
        _window.Activated += (_, _) => _libraryLowered = false;
    }

    /// <summary>Told when the active game's running or Quick Resume paused state changes.</summary>
    public event Action? SessionStateChanged;

    /// <summary>The game being played, paused or not, or null.</summary>
    public GameSession? Session => _session;

    /// <summary>Refreshes Running/Paused markers across all tiles to match the active session.</summary>
    public void SyncTileStates()
    {
        var session = _session;
        var target = session is null ? null : session.Game.Key;
        var activeState = session is null ? GameSessionState.None
            : session.IsPaused ? GameSessionState.Paused
            : GameSessionState.Running;

        var changed = false;
        foreach (var tile in _state.AllTiles)
        {
            var next = !tile.IsApp && tile.IsInstalled && tile.Game.Key == target
                ? activeState
                : GameSessionState.None;
            if (tile.SessionState != next)
            {
                tile.SessionState = next;
                changed = true;
            }
        }

        if (changed)
        {
            SessionStateChanged?.Invoke();
        }
    }

    /// <summary>The games the library installs itself, which a press on a GOG game that is not installed goes to.</summary>
    public InstallQueue? Installs { get; set; }

    /// <summary>Whether the screen is off, when the controller and the clock are left stopped.</summary>
    public bool DisplayOff => _displayOff;

    /// <summary>
    /// The library has come to the front. Just woken with a game running: straight back to it. Otherwise the
    /// game is paused, with Quick Resume.
    /// </summary>
    public void Returned()
    {
        SyncTileStates();
        _ = ResumeGameAsync();
        if (!_resuming && !JustWoke && !IsAwaitingInitialGameFocus)
        {
            PauseOnReturn();
        }
    }

    /// <summary>
    /// The rest of coming back to the front: a game the library cannot follow is over once the player has
    /// been back a while, and what TDP Engine is doing for a game it holds is said for a moment.
    /// </summary>
    public void CheckWhileAway()
    {
        CheckUnfollowedSession();
        _ = ShowAutoTdpAsync();
    }

    /// <summary>The player asked for the library, so waking up or initial launch does not send them back to their game.</summary>
    public void ForgetWake()
    {
        _wokeAt = null;
        CancelLaunchFocus();
    }

    // ===== Launching =====

    /// <summary>Starts a game, opens an app, or opens a store's page for a game that is not installed.</summary>
    public void Launch(GameTile tile)
    {
        if (DateTime.UtcNow < _launchBlockedUntil)
        {
            return;
        }

        _state.FocusedKey = tile.Game.Key;

        // An app opens beside the game, which stays as it is, paused or not. Apps never have a session,
        // so they are never paused themselves.
        if (tile.IsInstalled && !tile.IsApp && _session is { } session)
        {
            // The game being played, paused or not: back into it.
            if (session.StartedAt is not null && session.Game.Key == tile.Game.Key)
            {
                _launchBlockedUntil = DateTime.UtcNow + LaunchCooldown;
                _ = BackToGameAsync(session, tile);
                return;
            }

            // Only one game is kept paused.
            if (session.IsPaused)
            {
                ConfirmClosePaused(session, tile);
                return;
            }
        }

        StartGame(tile);
    }

    // The Epic launcher's arguments for the game about to start, asked for a moment ago. Null arguments
    // mean Epic could not be asked, and the game starts without them.
    private (string Key, string? Arguments)? _epicLaunch;
    private string? _saveBackedUpFor;

    private async Task StartEpicGameAsync(GameTile tile)
    {
        string? arguments = null;
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            arguments = await EpicLaunch.ArgumentsAsync(tile.Game, wait.Token);
        }
        catch (OperationCanceledException)
        {
            // Epic took too long: the game starts without its sign-in, as it would offline.
        }

        if (arguments is null)
        {
            Program.Log($"Starting {tile.Game.Key} without Epic's sign-in: Epic could not be asked");
        }

        _epicLaunch = (tile.Game.Key, arguments);
        StartGame(tile);
    }

    private async Task StartWithSaveGuardAsync(GameTile tile, string? storeArguments, bool epicChecked)
    {
        try
        {
            await Task.Run(() => SaveGuard.CreateSnapshot(tile.Game, skipIfUnchanged: true));
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Save Guard could not back up {tile.Game.Key}: {ex.Message}");
        }

        _saveBackedUpFor = tile.Game.Key;
        if (epicChecked || storeArguments is not null)
        {
            _epicLaunch = (tile.Game.Key, storeArguments);
        }

        StartGame(tile);
    }

    private void StartGame(GameTile tile)
    {
        _launchBlockedUntil = DateTime.UtcNow + LaunchCooldown;
        _state.FocusedKey = tile.Game.Key;
        _closeArmed = null;

        // A GOG or Epic game, signed in to its store here, is downloaded by the library itself.
        if (!tile.IsInstalled && Installs is { } installs && InstallQueue.InstallsHere(tile.Game))
        {
            installs.Add(tile.Game);
            return;
        }

        // An Epic game the library installed is started as the Epic launcher would start it, with a code
        // for the account that Epic has to be asked for first. The game starts once that is back.
        string? storeArguments = null;
        var epicChecked = false;
        if (tile.IsInstalled && EpicLaunch.Needs(tile.Game))
        {
            if (_epicLaunch is not { } ready || ready.Key != tile.Game.Key)
            {
                _notices.Show($"Launching {tile.Title}...", tile, NoticePresenter.LaunchShownFor);
                _ = StartEpicGameAsync(tile);
                return;
            }

            storeArguments = ready.Arguments;
            epicChecked = true;
            _epicLaunch = null;
        }

        // A game that is not installed opens its store's install page, with nothing else to set up.
        if (!tile.IsInstalled)
        {
            // The Epic launcher refuses the link for a game it has never looked up unless it starts afresh,
            // so it is closed first, unless a game is running that it may have started.
            if (tile.Game.Store == GameStore.Epic)
            {
                _notices.Show($"Opening Epic Games to install {tile.Title}...", tile);
                _ = EpicLauncherLog.InstallAsync(tile.Game, _notices, restart: _session is null);
                return;
            }

            var problem = GameCatalog.Launch(tile.Game);
            // A played Xbox game is installed from its Microsoft Store page, which is what opens.
            var opening = tile.Game.Store == GameStore.Xbox ? "the Microsoft Store" : Game.NameOf(tile.Game.Store);
            _notices.Show(problem ?? $"Opening {opening} to install {tile.Title}...", tile);
            if (problem is not null)
            {
                _launchBlockedUntil = DateTime.MinValue;
            }

            return;
        }

        // An app just opens. Whatever is set up for a game that is running stays as it is.
        if (tile.IsApp)
        {
            var failed = GameCatalog.Launch(tile.Game);
            _notices.Show(failed ?? $"Opening {tile.Title}...", tile);
            if (failed is not null)
            {
                _launchBlockedUntil = DateTime.MinValue;
            }

            return;
        }

        // Back up saves before launching the game so it cannot race and lock save files during snapshot.
        var backedUp = false;
        if (LibrarySettings.SaveGuard)
        {
            if (_saveBackedUpFor != tile.Game.Key)
            {
                _notices.Show($"Launching {tile.Title}...", tile, NoticePresenter.LaunchShownFor);
                _ = StartWithSaveGuardAsync(tile, storeArguments, epicChecked);
                return;
            }

            _saveBackedUpFor = null;
            backedUp = true;
        }

        // The last game's profile never carries over to the next game.
        RestoreProfileSettings();
        var onBattery = Native.IsOnBattery();
        var isDocked = Displays.IsDocked(new WindowInteropHelper(_window).Handle);
        var profile = GameProfiles.ForLaunch(tile.Game, onBattery, isDocked);
        var autoTdpFps = profile.AutoTdpFps ?? LibrarySettings.AutoTdpFps;
        var (effectiveChill, effectiveChillFps) = EffectiveChillTarget(profile, autoTdpFps, LibrarySettings.AutoTdpChillCap);
        var storeWasOpen = StoreClients.IsRunning(tile.Game.Store);

        var error = GameCatalog.Launch(tile.Game, storeArguments);
        _notices.Show(error ?? $"Launching {tile.Title}...", tile, error is null ? NoticePresenter.LaunchShownFor : null);
        if (error is not null)
        {
            _launchBlockedUntil = DateTime.MinValue;
            return;
        }

        // The last game's play time is counted up to now. Programs closed for it stay closed for this one.
        StopFollowing();

        if (!profile.IsEmpty || effectiveChill is not null || effectiveChillFps is not null)
        {
            ApplyProfile(tile.Game, profile, effectiveChill, effectiveChillFps, isDocked);
        }

        StartSession(tile.Game, storeWasOpen, profile.CloseApps ?? LibrarySettings.GameMode,
            autoTdpFps, profile.FanCurve ?? LibrarySettings.FanCurve,
            backedUp, profile.MaxWatts, profile.AutoTdpFps == 0);
    }


    // ===== The game being played =====

    // A game the library cannot follow (it has no install folder to look in) counts as closed once the
    // player is back in the library after this long.
    private static readonly TimeSpan UnfollowedGrace = TimeSpan.FromSeconds(30);

    // Stores sync saves to the cloud as a game closes, so their app is given a moment first.
    private static readonly TimeSpan StoreCloseDelay = TimeSpan.FromSeconds(20);

    private GameSession? _session;
    private bool _sessionStoreWasOpen;
    private LaunchFocus? _launchFocus;
    private CancellationTokenSource? _launchFocusCts;

    // Set while the library sits at the bottom of the Z-order because Windows would not put a starting game
    // in front of it. Until it is put back behind the game, closing the game would show whatever window is
    // next (a store's app, say) rather than the library, as it always had.
    private bool _libraryLowered;

    private bool IsAwaitingInitialGameFocus => _launchFocus is { IsDone: false, GameReachedFront: false };

    /// <summary>Stops watching for the newly launched game to take the front.</summary>
    public void CancelLaunchFocus()
    {
        if (_launchFocusCts is { } cts)
        {
            _launchFocusCts = null;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        _launchFocus?.Cancel();
        _launchFocus = null;
    }

    // The game TDP Engine is holding, or setting the fans for, or null.
    private Game? _autoTdpGame;

    // Programs closed for the game being played, to start again once it closes.
    private List<ClosedApp> _closedApps = [];

    /// <param name="autoTdpFps">The frame rate TDP Engine holds the game at, or 0 for off.</param>
    /// <param name="fanCurve">The fan curve to play with, one of <see cref="AutoTdp.FanChoices"/>.</param>
    /// <param name="maxWatts">Optional per-game TDP ceiling in watts, or null to use the library default.</param>
    /// <param name="explicitAutoTdpOff">True when the game profile explicitly turns TDP Engine off.</param>
    private void StartSession(Game game, bool storeWasOpen, bool closeApps, int autoTdpFps, string fanCurve,
        bool backedUp = false, int? maxWatts = null, bool explicitAutoTdpOff = false)
    {
        var session = new GameSession(game);
        _session = session;
        _sessionStoreWasOpen = storeWasOpen;
        SyncTileStates();

        if (LibrarySettings.SaveGuard && !backedUp)
        {
            _ = Task.Run(() => SaveGuard.CreateSnapshot(game, skipIfUnchanged: true));
        }

        var fullScreen = Native.IsFullScreenExperience();
        var shouldOptimiseWindows = LibrarySettings.WindowsGameMode switch
        {
            WindowsGameMode.Always => true,
            WindowsGameMode.XboxMode => fullScreen,
            _ => false
        };

        if (shouldOptimiseWindows)
        {
            var stopAmdRecording = LibrarySettings.StopAmdRecording;
            _ = Task.Run(() => WindowsProcessOptimiser.Optimise(stopAmdRecording));
            if (LibrarySettings.PurgeStandbyMemory)
            {
                _ = AutoTdp.PurgeStandbyMemoryAsync();
            }
        }

        if (closeApps)
        {
            _ = CloseAppsForAsync(session);
        }

        // Without a folder there is no telling when the game closes, and so when to stop.
        if ((autoTdpFps > 0 || fanCurve != AutoTdp.AllyFans) && session.CanFollow)
        {
            _autoTdpGame = game;
            _ = StartAutoTdpAsync(game, autoTdpFps, fanCurve, maxWatts);
        }
        else if (explicitAutoTdpOff && autoTdpFps == 0 && fanCurve == AutoTdp.AllyFans)
        {
            _ = AutoTdp.StopIfRunningAsync(GameSession.ProcessFolder(game));
        }

        if (session.CanFollow)
        {
            _ = FollowAsync(session);
            _ = WatchLaunchFocusAsync(session);
        }
    }

    private async Task WatchLaunchFocusAsync(GameSession session)
    {
        CancelLaunchFocus();
        var tracker = new LaunchFocus(DateTime.UtcNow);
        var cts = new CancellationTokenSource();
        _launchFocus = tracker;
        _launchFocusCts = cts;
        nint lastSwitched = 0;

        try
        {
            while (ReferenceEquals(_session, session) && !tracker.IsDone && !cts.IsCancellationRequested)
            {
                await Task.Delay(LaunchFocus.PollInterval, cts.Token);
                if (!ReferenceEquals(_session, session) || cts.IsCancellationRequested)
                {
                    break;
                }

                var libraryInFront = _window.IsActive;
                var libraryHandle = new WindowInteropHelper(_window).Handle;
                var fg = Native.ForegroundWindow();

                var fgIsGame = false;
                if (!libraryInFront && fg != 0)
                {
                    fgIsGame = fg == lastSwitched
                        || await Task.Run(() => session.OwnsProcess(Native.WindowProcess(fg)), cts.Token);
                }

                // The game made it in front, so the library goes back straight behind it.
                if (_libraryLowered && fgIsGame)
                {
                    Native.PlaceBehind(libraryHandle, fg);
                    _libraryLowered = false;
                }

                nint gameWindow = 0;
                if (libraryInFront)
                {
                    gameWindow = await Task.Run(session.MainWindow, cts.Token);
                }

                if (!ReferenceEquals(_session, session) || cts.IsCancellationRequested)
                {
                    break;
                }

                libraryInFront = _window.IsActive;
                var action = tracker.Step(DateTime.UtcNow, libraryInFront, gameWindow, fg, fgIsGame);
                if (action == LaunchFocusAction.SwitchToGame && gameWindow != 0)
                {
                    lastSwitched = gameWindow;
                    if (Native.SwitchTo(gameWindow, libraryHandle))
                    {
                        Program.Log($"Brought {session.Game.Key} to the front");
                    }
                    else
                    {
                        // Windows kept the library in front, so it steps aside for the game to be seen.
                        Native.SendToBack(libraryHandle);
                        _libraryLowered = true;
                        Program.Log($"Windows would not put {session.Game.Key} in front, so the library moved behind it");
                    }
                }
                else if (action == LaunchFocusAction.Stop)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Launch focus watch failed for {session.Game.Key}: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_launchFocusCts, cts))
            {
                _launchFocusCts = null;
            }

            if (ReferenceEquals(_launchFocus, tracker))
            {
                _launchFocus = null;
            }

            cts.Dispose();
        }
    }

    private async Task StartAutoTdpAsync(Game game, int fps, string fanCurve, int? maxWatts)
    {
        if (await AutoTdp.StartAsync(game, fps, fanCurve, maxWatts) is { } problem)
        {
            _notices.Show(problem);
            if (ReferenceEquals(_autoTdpGame, game))
            {
                _autoTdpGame = null;
            }
        }
    }

    /// <summary>Hands the power limit and fans back to Armoury Crate's operating mode, for the game closing.</summary>
    private void StopAutoTdp(bool wait = false, TimeSpan? played = null)
    {
        if (_autoTdpGame is { } game)
        {
            _autoTdpGame = null;
            var stopping = AutoTdp.StopAsync(game, played);
            if (wait)
            {
                try
                {
                    stopping.Wait(TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (!LibraryApp.IsFatal(ex))
                {
                }
            }
        }
    }

    /// <summary>What TDP Engine is doing, as the library comes back in front of a game it is holding.</summary>
    private async Task ShowAutoTdpAsync()
    {
        if (_autoTdpGame is not null && await AutoTdp.DescribeAsync() is { } line && _autoTdpGame is { } game)
        {
            ShowAbout(game, line);
        }
    }

    /// <summary>
    /// A notice about the game being played: on its tile when that is on show, and in the panel above the
    /// hints otherwise, never on the tile of another game the focus happens to be on.
    /// </summary>
    private void ShowAbout(Game game, string text) =>
        _notices.ShowAbout(text, _state.Tiles.FirstOrDefault(t => t.Game.Key == game.Key));

    private async Task CloseAppsForAsync(GameSession session)
    {
        var keep = GameSession.ProcessFolder(session.Game) is { } folder ? new[] { folder } : [];

        // Each program is given a few seconds to close, so this stays off the UI thread.
        var closed = await Task.Run(() => BackgroundApps.CloseChosen(keep));

        // A program closed twice, for this game and the one before, is started again once.
        _closedApps.AddRange(closed.Where(c => !_closedApps.Any(a => a.Name == c.Name)));

        // Only reopen apps if no game is currently active (don't reopen on top of a newly launched game).
        if (_session is null)
        {
            ReopenClosedApps();
        }
    }

    private async Task FollowAsync(GameSession session)
    {
        await session.FollowAsync();

        // Replaced by another game, whose start already counted this one's time.
        if (ReferenceEquals(_session, session))
        {
            OnSessionEnded(session);
        }
    }

    /// <summary>Stops following the current game, counting its time so far, for a new game starting.</summary>
    private void StopFollowing(bool wait = false)
    {
        CancelLaunchFocus();
        if (_session is not { } session)
        {
            return;
        }

        _session = null;
        ResumeGame(session);
        session.Stop();
        RecordPlaytime(session);
        StopAutoTdp(wait, session.Played);
        SyncTileStates();
    }

    // Set once EndSession has run, so the window closing and LibraryApp's finally do not both do it.
    private bool _sessionEnded;

    /// <summary>
    /// Puts everything back, for the library closing in the middle of a game. Runs once: from the window
    /// closing, and again from LibraryApp.Run's finally in case the library failed before it could close.
    /// </summary>
    public void EndSession()
    {
        if (_sessionEnded)
        {
            return;
        }

        _sessionEnded = true;
        CancelLaunchFocus();
        StopFollowing(wait: true);
        RestoreProfileSettings(wait: true);

        // Started before returning: the library's process ends right after this.
        ReopenClosedApps(wait: true);
    }

    private void OnSessionEnded(GameSession session)
    {
        CancelLaunchFocus();
        _session = null;

        // Still at the bottom from the game's start, so nothing would bring the library back by itself.
        if (_libraryLowered)
        {
            _libraryLowered = false;
            if (!_window.IsActive)
            {
                BringToFront();
            }
        }

        // Ended while paused, from Task Manager say: lets go of its processes.
        ResumeGame(session);
        RecordPlaytime(session);
        StopAutoTdp(played: session.Played);
        RestoreProfileSettings();
        ReopenClosedApps();
        SyncTileStates();
        if (LibrarySettings.SaveGuard)
        {
            _ = Task.Run(() => SaveGuard.CreateSnapshot(session.Game));
        }

        _ = Achievements.SyncGameAsync(session.Game);
        _ = CloseStoreAppLaterAsync(session.Game.Store, _sessionStoreWasOpen);

        if (session.Played >= TimeSpan.FromMinutes(1))
        {
            _notices.Show($"Played {session.Game.Title} for {PlayStats.Duration(session.Played)}.");
        }

        _ = RefreshStatsAsync();
    }

    /// <summary>Reads the play times again after a game, which may move it in the grid.</summary>
    private async Task RefreshStatsAsync()
    {
        // Steam rewrites its file, several hundred KB on a big library, as a game closes.
        var stats = await Task.Run(() => Playtime.Read(GameCatalog.LastLaunched()));
        if (LibraryState.SameStats(stats, _state.Stats))
        {
            return;
        }

        _state.Stats = stats;

        // Rebuilding the grid under an open menu would lose its place, so that waits for the next scan.
        if (!_navigation.MenuOpen)
        {
            _host.ShowTiles();
            _host.RestoreFocus();
        }
    }

    /// <summary>For a game with no folder to follow it by: over once the player has been back a little while.</summary>
    private void CheckUnfollowedSession()
    {
        if (_session is { CanFollow: false } session && DateTime.UtcNow - session.LaunchedAt > UnfollowedGrace)
        {
            OnSessionEnded(session);
        }
    }

    private static void RecordPlaytime(GameSession session)
    {
        var played = session.Played;
        if (played > TimeSpan.Zero)
        {
            Playtime.Add(session.Game, played);
            Program.Log($"{session.Game.Key} played for {played:hh\\:mm\\:ss}");
        }
    }

    private void ReopenClosedApps(bool wait = false)
    {
        if (_closedApps.Count == 0)
        {
            return;
        }

        var closed = _closedApps;
        _closedApps = [];
        if (!LibrarySettings.ReopenApps)
        {
            return;
        }

        if (wait)
        {
            BackgroundApps.Reopen(closed);
        }
        else
        {
            _ = Task.Run(() => BackgroundApps.Reopen(closed));
        }
    }

    private async Task CloseStoreAppLaterAsync(GameStore store, bool wasOpen)
    {
        var closing = LibrarySettings.StoreClosing;
        if (closing == StoreClosing.Off || (closing == StoreClosing.OpenedByGame && wasOpen) || StoreClients.For(store) is null)
        {
            return;
        }

        await Task.Delay(StoreCloseDelay);

        // Another of its games started meanwhile, which still needs it.
        if (_session?.Game.Store == store)
        {
            return;
        }

        await Task.Run(() => StoreClients.Close(store));
    }


}
