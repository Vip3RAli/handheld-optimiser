using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// The full screen game library. It stays open behind whatever game it starts, so the home button and
/// quitting a game both land back here, but it gives its memory back and ignores the controller while it
/// is not in front.
/// </summary>
public partial class LibraryWindow : Window, ILibraryHost
{
    // A new scan on return picks up games installed meanwhile, without rescanning on every alt-tab.
    private static readonly TimeSpan RescanAfter = TimeSpan.FromMinutes(2);

    private readonly GamepadInput _gamepad;
    private readonly DispatcherTimer _clock;

    // Where the player is and what has the input: the page, the open Not installed card, the menu, its
    // text box or the search box.
    private readonly LibraryNavigation _navigation = new(Program.Log);

    // The games, the tab and the tiles on it, the focused game and the play times, which every part reads.
    private readonly LibraryState _state = new();

    // The player's display choices, read again each time the library comes to the front.
    private readonly LibraryOptions _options = new();

    // Which layout the library is drawn in and at what size, on the built-in screen or a TV.
    private readonly LibraryLayoutManager _layouts;

    // The parts of the library that run on their own, given what they need as they are made.
    private readonly NoticePresenter _notices;
    private readonly BackdropPresenter _backdrop;
    private readonly MenuPresenter _menu;
    private readonly TopBarPresenter _topBar;
    private readonly SearchPresenter _search;
    private readonly TileArtwork _artwork;
    private readonly ContinuePresenter _continue;

    // The menu's lists, each run by the menu it belongs to.
    private readonly PowerMenu _power;
    private readonly OwnedGamesMenu _owned;
    private readonly AccountsMenu _accounts;
    private readonly GameActionsMenu _gameActions;
    private readonly SettingsMenu _settings;

    // The game being played, from the press that starts it to the moment it closes.
    private readonly GameSessionController _play;
    private CancellationTokenSource? _trimCts;

    // Steam installs under way, shown on their tiles in Ready to install.
    private readonly SteamInstallWatcher _steamInstalls;

    // The games the library downloads and installs itself.
    private readonly InstallQueue _installs;

    // Signing in to a store inside the library.
    private readonly SignInPresenter _signIn;

    // The Old School layout: its categories, its stacks of cards and the open Not installed card.
    private readonly OldSchoolPresenter _oldSchool;

    // The Deals row, and its settings.
    private readonly DealsPresenter _deals;

    // The games' tiles as they are laid out, and where each press goes.
    private readonly TileGrid _grid;
    private readonly LibraryNavigationCoordinator _input;

    // Hides the interface and pauses the trailer once the library has been left alone.
    private readonly IdlePresenter _idle;

    private bool _scanning;
    private bool _tilesUnbound;
    private bool _needsOnlineRetry;
    private bool _retryingOnline;

    public LibraryWindow()
    {
        InitializeComponent();

        _layouts = new LibraryLayoutManager(this, _state);
        _layouts.ScreenChanged += ApplyLayout;
        _grid = new TileGrid(Tiles, _state, _layouts);

        _notices = new NoticePresenter { Panel = (NoticePanel, NoticePanelText), InFront = () => IsActive };
        _backdrop = new BackdropPresenter(BackdropFront, BackdropBack, BackdropVideo, BackdropVideoShade, _state, _options, _navigation, () => _layouts.IsBrowsing,
            new TrailerProgressUi(TrailerDownloadPill, TrailerDownloadIcon, TrailerDownloadText, TrailerDownloadTrack, TrailerDownloadFill));
        _menu = new MenuPresenter(Menu, _navigation, _notices, () => _layouts.IsOldSchool, () => RestoreFocus());
        _search = new SearchPresenter(TopBar, _navigation, _state, _options, () => new WindowInteropHelper(this).Handle,
            ShowFound, ApplyFilter, leaving => RestoreFocus(leaving), IsTopBarButton);
        _topBar = new TopBarPresenter(TopBar, UpdateBanner, UpdateText, UpdateNowButton, DismissUpdateButton, AcceptHint,
            _options, _notices, () => _layouts.IsBrowsing, () => _search.IsOpen, _menu.Close, leaving => RestoreFocus(leaving));
        _artwork = new TileArtwork(_state, _navigation, _backdrop, () => _layouts.IsRow, () => _layouts.IsOldSchool, CardPixels);
        _continue = new ContinuePresenter(Continue, Scroller, _state, _options, () => _layouts.IsRow, () => _layouts.IsOldSchool);

        _play = new GameSessionController(this, _state, _navigation, _notices, _continue, this, ScreenOff, ScreenOn, ShowLibrary);
        _steamInstalls = new SteamInstallWatcher(_state, _notices, () => ScanAsync(), Dispatcher);

        // Games the library installs itself (GOG), one at a time, paused while a game is played in front of it.
        _installs = new InstallQueue(_state, _notices, () => ScanAsync(), () => _play.Session is { IsPaused: false } && !IsActive, Dispatcher)
        {
            GameRunning = () => _play.Session is not null,
        };
        _play.Installs = _installs;

        // The downloads in the status pill and their list, so Ready to install need not be opened to see them.
        var downloads = new DownloadsPresenter(Menu, _menu, TopBar, _notices) { Queue = _installs };
        _steamInstalls.Changed += rows => downloads.Update("steam", rows);
        _installs.Changed += rows => downloads.Update("gog", rows);
        _steamInstalls.Changed += _ => ResortForDownloads();
        _installs.Changed += _ => ResortForDownloads();
        _power = new PowerMenu(Menu, _menu, _notices, this);
        _owned = new OwnedGamesMenu(Menu, _menu, _notices, _state, this);

        // Once signed in to a store, its games are asked for at once, and the library looks again.
        _signIn = new SignInPresenter(SignIn, _navigation, _notices, () => new WindowInteropHelper(this).Handle,
            () => RestoreFocus(), session =>
            {
                _ = _owned.RefreshAsync(force: true);
                _ = _topBar.ShowAccountAsync();
            });
        var accounts = _accounts = new AccountsMenu(Menu, _menu, _notices, _state, _continue, _signIn, _owned);
        accounts.SignedOut += () => _ = _topBar.ShowAccountAsync();
        accounts.AccountUpdated += () => _ = _topBar.ShowAccountAsync(forceRefresh: true);
        _gameActions = new GameActionsMenu(Menu, _menu, _notices, _state, _options, _artwork, _backdrop, _continue, this) { Installs = _installs };
        _settings = new SettingsMenu(Menu, _menu, _notices, _state, _options, _backdrop, _artwork, _topBar, _continue, HintBar, this);
        _ = new AddProgramMenu(Menu, _menu, _notices, _state, this);
        _ = new EmulatorsMenu(Menu, _menu, _notices, _state, this);
        _ = new SleepAndCleanUpMenu(Menu, _menu, _notices, this);

        // Nothing opens quick settings now, as its button and the controller's Y were taken away. Its menu is
        // kept, wired, for when they come back.
        _ = new QuickSettingsMenu(Menu, _menu, _notices);
        _oldSchool = new OldSchoolPresenter(this,
            new OldSchoolParts(Categories, Tiles, DealRow.DealTiles, ActionCards, Scroller, TilesScroller, Page, OpenCard, OpenCardBack,
                OpenCardHeading, OpenCardCount, OpenCardSearch, CloseOpenCardButton, BackHint, ScaledContent, AcceptHint, OptionsHint,
                TopBar, Menu, ConsoleSpace),
            _state, _options, _navigation, _layouts, _notices, _backdrop, _artwork, _topBar, _settings, _power, this,
            DealsShown, FocusedDealId, UpdateDeals, UpdateEmptyText);
        _deals = new DealsPresenter(DealRow, DealsDock, Page, TilesScroller, this, Scroller, AcceptHint, Menu, _menu, _notices, _state, _navigation, _layouts,
            _oldSchool, _backdrop, _play, _grid.ColumnCount, _grid.Container, _grid.Focus);
        _input = new LibraryNavigationCoordinator(_grid,
            new InputParts(Tiles, TilesScroller, Scroller, AcceptHint, TopBar, Menu),
            _navigation, _state, _options, _layouts, _menu, _search, _topBar, _continue, _deals, _oldSchool, _gameActions, _settings,
            _power, _play, _artwork, _backdrop, _signIn, this);
        _topBar.SettingsPressed += _settings.Open;

        // The API Keys list shows rows that belong to other menus, which say what each is set to as it opens.
        _settings.HomeScreenChanged += () =>
        {
            UpdateDeals();
            UpdateHeadings();
        };
        _settings.ApiKeysOpening += () =>
        {
            _owned.RefreshKey();
            _deals.RefreshSettings();
        };
        _topBar.PowerPressed += _power.Open;

        // Made before the keys are listened to below, so the key that wakes the library goes no further.
        _idle = new IdlePresenter(
            new IdleParts(this, [BannerArea, OpenCard, Scroller, DealsDock, EmptyText, HintBar, ConsoleSpace.Floor], TopBar,
                TopBar.TopBarCentre, ConsoleSpace),
            _navigation, _backdrop, _deals);
        _settings.IdleChanged += _idle.Start;

        _gamepad = new GamepadInput(Dispatcher) { Held = _idle.Input };
        _gamepad.Navigate += _input.Navigate;
        _gamepad.Pressed += _input.Press;

        HintBar.Visibility = _options.QuickActions ? Visibility.Visible : Visibility.Collapsed;
        OptionsHint.MouseLeftButtonUp += (_, _) => _input.OpenFocusedOptions();
        BackHint.MouseLeftButtonUp += (_, _) => _oldSchool.LeaveNotInstalled();
        PowerHintClassic.MouseLeftButtonUp += (_, _) => _input.OpenPower();
        PowerHintConsole.MouseLeftButtonUp += (_, _) => _input.OpenPower();
        SettingsHintClassic.MouseLeftButtonUp += (_, _) => _input.OpenSettings();
        SettingsHintConsole.MouseLeftButtonUp += (_, _) => _input.OpenSettings();

        _clock = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Background, (_, _) => _topBar.Refresh(), Dispatcher);

        // The battery and Wi-Fi wait for Loaded. The window is made before WPF's dispatcher runs, so a
        // reading started here finished on the thread pool and could not touch the top bar.
        TopBar.ClockText.Text = DateTime.Now.ToString("t");
        Loaded += (_, _) => _topBar.Refresh();

        // Closing the library also ends what was changed for a game: its profile and closed programs.
        Closed += (_, _) => EndSession();
        Closed += (_, _) => _gamepad.Stop();
        Closed += (_, _) => _clock.Stop();
        Closed += (_, _) => _idle.Stop();
        Closed += (_, _) => _continue.StopSettle();
        Closed += (_, _) => _layouts.StopWatching();
        Closed += (_, _) => _play.StopWatchingWake();
        Closed += (_, _) => _play.StopWatchingForeground();
        Closed += (_, _) => _steamInstalls.Stop();
        Closed += (_, _) => _installs.Stop();
        Closed += (_, _) => _backdrop.Clear();
        Closed += (_, _) => CancelWorkingSetTrim();
        Closed += (_, _) => System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;

        // Scan on load, not only on activation: Windows can start the home app without giving it focus.
        Loaded += (_, _) =>
        {
            if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
            {
                _needsOnlineRetry = true;
            }
        };
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        Loaded += (_, _) => _ = ScanAsync();
        Loaded += (_, _) => _ = _topBar.CheckForUpdateAsync();
        Loaded += (_, _) => _ = _topBar.ShowAccountAsync();
        Loaded += (_, _) => _ = RefreshGameSettingsAsync();
        Loaded += (_, _) => WatchScreens();
        Loaded += (_, _) => _steamInstalls.Start();
        Loaded += (_, _) => _installs.Start();
        SourceInitialized += (_, _) => _play.WatchWake();
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        PreviewKeyDown += _input.KeyDown;
    }

    /// <summary>Brings the library to the front; called when the home button starts a second instance.</summary>
    public void ShowLibrary()
    {
        _play.ForgetWake();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Maximized;
        }

        Show();
        Activate();
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        CancelWorkingSetTrim();
        _navigation.Return();

        if (_tilesUnbound && Tiles.ItemsSource is null)
        {
            Tiles.ItemsSource = _state.Tiles;
            _tilesUnbound = false;
        }

        // A notice that came while a store app was in front, once everything below has settled.
        Dispatcher.BeginInvoke(_notices.Back, System.Windows.Threading.DispatcherPriority.Background);

        // About fifteen settings are read below and in what it calls; the registry key is opened once for them.
        using var settings = LibrarySettings.ReadOnce();

        // Just woken with a game running: straight back to it. Otherwise the game is paused, with Quick Resume.
        _play.Returned();

        // Not while the screen is off: Windows can bring the library to the front as the device sleeps.
        if (!_play.DisplayOff)
        {
            _gamepad.Start();
            _idle.Start();
        }

        _options.Reload();
        HintBar.Visibility = _options.QuickActions ? Visibility.Visible : Visibility.Collapsed;

        // Changed in another session, or a screen plugged in while a game was in front.
        var layoutChanged = _layouts.LayoutChanged();
        var (continueChanged, infoChanged) = _options.ReloadContinue();
        if (continueChanged || layoutChanged)
        {
            if (infoChanged)
            {
                _continue.ForgetInfo();
            }

            ApplyLayout();
        }

        _artwork.LoadSquares();
        _oldSchool.UpdateRenderMode();
        _artwork.LoadCardArt();

        // The deals kept on disk at once, and new ones if they are old and no game is running.
        UpdateDeals();
        _ = _deals.RefreshDealsAsync(force: false);

        // Switched in the main app or another session: the strip follows on the next look at the tiles.
        if (_options.ReloadShowFilter())
        {
            ApplyFilter();
        }
        if (!_play.DisplayOff)
        {
            _clock.Start();
        }

        _topBar.Refresh();
        _ = _topBar.ShowAccountAsync();
        _ = _topBar.CheckForUpdateAsync();

        if (DateTime.UtcNow - _state.LastScan > RescanAfter)
        {
            _ = ScanAsync();
        }
        else
        {
            RestoreFocus();
        }

        // Back from a game the library cannot follow, or in front of one TDP Engine is holding.
        _play.CheckWhileAway();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        _navigation.Leave();
        _gamepad.Stop();
        _clock.Stop();
        _idle.Stop();
        _continue.StopSettle();
        Notice = string.Empty;
        _menu.Close();

        // The open Not installed card holds a tile for every game the player owns and has not installed,
        // hundreds of them, which is about 90 MB that nothing needs behind a game. It goes back to the
        // card it grew from, and A opens it again on the game it was left on.
        if (_layouts.IsBrowsing)
        {
            // The tile with the keyboard focus is about to be taken out of the window. Left holding
            // it, WPF would hand the focus to the window itself as the tile went, which makes the
            // library the active window again, in front of the game or store that just opened.
            Keyboard.ClearFocus();
            _oldSchool.LeaveNotInstalled();
        }
        else if (_state.Filter.NotInstalled && Tiles.ItemsSource is not null)
        {
            Keyboard.ClearFocus();
            Tiles.ItemsSource = null;
            _tilesUnbound = true;
        }

        _backdrop.Clear();
        _artwork.UnloadSquares();
        _artwork.UnloadCardArt();
        _artwork.UnloadNotInstalled();
        _deals.UnloadDeals();
        foreach (var tile in _state.AllTiles)
        {
            tile.UnloadBrushes();
        }
        _oldSchool.UpdateRenderMode();

        // Trim off the UI thread after a short settle so deactivation never stalls focus switching.
        ScheduleWorkingSetTrim();
    }

    private void CancelWorkingSetTrim()
    {
        _trimCts?.Cancel();
        _trimCts?.Dispose();
        _trimCts = null;
    }

    private void ScheduleWorkingSetTrim()
    {
        CancelWorkingSetTrim();
        var cts = new CancellationTokenSource();
        _trimCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token);
                if (!token.IsCancellationRequested)
                {
                    Native.TrimWorkingSet();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    /// <param name="refreshEmulators">Look for emulators again too, which takes a moment.</param>
    private async Task ScanAsync(bool refreshEmulators = false)
    {
        if (_scanning)
        {
            return;
        }

        _scanning = true;
        if (_state.AllTiles.Count == 0)
        {
            EmptyText.Text = "Looking for your games...";
        }

        try
        {
            var previous = _state.AllTiles;
            var (tiles, stats) = await Task.Run(() =>
            {
                var games = GameCatalog.Scan(refreshEmulators);
                GameFolders.Save(games);
                return (GameTile.ForScan(games, previous), Playtime.Read(GameCatalog.LastLaunched()));
            });
            _state.LastScan = DateTime.UtcNow;

            // Rebuilding the tiles resets scrolling, so only do it when something changed. New tiles take
            // their stars and hidden marks here; kept ones already have them.
            var marksChanged = MarkTiles(tiles);
            var statsChanged = !LibraryState.SameStats(stats, _state.Stats);
            _state.Stats = stats;
            if (marksChanged || statsChanged || !tiles.Select(t => t.Game).SequenceEqual(_state.AllTiles.Select(t => t.Game)))
            {
                _state.AllTiles = tiles;
                ApplyFilter();
            }

            UpdateEmptyText();
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            // Nobody awaits a scan, so a failure would only reach the log as unobserved. The grid keeps the
            // games it had, and the next activation scans again.
            Program.Log($"The game scan failed: {ex}");
            UpdateEmptyText();
        }
        finally
        {
            _scanning = false;
        }

        RestoreFocus();
        _ = _artwork.FetchCoversAsync();
        _ = _owned.RefreshAsync(force: false);

        // Every game's achievements once a day, never while one is being played.
        if (_play.Session is null)
        {
            _ = _accounts.SyncDailyAsync();
        }
    }

    // The games downloading when the order of Ready to install was last made, to know when it has to change.
    private string _downloading = string.Empty;

    /// <summary>
    /// Puts Ready to install in order again when a download starts or ends, so the games downloading stay at
    /// the top. Only when the set changes: the progress of each comes every second or two.
    /// </summary>
    private void ResortForDownloads()
    {
        var now = string.Join(',', _state.AllTiles.Where(t => !t.IsInstalled && t.IsInstalling).Select(t => t.Game.Key).Order());
        if (now == _downloading)
        {
            return;
        }

        _downloading = now;
        if (_state.Filter.NotInstalled)
        {
            ApplyFilter();
            RestoreFocus();
        }
    }

    /// <summary>
    /// The Armoury Crate button, passed on by a second start of the launcher. Pressed while the library is
    /// in front it sends the player back, as Armoury Crate did; otherwise it brings the library forward.
    /// </summary>
    public void OnArmouryCrateButton()
    {
        _idle.Input();
        _play.OnArmouryCrateButton();
    }

    /// <summary>
    /// Takes the foreground for this window. Started by TDP Engine's service, the library does not own it,
    /// and Windows only lets it be taken right after input, so this runs as the window is first drawn.
    /// </summary>
    public void BringToFront() => _play.BringToFront();

    /// <summary>
    /// Puts everything back, for the library closing in the middle of a game. Runs once: from the window
    /// closing, and again from LibraryApp.Run's finally in case the library failed before it could close.
    /// </summary>
    internal void EndSession() => _play.EndSession();

    /// <summary>
    /// Nobody can see the library with the screen off, and on a Modern Standby device it stays running
    /// then: the controller is polled every 16 ms while it is in front, which kept the processor from
    /// resting the whole time the device was asleep. Polling and the clock stop until the screen is back.
    /// </summary>
    private void ScreenOff()
    {
        _gamepad.Stop();
        _clock.Stop();
        _idle.Stop();
        _oldSchool.DisplayOff = true;
        _oldSchool.UpdateRenderMode();
        _backdrop.Clear();
        _deals.Drift();
    }

    /// <summary>Starts again what <see cref="ScreenOff"/> stopped.</summary>
    private void ScreenOn()
    {
        _gamepad.Start();
        _clock.Start();
        _oldSchool.DisplayOff = false;
        _oldSchool.UpdateRenderMode();
        _backdrop.Reload();
        _deals.Drift();
        _idle.Start();
        _topBar.Refresh();
    }

    /// <summary>Puts the stored stars and hidden marks on the tiles.</summary>
    /// <returns>Whether any tile changed.</returns>
    private static bool MarkTiles(IEnumerable<GameTile> tiles)
    {
        var favourites = GameCatalog.Favourites();
        var hidden = GameCatalog.Hidden();
        var tags = GameTags.All();
        var changed = false;

        foreach (var tile in tiles)
        {
            var favourite = favourites.Contains(tile.Game.Key);
            var isHidden = hidden.Contains(tile.Game.Key);
            var tileTags = tags.GetValueOrDefault(tile.Game.Key) ?? [];
            changed |= tile.IsFavourite != favourite || tile.IsHidden != isHidden || !tile.Tags.SequenceEqual(tileTags);
            tile.IsFavourite = favourite;
            tile.IsHidden = isHidden;
            tile.Tags = tileTags;
        }

        return changed;
    }

    /// <summary>Fetches a newer list in the background. The menu reads whichever list is newest when it opens.</summary>
    private async Task RefreshGameSettingsAsync()
    {
        if (await GameSettingsDb.RefreshAsync())
        {
            Program.Log("Fetched a newer list of recommended game settings");
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || !_needsOnlineRetry || _retryingOnline)
        {
            return;
        }

        _retryingOnline = true;
        Dispatcher.BeginInvoke(() => _ = RetryOnlineChecksAsync());
    }

    private async Task RetryOnlineChecksAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            _needsOnlineRetry = false;
            Program.Log("Network connected: retrying online checks");
            await Task.WhenAll(
                _topBar.CheckForUpdateAsync(force: true),
                _topBar.ShowAccountAsync(forceRefresh: true),
                _deals.RefreshDealsAsync(force: true),
                _owned.RefreshAsync(force: true),
                RefreshGameSettingsAsync());
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Retrying online checks failed: {ex.Message}");
        }
        finally
        {
            _retryingOnline = false;
        }
    }

    // ----- What the parts of the library ask of the window -----

    Window ILibraryHost.Window => this;

    LibraryLayout ILibraryHost.Layout => _layouts.Layout;

    bool ILibraryHost.Docked => _layouts.Docked;

    GameSession? ILibraryHost.Session => _play.Session;

    void ILibraryHost.ShowTiles() => ApplyFilter();

    void ILibraryHost.ShowTab(TileFilter tab) => SetFilter(tab);

    void ILibraryHost.RestoreFocus(bool leavingTopBar) => RestoreFocus(leavingTopBar);

    Task ILibraryHost.ScanAsync(bool refreshEmulators) => ScanAsync(refreshEmulators);

    void ILibraryHost.Launch(GameTile tile) => _play.Launch(tile);

    void ILibraryHost.LayoutSettingsChanged()
    {
        if (_layouts.LayoutChanged())
        {
            ApplyLayout();
        }
    }

    void ILibraryHost.OldSchoolLookChanged() => _oldSchool.UpdateLook();

    void ILibraryHost.BackgroundChanged() => _oldSchool.UpdateRenderMode();

    void ILibraryHost.ResumeGame(GameSession session) => _play.ResumeGame(session);

    Task ILibraryHost.CloseGameAsync(GameSession session) => _play.CloseGameAsync(session);

    bool ILibraryHost.IsPaused(GameTile tile) => _play.IsPaused(tile);

    void ILibraryHost.RefreshAccount(bool force) => _ = _topBar.ShowAccountAsync(force);
}
