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
internal sealed class GameSessionController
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
        if (!_resuming && !JustWoke)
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

    /// <summary>The player asked for the library, so waking up does not send them back to their game.</summary>
    public void ForgetWake() => _wokeAt = null;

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
            ApplyProfile(tile.Game, profile, effectiveChill, effectiveChillFps);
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
        StopFollowing(wait: true);
        RestoreProfileSettings(wait: true);

        // Started before returning: the library's process ends right after this.
        ReopenClosedApps(wait: true);
    }

    private void OnSessionEnded(GameSession session)
    {
        _session = null;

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


    // ===== Per-game profiles =====

    /// <summary>
    /// Resolves the Radeon Chill override for launch: explicit per-game Chill=off or AntiLag=on wins;
    /// otherwise an explicit Chill FPS cap, explicit Chill=on, or Auto TDP's Chill pairing applies.
    /// </summary>
    public static (bool? Chill, int? ChillFps) EffectiveChillTarget(
        GameProfile profile, int autoTdpFps, bool autoTdpChillCap)
    {
        if (profile.Chill is false || profile.AntiLag is true)
        {
            return (profile.Chill, null);
        }

        if (profile.ChillFps is { } explicitFps)
        {
            return (true, explicitFps);
        }

        if (profile.Chill is true)
        {
            return (true, null);
        }

        if (autoTdpChillCap && autoTdpFps > 0)
        {
            return (true, autoTdpFps);
        }

        return (null, null);
    }

    /// <summary>The settings from before a profiled game started. Only what its profile changed is set.</summary>
    private sealed record SavedSettings(Game Game, DateTime StartedAt, PowerMode? PowerMode, int? RefreshRate, int? Brightness,
        Resolution? Resolution = null, string? CpuBoostMode = null, bool? AcBoostBursts = null, bool? FreeSync = null,
        bool ControllerModeHeld = false, bool? Rsr = null, bool? Afmf = null, bool? AntiLag = null,
        bool? Chill = null, int? ChillMin = null, int? ChillMax = null, bool? VariBright = null);

    private SavedSettings? _saved;

    /// <summary>Switches to a game's profile as it starts, keeping what it replaces.</summary>
    private void ApplyProfile(Game game, GameProfile profile, bool? effectiveChill = null, int? effectiveChillFps = null)
    {
        PowerMode? savedMode = null;
        if (profile.PowerMode is { } mode && PowerModes.Read() is { } currentMode && currentMode != mode)
        {
            if (PowerModes.Set(mode))
            {
                savedMode = currentMode;
            }
            else
            {
                Program.Log($"Could not switch to the power mode in {game.Key}'s profile");
            }
        }

        Resolution? savedResolution = null;
        int? savedRefresh = null;
        var currentResolution = profile.Resolution is not null ? Resolutions.Read()?.Current : null;
        // A new size can come with a different refresh rate, so the rate is kept to put back as well.
        var currentRefresh = profile.RefreshRate is not null || currentResolution is not null ? RefreshRates.Read()?.Current : null;

        // Change size and refresh rate in one temporary mode switch whenever both change so there is one flicker,
        // and never write temporary per-game modes to the registry in case the game or device loses power.
        var refreshApplied = false;
        if (profile.Resolution is { } size && currentResolution is not null && currentResolution != size)
        {
            int? requestedRefresh = profile.RefreshRate is { } hz && currentRefresh != hz ? hz : null;
            if (Resolutions.Set(size, requestedRefresh, persist: false) is { } sizeError)
            {
                Program.Log($"Could not switch to the resolution in {game.Key}'s profile: {sizeError}");
            }
            else
            {
                savedResolution = currentResolution;
                savedRefresh = currentRefresh;
                refreshApplied = requestedRefresh is not null;
            }
        }

        if (!refreshApplied && profile.RefreshRate is { } hertz && currentRefresh is not null && currentRefresh != hertz)
        {
            if (RefreshRates.Set(hertz, persist: false) is { } error)
            {
                Program.Log($"Could not switch to the refresh rate in {game.Key}'s profile: {error}");
            }
            else
            {
                savedRefresh ??= currentRefresh;
            }
        }

        _saved = new SavedSettings(game, DateTime.UtcNow, savedMode, savedRefresh, null, savedResolution);

        if (profile.Brightness is { } level)
        {
            _ = ApplyProfileBrightnessAsync(game, level);
        }

        if (profile.CpuBoostMode is not null || profile.AcBoostBursts is not null
            || profile.FreeSync is not null || profile.ControllerMode is not null
            || profile.Rsr is not null || profile.Afmf is not null
            || profile.AntiLag is not null || profile.VariBright is not null
            || effectiveChill is not null || effectiveChillFps is not null)
        {
            _ = ApplyProfilePowerServiceAsync(game, profile, effectiveChill, effectiveChillFps);
        }

        Program.Log($"Switched to {game.Key}'s profile");
    }

    private async Task ApplyProfileBrightnessAsync(Game game, int level)
    {
        // WMI is slow, so the reading and the change both happen off the UI thread.
        var before = await Task.Run(() => Brightness.Read() is { } now && now != level && Brightness.Set(level) ? now : (int?)null);
        if (before is null)
        {
            return;
        }

        if (_saved is { } saved && saved.Game == game)
        {
            _saved = saved with { Brightness = before };
        }
        else
        {
            // The game closed or another started while WMI ran: put the brightness back right away.
            _ = Task.Run(() => Brightness.Set(before.Value));
        }
    }

    private async Task ApplyProfilePowerServiceAsync(Game game, GameProfile profile, bool? effectiveChill, int? effectiveChillFps)
    {
        if (await AutoTdp.StatusAsync() is not { } before)
        {
            return;
        }

        string? savedBoost = null;
        if (profile.CpuBoostMode is { } boost && !string.Equals(before.CpuBoostMode, boost, StringComparison.OrdinalIgnoreCase))
        {
            if (await AutoTdp.SetCpuBoostModeAsync(boost) is { Error: null })
            {
                savedBoost = before.CpuBoostMode ?? AutoTdpProtocol.BoostOff;
            }
        }

        bool? savedAcBoost = null;
        if (profile.AcBoostBursts is { } acBoost && before.AcBoostBursts != acBoost)
        {
            if (await AutoTdp.SetAcBoostBurstsAsync(acBoost) is { Error: null })
            {
                savedAcBoost = before.AcBoostBursts;
            }
        }

        bool? savedFreeSync = null;
        if (profile.FreeSync is { } freeSync && before.FreeSync is { } currentFreeSync && currentFreeSync != freeSync)
        {
            if (await AutoTdp.SetFreeSyncAsync(freeSync) is { Error: null })
            {
                savedFreeSync = currentFreeSync;
            }
        }

        bool? savedVariBright = null;
        if (profile.VariBright is { } variBright && before.VariBright is { } currentVariBright && currentVariBright != variBright)
        {
            if (await AutoTdp.SetVariBrightAsync(variBright) is { Error: null })
            {
                savedVariBright = currentVariBright;
            }
        }

        bool? savedRsr = null;
        if (profile.Rsr is { } rsr && before.Rsr is { } currentRsr && currentRsr != rsr)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.RsrName, rsr) is { Error: null })
            {
                savedRsr = currentRsr;
            }
        }

        bool? savedAfmf = null;
        if (profile.Afmf is { } afmf && before.Afmf is { } currentAfmf && currentAfmf != afmf)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.AfmfName, afmf) is { Error: null })
            {
                savedAfmf = currentAfmf;
            }
        }

        bool? savedAntiLag = null;
        bool? savedChill = null;
        int? savedChillMin = null;
        int? savedChillMax = null;

        if (profile.AntiLag is { } antiLag && before.AntiLag is { } currentAntiLag && currentAntiLag != antiLag)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.AntiLagName, antiLag) is { Error: null })
            {
                savedAntiLag = currentAntiLag;
                if (antiLag && before.Chill is true)
                {
                    savedChill = true;
                    savedChillMin = before.ChillMin;
                    savedChillMax = before.ChillMax;
                }
            }
        }

        if (effectiveChill is { } chill)
        {
            if (chill && effectiveChillFps is { } chillFps)
            {
                var changedMin = before.ChillMin is { } curMin && curMin != chillFps;
                var changedMax = before.ChillMax is { } curMax && curMax != chillFps;
                if (changedMin)
                {
                    _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMinName, chillFps);
                    savedChillMin ??= before.ChillMin;
                }

                if (changedMax)
                {
                    _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMaxName, chillFps);
                    savedChillMax ??= before.ChillMax;
                }
            }

            if (before.Chill is { } currentChill && currentChill != chill)
            {
                if (await AutoTdp.SetRadeonAsync(RadeonState.ChillName, chill) is { Error: null })
                {
                    savedChill ??= currentChill;
                    if (chill && before.AntiLag is true)
                    {
                        savedAntiLag ??= true;
                    }
                }
            }
        }

        var heldControls = false;
        if (profile.ControllerMode is { } controls && before.Replacing && before.ControllerConnected
            && !string.Equals(before.ControllerMode, controls, StringComparison.OrdinalIgnoreCase))
        {
            if (await AutoTdp.SetControllerModeAsync(controls, temporary: true) is { Error: null })
            {
                heldControls = true;
            }
        }

        if (savedBoost is null && savedAcBoost is null && savedFreeSync is null && !heldControls
            && savedRsr is null && savedAfmf is null && savedAntiLag is null
            && savedChill is null && savedChillMin is null && savedChillMax is null && savedVariBright is null)
        {
            return;
        }

        if (_saved is { } saved && saved.Game == game)
        {
            _saved = saved with
            {
                CpuBoostMode = savedBoost,
                AcBoostBursts = savedAcBoost,
                FreeSync = savedFreeSync,
                ControllerModeHeld = heldControls,
                Rsr = savedRsr,
                Afmf = savedAfmf,
                AntiLag = savedAntiLag,
                Chill = savedChill,
                ChillMin = savedChillMin,
                ChillMax = savedChillMax,
                VariBright = savedVariBright
            };
        }
        else
        {
            await RestorePowerServiceAsync(new SavedSettings(game, DateTime.UtcNow, null, null, null, null,
                savedBoost, savedAcBoost, savedFreeSync, heldControls, savedRsr, savedAfmf, savedAntiLag,
                savedChill, savedChillMin, savedChillMax, savedVariBright));
        }
    }

    /// <summary>Puts back the settings a profiled game replaced, if any.</summary>
    private void RestoreProfileSettings(bool wait = false)
    {
        if (_saved is not { } saved)
        {
            return;
        }

        _saved = null;

        if (saved.PowerMode is { } mode)
        {
            PowerModes.Set(mode);
        }

        var refreshRestored = false;
        if (saved.Resolution is { } size)
        {
            if (Resolutions.Set(size, saved.RefreshRate, persist: false) is { } sizeError)
            {
                Program.Log($"Could not put the resolution back: {sizeError}");
            }
            else
            {
                refreshRestored = saved.RefreshRate is not null;
            }
        }

        if (!refreshRestored && saved.RefreshRate is { } hertz && RefreshRates.Set(hertz, persist: false) is { } error)
        {
            Program.Log($"Could not put the refresh rate back: {error}");
        }

        Task? brightnessRestore = null;
        if (saved.Brightness is { } level)
        {
            brightnessRestore = Task.Run(() => Brightness.Set(level));
        }

        Task? serviceRestore = null;
        if (saved.CpuBoostMode is not null || saved.AcBoostBursts is not null
            || saved.FreeSync is not null || saved.ControllerModeHeld
            || saved.Rsr is not null || saved.Afmf is not null
            || saved.AntiLag is not null || saved.Chill is not null
            || saved.ChillMin is not null || saved.ChillMax is not null
            || saved.VariBright is not null)
        {
            serviceRestore = RestorePowerServiceAsync(saved);
        }

        if (wait)
        {
            try
            {
                var pending = new[] { brightnessRestore, serviceRestore }.Where(t => t is not null).Cast<Task>().ToArray();
                if (pending.Length > 0)
                {
                    Task.WaitAll(pending, TimeSpan.FromSeconds(3));
                }
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
            }
        }

        Program.Log($"Put back the settings {saved.Game.Key}'s profile replaced");
    }

    private static async Task RestorePowerServiceAsync(SavedSettings saved)
    {
        if (saved.CpuBoostMode is { } boost)
        {
            _ = await AutoTdp.SetCpuBoostModeAsync(boost);
        }

        if (saved.AcBoostBursts is { } acBoost)
        {
            _ = await AutoTdp.SetAcBoostBurstsAsync(acBoost);
        }

        if (saved.FreeSync is { } freeSync)
        {
            _ = await AutoTdp.SetFreeSyncAsync(freeSync);
        }

        if (saved.VariBright is { } variBright)
        {
            _ = await AutoTdp.SetVariBrightAsync(variBright);
        }

        if (saved.Rsr is { } rsr)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.RsrName, rsr);
        }

        if (saved.Afmf is { } afmf)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.AfmfName, afmf);
        }

        if (saved.ChillMin is { } chillMin)
        {
            _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMinName, chillMin);
        }

        if (saved.ChillMax is { } chillMax)
        {
            _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMaxName, chillMax);
        }

        // Anti-Lag and Chill are mutually exclusive in the driver, so turn off the active one before turning the other back on.
        if (saved.Chill is false)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.ChillName, false);
        }

        if (saved.AntiLag is false)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.AntiLagName, false);
        }

        if (saved.Chill is true)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.ChillName, true);
        }

        if (saved.AntiLag is true)
        {
            _ = await AutoTdp.SetRadeonAsync(RadeonState.AntiLagName, true);
        }

        if (saved.ControllerModeHeld)
        {
            _ = await AutoTdp.ReleaseControllerModeAsync();
        }
    }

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

        return Native.SwitchTo(window);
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
