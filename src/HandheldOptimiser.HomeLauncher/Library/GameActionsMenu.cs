using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// A game's quick actions, from X or a press and hold on its tile: install it, star it, its profile and its
/// optimised settings, its launch arguments, folder and properties, the title its artwork is looked up by,
/// closing it while it runs, and hiding it. A program the player added can also move between the games and
/// Apps, or leave the library.
/// </summary>
internal sealed class GameActionsMenu
{
    // Two wordings on purpose. Don't change leaves Windows as it is, while Use default falls back to the
    // library's own setting for TDP Engine and the fan curve.
    private const string Unchanged = "Don't change";
    private const string UseDefault = "Use default";

    private static readonly int[] ProfileBrightnessLevels = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];

    private readonly MenuView _view;
    private readonly MenuPresenter _menu;
    private readonly NoticePresenter _notices;
    private readonly LibraryState _state;
    private readonly LibraryOptions _options;
    private readonly TileArtwork _artwork;
    private readonly BackdropPresenter _backdrop;
    private readonly ContinuePresenter _continue;
    private readonly ILibraryHost _host;

    // The exe or folder whose properties the open game's menu shows, when it has found one.
    private string? _propertiesOf;

    // The profile open in the menu, and the resolutions and refresh rates its screen offers.
    private GameProfile _profile = GameProfile.None;
    private ProfileSlot _profileSlot = ProfileSlot.Default;
    private IReadOnlyList<int> _profileRates = [];
    private IReadOnlyList<Resolution> _profileSizes = [];

    // The optimised settings open in the menu.
    private GameRecommendation? _recommendation;

    // Achievements browser state: current filter, active rows, and cancellation for lazy icon loads.
    private AchievementFilter _achievementFilter = AchievementFilter.All;
    private List<AchievementRowModel> _achievementRows = [];
    private CancellationTokenSource? _achievementIconsCts;
    private bool _syncingAchievements;
    private readonly HashSet<string> _autoRefreshedIcons = new(StringComparer.OrdinalIgnoreCase);

    public GameActionsMenu(MenuView view, MenuPresenter menu, NoticePresenter notices, LibraryState state, LibraryOptions options,
        TileArtwork artwork, BackdropPresenter backdrop, ContinuePresenter continuePresenter, ILibraryHost host)
    {
        _view = view;
        _menu = menu;
        _notices = notices;
        _state = state;
        _options = options;
        _artwork = artwork;
        _backdrop = backdrop;
        _continue = continuePresenter;
        _host = host;

        view.InstallItem.Click += (_, _) => Install();
        view.FavouriteItem.Click += (_, _) => ToggleFavourite();
        view.TagsItem.Click += (_, _) => OpenTags();
        view.AddCustomTagItem.Click += (_, _) => EditCustomTag();
        view.TagsBackItem.Click += (_, _) => menu.Back();
        view.ProfileItem.Click += (_, _) => OpenProfile();
        view.RecommendedItem.Click += (_, _) => OpenRecommended();
        view.AchievementsItem.Click += (_, _) => OpenAchievements();
        view.AchievementsFilterItem.Click += (_, _) => StepAchievementsFilter(1);
        view.AchievementsSyncItem.Click += (_, _) => _ = SyncGameAchievementsAsync(quiet: false);
        view.AchievementsBackItem.Click += (_, _) => menu.Back();
        view.AchievementsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => LoadVisibleAchievementIcons()));
        view.AchievementsList.SelectionChanged += (_, _) => LoadVisibleAchievementIcons();
        menu.LeavingAchievements += ClearAchievementsBrowser;
        view.SaveSnapshotsItem.Click += (_, _) => OpenSaveSnapshots();
        view.BackupSaveNowItem.Click += (_, _) => BackupSaveNow();
        view.SaveFolderSettingItem.Click += (_, _) => EditSaveFolder();
        view.BrowseSaveFolderItem.Click += (_, _) => BrowseSaveFolder();
        view.SaveSnapshotsBackItem.Click += (_, _) => menu.Back();
        view.MoveItem.Click += (_, _) => ToggleApp();
        view.ArgumentsItem.Click += (_, _) => EditArguments();
        view.FolderItem.Click += (_, _) => OpenFolder();
        view.PropertiesItem.Click += (_, _) => ShowProperties();
        view.ArtworkItem.Click += (_, _) => EditArtworkTitle();
        view.WallpaperItem.Click += (_, _) => _ = NextWallpaperAsync();
        view.CloseGameItem.Click += (_, _) => CloseGame();
        view.CloseGameItem.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_menu.Armed, view.CloseGameItem))
            {
                _menu.Armed = null;
                if (_menu.Tile is { } tile)
                {
                    RefreshCloseGame(tile);
                }
            }
        };
        view.HideItem.Click += (_, _) => ToggleHidden();
        view.HideItem.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_menu.Armed, view.HideItem))
            {
                _menu.Armed = null;
                view.HideItem.Tag = null;
            }
        };

        view.ProfileSlotSetting.Click += (_, _) => StepProfile(view.ProfileSlotSetting, 1);
        view.ProfilePowerSetting.Click += (_, _) => StepProfile(view.ProfilePowerSetting, 1);
        view.ProfileResolutionSetting.Click += (_, _) => StepProfile(view.ProfileResolutionSetting, 1);
        view.ProfileRefreshSetting.Click += (_, _) => StepProfile(view.ProfileRefreshSetting, 1);
        view.ProfileBrightnessSetting.Click += (_, _) => StepProfile(view.ProfileBrightnessSetting, 1);
        view.ProfileAppsSetting.Click += (_, _) => StepProfile(view.ProfileAppsSetting, 1);
        view.ProfileAutoTdpSetting.Click += (_, _) => StepProfile(view.ProfileAutoTdpSetting, 1);
        view.ProfileWattsSetting.Click += (_, _) => StepProfile(view.ProfileWattsSetting, 1);
        view.ProfileFanSetting.Click += (_, _) => StepProfile(view.ProfileFanSetting, 1);
        view.ProfileBoostSetting.Click += (_, _) => StepProfile(view.ProfileBoostSetting, 1);
        view.ProfileAcBoostSetting.Click += (_, _) => StepProfile(view.ProfileAcBoostSetting, 1);
        view.ProfileFreeSyncSetting.Click += (_, _) => StepProfile(view.ProfileFreeSyncSetting, 1);
        view.ProfileVariBrightSetting.Click += (_, _) => StepProfile(view.ProfileVariBrightSetting, 1);
        view.ProfileRsrSetting.Click += (_, _) => StepProfile(view.ProfileRsrSetting, 1);
        view.ProfileAfmfSetting.Click += (_, _) => StepProfile(view.ProfileAfmfSetting, 1);
        view.ProfileAntiLagSetting.Click += (_, _) => StepProfile(view.ProfileAntiLagSetting, 1);
        view.ProfileChillSetting.Click += (_, _) => StepProfile(view.ProfileChillSetting, 1);
        view.ProfileControlsSetting.Click += (_, _) => StepProfile(view.ProfileControlsSetting, 1);
        view.ProfileExportItem.Click += (_, _) => ExportPreset();
        view.ProfileImportItem.Click += (_, _) => ImportPreset();
        view.ProfileSettingsBackItem.Click += (_, _) => menu.Back();
        view.RecommendedApplyItem.Click += (_, _) => ApplyRecommended();
        view.RecommendedBackItem.Click += (_, _) => menu.Back();

        // A game's profile and its optimised settings go back to its quick actions, on the row that opened them.
        menu.SetBack(view.ProfileItems, () => BackToGame(view.ProfileItem));
        menu.SetBack(view.RecommendedItems, () => BackToGame(view.RecommendedItem));
        menu.SetBack(view.TagsItems, () => BackToGame(view.TagsItem));
        menu.SetBack(view.AchievementsItems, () => BackToGame(view.AchievementsItem));
        menu.SetBack(view.SaveSnapshotsItems, () => BackToGame(view.SaveSnapshotsItem));
        menu.AddStepper(StepProfile);
        menu.AddStepper(StepAchievementsRow);
    }

    /// <summary>The library's own installs, whose rows (pause, cancel, update, check files, uninstall) a game's menu shows.</summary>
    public InstallQueue? Installs { get; init; }

    public void Open(GameTile tile)
    {
        if (!_menu.Open(_view.GameItems, tile.Title, Subtitle(tile), tile))
        {
            return;
        }

        _state.FocusedKey = tile.Game.Key;
        Refresh(tile);
    }

    private async Task NextWallpaperAsync()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _view.WallpaperItem.Tag = "Looking...";
        var set = await Task.Run(() => Wallpapers.NextAsync(tile.Game));
        if (ReferenceEquals(_menu.Tile, tile))
        {
            _view.WallpaperItem.Tag = Wallpapers.Describe(tile.Game);
        }

        if (set is null)
        {
            _notices.Show($"No full screen wallpaper was found for {tile.Title}.");
        }
        else if (_options.Background == BackgroundKind.Artwork)
        {
            _backdrop.Reload();
        }
        else
        {
            _notices.Show($"Wallpaper: {Wallpapers.Describe(set)}. It shows while the library rests.");
        }
    }

    private bool BackToGame(Button opener)
    {
        if (_menu.Tile is not { } tile)
        {
            return false;
        }

        Refresh(tile);
        _menu.Show(_view.GameItems, null, Subtitle(tile), opener);
        return true;
    }

    /// <summary>The store, and how long the game has been played: "Steam   12 h 5 min played, last played today".</summary>
    private string Subtitle(GameTile tile) =>
        _host.IsPaused(tile) ? $"{tile.StoreName}   Paused where you left off"
        : tile.IsApp ? _state.StatsOf(tile).LastPlayed is { } opened
                ? $"App   Last opened {PlayStats.Ago(DateTimeOffset.UtcNow - opened)}"
                : "App"
        : _state.StatsOf(tile).Describe(DateTimeOffset.UtcNow) is { } played
            ? $"{tile.StoreName}{AlsoOn(tile)}   {played}"
            : tile.IsInstalled ? $"{tile.StoreName}   Not played yet"
            : $"{tile.StoreName}   Not installed";

    /// <summary>The other stores the game is on, when it shares its tile with them: " and Steam".</summary>
    private static string AlsoOn(GameTile tile) =>
        tile.OtherCopies.Count == 0 ? "" : " and " + string.Join(" and ", tile.OtherCopies.Select(c => c.StoreName));

    /// <summary>What each quick action will do for this game, on the rows' detail lines.</summary>
    private void Refresh(GameTile tile)
    {
        var view = _view;
        var game = tile.Game;

        // A game that is not installed can only be installed or hidden.
        var installed = tile.IsInstalled;
        view.InstallItem.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;

        // A download the library is doing for this game, or a game it installed: pause, cancel, update,
        // check files and uninstall, under Install.
        _menu.ClearRows(view.GameItems);
        var downloading = false;
        foreach (var (label, value, press) in Installs?.ActionsFor(tile) ?? [])
        {
            // Cancel and Uninstall want a second press; the menu stays open for it and closes once done.
            _menu.AddRow(view.GameItems, view.FavouriteItem, label, value, () =>
            {
                if (press())
                {
                    _menu.Close();
                }
            });
            downloading |= label is "Pause download" or "Carry on downloading";
        }

        if (downloading)
        {
            view.InstallItem.Visibility = Visibility.Collapsed;
        }

        // The same game from another store, which shares this tile (SameGame).
        foreach (var copy in tile.OtherCopies)
        {
            _menu.AddRow(view.GameItems, view.FavouriteItem, $"Play from {copy.StoreName}", null, () =>
            {
                _menu.Close();
                _host.Launch(copy);
            });
        }
        foreach (var row in new[] { view.ProfileItem, view.ArgumentsItem, view.FolderItem, view.PropertiesItem })
        {
            row.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        }

        view.FavouriteItem.Visibility = tile.IsApp ? Visibility.Collapsed : Visibility.Visible;
        view.FavouriteItem.Content = tile.IsFavourite ? "Remove from favourites" : "Add to favourites";

        view.TagsItem.Visibility = !tile.IsApp ? Visibility.Visible : Visibility.Collapsed;
        view.TagsItem.Tag = tile.Tags.Count > 0 ? string.Join(", ", tile.Tags) : "None";

        // Profiles only change things for games.
        view.ProfileItem.Visibility = installed && !tile.IsApp ? Visibility.Visible : Visibility.Collapsed;
        view.ProfileItem.Tag = ProfileSummaryTag(game);

        var recommendation = installed && !tile.IsApp ? GameSettingsDb.Current.For(game) : null;
        view.RecommendedItem.Visibility = recommendation is null ? Visibility.Collapsed : Visibility.Visible;
        view.RecommendedItem.Tag = recommendation?.Target;

        // Wallpapers show as the artwork background, and behind a resting library once a trailer pauses.
        view.WallpaperItem.Visibility = installed && !tile.IsApp
            && _options.Background is BackgroundKind.Artwork or BackgroundKind.Trailer
                ? Visibility.Visible
                : Visibility.Collapsed;
        view.WallpaperItem.Tag = Wallpapers.Describe(game);

        view.AchievementsItem.Visibility = installed && !tile.IsApp ? Visibility.Visible : Visibility.Collapsed;
        view.AchievementsItem.Tag = installed && !tile.IsApp && Achievements.For(game) is { } ach ? ach.Describe() : null;

        view.SaveSnapshotsItem.Visibility = installed && !tile.IsApp ? Visibility.Visible : Visibility.Collapsed;
        var snapshots = installed && !tile.IsApp ? SaveGuard.SnapshotsFor(game) : [];
        view.SaveSnapshotsItem.Tag = snapshots.Count > 0 ? $"{snapshots.Count} saved" : "None";

        RefreshCloseGame(tile);

        var added = AddedPrograms.IsAdded(game);
        view.MoveItem.Visibility = added ? Visibility.Visible : Visibility.Collapsed;
        view.MoveItem.Content = tile.IsApp ? "Move to Games" : "Move to Apps";
        view.HideItem.Content = added ? "Remove from library" : tile.IsHidden ? "Show in library" : "Hide from library";
        view.HideItem.Tag = null;

        var takesArguments = GameCatalog.SupportsCustomArguments(game);
        view.ArgumentsItem.IsEnabled = takesArguments;
        view.ArgumentsItem.Tag = !takesArguments ? "Not available"
            : GameCatalog.CustomArguments(game) is { Length: > 0 } arguments ? arguments
            : "None";

        var folder = game.InstallDirectory is { } dir && Directory.Exists(dir) ? dir : null;
        view.FolderItem.IsEnabled = folder is not null;
        view.FolderItem.Tag = folder is null ? "Not found" : null;

        // Steam does not record which exe is the game, so its games show the folder's properties.
        var exe = game.ExecutablePath is { } path && File.Exists(path) ? path : null;
        view.PropertiesItem.IsEnabled = (exe ?? folder) is not null;
        view.PropertiesItem.Content = exe is null && folder is not null ? "Install folder properties" : "Executable properties";
        view.PropertiesItem.Tag = (exe ?? folder) is null ? "Not found" : null;
        _propertiesOf = exe ?? folder;

        var canLookUp = Artwork.HasApiKey;
        // Wherever SteamGridDB's answer is on show: behind the library, on an Old School card, and on
        // every tile of an app, whose name is all there is to look it up by.
        view.ArtworkItem.Visibility = _options.Background is BackgroundKind.Artwork or BackgroundKind.AnimatedArtwork or BackgroundKind.Trailer
            || _host.Layout == LibraryLayout.OldSchool || tile.IsApp
            ? Visibility.Visible : Visibility.Collapsed;
        view.ArtworkItem.IsEnabled = canLookUp;
        view.ArtworkItem.Tag = !canLookUp ? "Needs a SteamGridDB key" : Artwork.SearchTitle(game);
    }

    private void Install()
    {
        if (_menu.Tile is { } tile)
        {
            _menu.Close();
            _host.Launch(tile);
        }
    }

    // ----- Favourites, hiding, and the programs the player added -----

    private void ToggleFavourite()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var favourite = !tile.IsFavourite;
        _menu.Close();

        if (!GameCatalog.SetFavourite(tile.Game, favourite))
        {
            _notices.Show($"{tile.Title} could not be saved as a favourite.");
            return;
        }

        tile.IsFavourite = favourite;
        _host.ShowTiles();
        _host.RestoreFocus();
        _notices.Show(favourite ? $"{tile.Title} added to favourites." : $"{tile.Title} removed from favourites.");
    }

    /// <summary>
    /// Moves a program the player added between the games and Apps, and goes to the tab it is on now so
    /// it stays in view.
    /// </summary>
    private void ToggleApp()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var app = !tile.IsApp;
        _menu.Close();

        if (AddedPrograms.SetApp(tile.Game, app) is not { } moved)
        {
            _notices.Show($"{tile.Title} could not be moved.");
            return;
        }

        var replacement = GameTile.Create(moved);
        replacement.IsFavourite = tile.IsFavourite;
        replacement.IsHidden = tile.IsHidden;
        _state.Replace(tile, replacement);

        _state.SwitchFilter(app ? TileFilter.AppsTab : TileFilter.All);
        _state.FocusedKey = moved.Key;
        _host.ShowTiles();
        _host.RestoreFocus();
        _notices.Show(app ? $"{tile.Title} moved to Apps." : $"{tile.Title} moved to Games.");
    }

    /// <summary>Hides or shows a game, or takes a program the player added off the library altogether.</summary>
    private void ToggleHidden()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var isAdded = AddedPrograms.IsAdded(tile.Game);
        if (isAdded && !ReferenceEquals(_menu.Armed, _view.HideItem))
        {
            _menu.Armed = _view.HideItem;
            _view.HideItem.Tag = "Press again to remove";
            return;
        }

        _menu.Armed = null;

        // The focus moves on to the next game rather than jumping back to the first.
        var leaving = isAdded || (!tile.IsHidden && !_options.ShowHidden);
        if (leaving && _state.Tiles.IndexOf(tile) is var index and >= 0)
        {
            var next = index + 1 < _state.Tiles.Count ? index + 1 : index - 1;
            _state.FocusedKey = next >= 0 ? _state.Tiles[next].Game.Key : null;
        }

        _menu.Close();

        if (isAdded)
        {
            if (!AddedPrograms.Remove(tile.Game))
            {
                _notices.Show($"{tile.Title} could not be removed.");
                return;
            }

            _state.Remove(tile);
            _host.ShowTiles();
            _host.RestoreFocus();
            _notices.Show($"{tile.Title} removed from the library.");
            return;
        }

        var hidden = !tile.IsHidden;
        if (!GameCatalog.SetHidden(tile.Game, hidden))
        {
            _notices.Show($"{tile.Title} could not be {(hidden ? "hidden" : "shown")}.");
            return;
        }

        tile.IsHidden = hidden;
        _host.ShowTiles();
        _host.RestoreFocus();
        _notices.Show(!hidden ? $"{tile.Title} is back in the library."
            : _options.ShowHidden ? $"{tile.Title} is hidden. It shows faded while Show hidden games is on."
            : $"{tile.Title} is hidden. Turn on Show hidden games to bring it back. It is under Home Screen, in Settings.");
    }

    // ----- Typed settings: launch arguments and the artwork title -----

    private void EditArguments()
    {
        if (_menu.Tile is { } tile)
        {
            _menu.BeginEdit("Launch arguments", "Added to the end of the command that starts this game.",
                GameCatalog.CustomArguments(tile.Game), text =>
                {
                    var saved = GameCatalog.SaveCustomArguments(tile.Game, text);
                    _menu.Close();

                    _notices.Show(!saved ? $"The launch arguments for {tile.Title} could not be saved."
                        : text.Length == 0 ? $"Launch arguments cleared for {tile.Title}."
                        : $"Launch arguments saved for {tile.Title}.");
                });
        }
    }

    private void EditArtworkTitle()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Artwork",
            "The name to search SteamGridDB for. Use it when the artwork is wrong or missing. Leave empty to use the game's own name.",
            Artwork.SearchTitle(tile.Game), text =>
            {
                var saved = Artwork.SaveSearchTitle(tile.Game, text);

                // Everything was looked up under the old title too.
                if (saved)
                {
                    _artwork.LookUpAgain(tile);
                }

                // Closing the menu puts focus back on the tile, which loads its background again.
                _backdrop.Forget();
                _menu.Close();

                _notices.Show(!saved ? $"The artwork title for {tile.Title} could not be saved."
                    : text.Length == 0 ? $"Looking up artwork for {tile.Title} by its own title."
                    : $"Looking up artwork for {tile.Title} as \"{text}\".");
            });
    }

    // ----- Its folder and properties -----

    private void OpenFolder()
    {
        if (_menu.Tile?.Game.InstallDirectory is not { } folder)
        {
            return;
        }

        _menu.Close();
        try
        {
            // The trailing separator makes sure a folder opens, never a same-named program beside it.
            Process.Start(new ProcessStartInfo(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar)
            {
                UseShellExecute = true
            })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Program.Log($"The install folder could not be opened: {ex.Message}");
            _notices.Show("The install folder could not be opened.");
        }
    }

    private void ShowProperties()
    {
        if (_menu.Tile is null || _propertiesOf is not { } target)
        {
            return;
        }

        _menu.Close();
        if (!Native.ShowProperties(target))
        {
            _notices.Show("The properties window could not be opened.");
        }
    }

    // ----- Close game, while it runs -----

    private void RefreshCloseGame(GameTile tile)
    {
        var running = _host.Session is { StartedAt: not null } session && session.Game.Key == tile.Game.Key;
        _view.CloseGameItem.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _view.CloseGameItem.Tag = ReferenceEquals(_menu.Armed, _view.CloseGameItem) ? "Press again to close it" : null;
    }

    private void CloseGame()
    {
        if (_menu.Tile is not { } tile || _host.Session is not { StartedAt: not null } session || session.Game.Key != tile.Game.Key)
        {
            return;
        }

        if (!ReferenceEquals(_menu.Armed, _view.CloseGameItem))
        {
            _menu.Armed = _view.CloseGameItem;
            RefreshCloseGame(tile);

            // The warning was under the row's name, and is given now, before the press that counts.
            _notices.Show("Anything not saved in the game is lost.");
            return;
        }

        _menu.Close();
        _ = _host.CloseGameAsync(session);
    }

    // ----- Its profile -----

    private static string ProfileSummaryTag(Game game)
    {
        var hasBattery = GameProfiles.For(game, ProfileSlot.Battery).HasAny;
        var hasPlugged = GameProfiles.For(game, ProfileSlot.PluggedIn).HasAny;
        if (hasBattery && hasPlugged)
        {
            return "Battery & Plugged in";
        }

        if (hasBattery)
        {
            return "Battery";
        }

        if (hasPlugged)
        {
            return "Plugged in";
        }

        return GameProfiles.For(game).HasAny ? "Set" : "Not set";
    }

    private void OpenProfile()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _profileSlot = ProfileSlot.Default;
        _profile = GameProfiles.For(tile.Game, _profileSlot);
        _profileRates = RefreshRates.Read()?.Available ?? [];
        _profileSizes = Resolutions.Read()?.Available ?? [];

        RefreshProfile();
        _menu.Show(_view.ProfileItems, null, "Applied when the game starts, undone when it closes");
    }

    private void RefreshProfile()
    {
        var view = _view;
        view.ProfileSlotSetting.Tag = _profileSlot switch
        {
            ProfileSlot.Battery => "On battery",
            ProfileSlot.PluggedIn => "Plugged in / docked",
            _ => "Always (default)"
        };

        var powerModes = PowerModes.Available;
        view.ProfilePowerSetting.IsEnabled = powerModes || _profile.PowerMode is not null;
        view.ProfilePowerSetting.Tag = _profile.PowerMode is { } mode ? PowerModes.Name(mode)
            : powerModes ? Unchanged
            : "Not available";

        view.ProfileResolutionSetting.IsEnabled = _profileSizes.Count > 1 || _profile.Resolution is not null;
        view.ProfileResolutionSetting.Tag = _profile.Resolution is { } size ? size.ToString()
            : _profileSizes.Count > 1 ? Unchanged
            : "Not available";

        view.ProfileRefreshSetting.IsEnabled = _profileRates.Count > 1 || _profile.RefreshRate is not null;
        view.ProfileRefreshSetting.Tag = _profile.RefreshRate is { } hertz ? $"{hertz} Hz"
            : _profileRates.Count > 1 ? Unchanged
            : "Not available";

        view.ProfileBrightnessSetting.Tag = _profile.Brightness is { } level ? $"{level}%" : Unchanged;

        view.ProfileAppsSetting.Tag = _profile.CloseApps switch
        {
            true => "Closed",
            false => "Left running",
            null => Unchanged
        };

        view.ProfileAutoTdpSetting.Tag = _profile.AutoTdpFps switch
        {
            null => UseDefault,
            0 => "Off",
            var fps => $"{fps} fps"
        };

        view.ProfileWattsSetting.Tag = _profile.MaxWatts is { } watts ? $"{watts} W" : UseDefault;
        view.ProfileFanSetting.Tag = _profile.FanCurve is { } fans ? AutoTdp.FanName(fans) : UseDefault;
        view.ProfileBoostSetting.Tag = _profile.CpuBoostMode is { } boost ? AutoTdp.CpuBoostName(boost) : Unchanged;
        view.ProfileAcBoostSetting.Tag = _profile.AcBoostBursts switch
        {
            true => "On",
            false => "Off",
            null => Unchanged
        };
        view.ProfileFreeSyncSetting.Tag = OnOffUnchanged(_profile.FreeSync);
        view.ProfileVariBrightSetting.Tag = OnOffUnchanged(_profile.VariBright);
        view.ProfileRsrSetting.Tag = OnOffUnchanged(_profile.Rsr);
        view.ProfileAfmfSetting.Tag = OnOffUnchanged(_profile.Afmf);
        view.ProfileAntiLagSetting.Tag = OnOffUnchanged(_profile.AntiLag);
        view.ProfileChillSetting.Tag = _profile.Chill switch
        {
            false => "Off",
            true => _profile.ChillFps is { } chillFps ? $"{chillFps} fps" : "On",
            null => Unchanged
        };
        view.ProfileControlsSetting.Tag = _profile.ControllerMode is { } controls
            ? AutoTdp.ControllerModeName(controls)
            : Unchanged;
    }

    private static string OnOffUnchanged(bool? value) => value switch
    {
        true => "On",
        false => "Off",
        null => Unchanged
    };

    /// <summary>Left and right on a profile row. Each row's choices start with Don't change.</summary>
    private bool StepProfile(Button row, int step)
    {
        var view = _view;
        if (ReferenceEquals(row, view.ProfileSlotSetting))
        {
            if (_menu.Tile is not { } currentTile)
            {
                return false;
            }

            ProfileSlot[] slots = [ProfileSlot.Default, ProfileSlot.Battery, ProfileSlot.PluggedIn];
            var index = Math.Max(0, Array.IndexOf(slots, _profileSlot));
            _profileSlot = slots[(index + step + slots.Length) % slots.Length];
            _profile = GameProfiles.For(currentTile.Game, _profileSlot);
            RefreshProfile();
            return true;
        }

        GameProfile profile;
        if (ReferenceEquals(row, view.ProfilePowerSetting))
        {
            profile = _profile with { PowerMode = SettingSteps.StepChoice(_profile.PowerMode, Enum.GetValues<PowerMode>(), step) };
        }
        else if (ReferenceEquals(row, view.ProfileResolutionSetting))
        {
            // As with refresh rates, a size saved on another screen stays one of the choices.
            var sizes = _profileSizes.ToList();
            if (_profile.Resolution is { } chosen && !sizes.Contains(chosen))
            {
                sizes.Add(chosen);
            }

            profile = _profile with { Resolution = SettingSteps.StepChoice(_profile.Resolution, sizes, step) };
        }
        else if (ReferenceEquals(row, view.ProfileRefreshSetting))
        {
            // A rate saved while another screen was in use stays one of the choices.
            var rates = _profileRates.ToList();
            if (_profile.RefreshRate is { } chosen && !rates.Contains(chosen))
            {
                rates.Add(chosen);
                rates.Sort();
            }

            profile = _profile with { RefreshRate = SettingSteps.StepChoice(_profile.RefreshRate, rates, step) };
        }
        else if (ReferenceEquals(row, view.ProfileBrightnessSetting))
        {
            profile = _profile with { Brightness = SettingSteps.StepChoice(_profile.Brightness, ProfileBrightnessLevels, step) };
        }
        else if (ReferenceEquals(row, view.ProfileAppsSetting))
        {
            profile = _profile with { CloseApps = SettingSteps.StepChoice(_profile.CloseApps, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAutoTdpSetting))
        {
            profile = _profile with { AutoTdpFps = SettingSteps.StepChoice(_profile.AutoTdpFps, [0, .. AutoTdp.FrameRates], step) };
        }
        else if (ReferenceEquals(row, view.ProfileWattsSetting))
        {
            profile = _profile with { MaxWatts = SettingSteps.StepChoice(_profile.MaxWatts, AutoTdp.MostWatts, step) };
        }
        else if (ReferenceEquals(row, view.ProfileFanSetting))
        {
            string?[] options = [null, .. AutoTdp.FanChoices];
            var index = Math.Max(0, Array.IndexOf(options, _profile.FanCurve));
            profile = _profile with { FanCurve = options[(index + step + options.Length) % options.Length] };
        }
        else if (ReferenceEquals(row, view.ProfileBoostSetting))
        {
            string?[] options = [null, .. AutoTdp.CpuBoostModes];
            var index = Math.Max(0, Array.IndexOf(options, _profile.CpuBoostMode));
            profile = _profile with { CpuBoostMode = options[(index + step + options.Length) % options.Length] };
        }
        else if (ReferenceEquals(row, view.ProfileAcBoostSetting))
        {
            profile = _profile with { AcBoostBursts = SettingSteps.StepChoice(_profile.AcBoostBursts, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileFreeSyncSetting))
        {
            profile = _profile with { FreeSync = SettingSteps.StepChoice(_profile.FreeSync, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileVariBrightSetting))
        {
            profile = _profile with { VariBright = SettingSteps.StepChoice(_profile.VariBright, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileRsrSetting))
        {
            profile = _profile with { Rsr = SettingSteps.StepChoice(_profile.Rsr, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAfmfSetting))
        {
            profile = _profile with { Afmf = SettingSteps.StepChoice(_profile.Afmf, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAntiLagSetting))
        {
            profile = _profile with { AntiLag = SettingSteps.StepChoice(_profile.AntiLag, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileChillSetting))
        {
            int? current = _profile.Chill == false ? 0 : _profile.ChillFps;
            var next = SettingSteps.StepChoice(current, [0, .. AutoTdp.FrameRates], step);
            profile = next switch
            {
                null => _profile with { Chill = null, ChillFps = null },
                0 => _profile with { Chill = false, ChillFps = null },
                var fps => _profile with { Chill = true, ChillFps = fps }
            };
        }
        else if (ReferenceEquals(row, view.ProfileControlsSetting))
        {
            string?[] options = [null, .. AutoTdp.ControllerModes];
            var index = Math.Max(0, Array.IndexOf(options, _profile.ControllerMode));
            profile = _profile with { ControllerMode = options[(index + step + options.Length) % options.Length] };
        }
        else
        {
            return false;
        }

        if (_menu.Tile is { } tile && GameProfiles.Save(tile.Game, profile, _profileSlot))
        {
            _profile = profile;
        }
        else
        {
            _notices.Show("The game profile could not be saved.");
        }

        RefreshProfile();
        return true;
    }

    // ----- Its optimised settings -----

    private void OpenRecommended()
    {
        if (_menu.Tile is not { } tile || GameSettingsDb.Current.For(tile.Game) is not { } recommendation)
        {
            return;
        }

        var view = _view;
        _recommendation = recommendation;
        view.RecommendedNote.Text = recommendation.Note ?? string.Empty;
        view.RecommendedNote.Visibility = string.IsNullOrWhiteSpace(recommendation.Note) ? Visibility.Collapsed : Visibility.Visible;

        view.RecommendedApplyItem.IsEnabled = recommendation.Device is not null;
        view.RecommendedDevice.Text = recommendation.DescribeDevice();
        RefreshRecommendedApply(tile);

        view.RecommendedList.ItemsSource = recommendation.Settings
            .Select(s => new GameSetting(s.Name, s.Value ?? string.Empty))
            .ToList();

        view.RecommendedSource.Text = recommendation.FromGuide && recommendation.Source is { Name.Length: > 0 } named
            ? $"Source: {named.Name}"
            : "A first try, not from a guide";

        _menu.Show(view.RecommendedItems, null, $"Optimised for {recommendation.Target}");
    }

    /// <summary>The device half for this screen: sizes and rates it does not offer are left out.</summary>
    private static GameProfile ApplyForThisScreen(GameRecommendation recommendation, GameProfile profile) =>
        recommendation.ApplyTo(profile,
            Resolutions.Read()?.Available is { Count: > 0 } sizes ? sizes : null,
            RefreshRates.Read()?.Available is { Count: > 0 } rates ? rates : null);

    /// <summary>Whether the game's profile already has the recommended device settings.</summary>
    private void RefreshRecommendedApply(GameTile tile)
    {
        if (_recommendation is not { } recommendation)
        {
            return;
        }

        var profile = GameProfiles.For(tile.Game);
        _view.RecommendedApplyItem.Tag = recommendation.Device is null ? "Not available"
            : ApplyForThisScreen(recommendation, profile) == profile ? "Applied"
            : null;
    }

    private void ApplyRecommended()
    {
        if (_menu.Tile is not { } tile || _recommendation is not { } recommendation)
        {
            return;
        }

        var profile = ApplyForThisScreen(recommendation, GameProfiles.For(tile.Game));
        if (!GameProfiles.Save(tile.Game, profile))
        {
            _notices.Show("The game profile could not be saved.");
            return;
        }

        Program.Log($"Saved the optimised device settings to {tile.Game.Key}'s profile");
        _notices.Show($"Optimised settings saved to {tile.Game.Title}'s profile.");
        RefreshRecommendedApply(tile);
    }

    // ----- Preset export and import -----

    private void ExportPreset()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var path = GameProfiles.ExportPreset(tile.Game, _profile);
        _notices.Show(path is null
            ? "Set at least one profile option before exporting a preset."
            : $"Preset exported to {Path.GetFileName(path)}.");
    }

    private void ImportPreset()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Import preset",
            "Enter a preset string (such as power=performance;res=1920x1080;hz=60;fps=60) or the full path to a .preset.json file.",
            GameProfiles.Format(_profile), text =>
            {
                if (GameProfiles.ImportPreset(text) is not { } imported)
                {
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show("Could not read a valid game preset from that text.");
                    return;
                }

                if (GameProfiles.Save(tile.Game, imported))
                {
                    _profile = imported;
                    RefreshProfile();
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show($"Imported preset for {tile.Title}.");
                }
                else
                {
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show("The imported game profile could not be saved.");
                }
            });
    }

    // ----- Tags and collections -----

    private void OpenTags(Button? focus = null, string? focusTag = null)
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var matched = RefreshTagsRows(tile, focusTag);
        _menu.Show(_view.TagsItems, null, "Group games into filter tabs along the top bar", matched ?? focus);
    }

    private Button? RefreshTagsRows(GameTile tile, string? focusTag)
    {
        _menu.ClearRows(_view.TagsItems);
        var current = GameTags.For(tile.Game);
        tile.Tags = current;

        var allChoices = GameTags.BuiltInTags
            .Concat(GameTags.All().Values.SelectMany(tags => tags))
            .Concat(current)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Button? focusMatch = null;
        foreach (var tag in allChoices)
        {
            var tagName = tag;
            var has = current.Any(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase));
            var row = _menu.AddRow(_view.TagsItems, _view.AddCustomTagItem, tagName, SettingSteps.OnOff(has), () =>
            {
                if (GameTags.Toggle(tile.Game, tagName))
                {
                    tile.Tags = GameTags.For(tile.Game);
                    _host.ShowTiles();
                    OpenTags(focusTag: tagName);
                }
            });

            if (focusTag is not null && string.Equals(tagName, focusTag, StringComparison.OrdinalIgnoreCase))
            {
                focusMatch = row;
            }
        }

        return focusMatch;
    }

    private void EditCustomTag()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Add custom tag",
            "Name a collection tag for this game (such as Couch Co-op, RPG or Indie). It appears as a filter tab while Store filter is on.",
            string.Empty, text =>
            {
                if (text.Length > 0 && GameTags.Add(tile.Game, text))
                {
                    tile.Tags = GameTags.For(tile.Game);
                    _host.ShowTiles();
                }

                OpenTags(_view.AddCustomTagItem);
            });
    }

    // ----- Achievements -----

    private void OpenAchievements()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _achievementFilter = AchievementFilter.All;
        var ach = Achievements.For(tile.Game);
        PopulateAchievementsRows(ach);
        var subtitle = ach is { Total: > 0 }
            ? $"{ach.Unlocked} of {ach.Total} unlocked ({ach.Percentage}%)"
            : "Sync to check your unlocked achievements";
        _menu.Show(_view.AchievementsItems, null, subtitle);

        if (ach is { Total: > 0 }
            && ach.Items.All(i => i.IconUrl is null && i.LockedIconUrl is null)
            && _autoRefreshedIcons.Add(tile.Game.Key))
        {
            _ = SyncGameAchievementsAsync(quiet: true);
        }
    }

    private bool StepAchievementsRow(Button row, int step)
    {
        if (!ReferenceEquals(row, _view.AchievementsFilterItem))
        {
            return false;
        }

        StepAchievementsFilter(step);
        return true;
    }

    private void StepAchievementsFilter(int step)
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var values = Enum.GetValues<AchievementFilter>();
        var idx = Array.IndexOf(values, _achievementFilter);
        _achievementFilter = values[(idx + step + values.Length) % values.Length];
        PopulateAchievementsRows(Achievements.For(tile.Game));
    }

    private void PopulateAchievementsRows(GameAchievements? ach)
    {
        CancelAchievementIcons();
        _achievementRows = [];
        _view.AchievementsList.ItemsSource = null;

        if (ach is not { Total: > 0, Items.Count: > 0 })
        {
            _view.AchievementsSummary.Visibility = Visibility.Collapsed;
            _view.AchievementsFilterItem.Visibility = Visibility.Collapsed;
            _view.AchievementsList.Visibility = Visibility.Collapsed;
            _view.AchievementsEmptyText.Text = "No achievements cached yet. Press Sync achievements to check your store.";
            _view.AchievementsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        _view.AchievementsSummary.Visibility = Visibility.Visible;
        _view.AchievementsFilterItem.Visibility = Visibility.Visible;
        _view.AchievementsProgressText.Text = $"{ach.Unlocked} of {ach.Total} unlocked ({ach.Percentage}%)";
        _view.AchievementsProgressFill.ScaleX = ach.Total > 0 ? Math.Clamp((double)ach.Unlocked / ach.Total, 0, 1) : 0;

        var totalScore = ach.Items.Sum(i => i.Gamerscore ?? 0);
        if (totalScore > 0)
        {
            var earnedScore = ach.Items.Where(i => i.Unlocked).Sum(i => i.Gamerscore ?? 0);
            _view.AchievementsScoreText.Text = $"{earnedScore:N0} / {totalScore:N0} G";
            _view.AchievementsScoreText.Visibility = Visibility.Visible;
        }
        else
        {
            _view.AchievementsScoreText.Visibility = Visibility.Collapsed;
        }

        var lockedCount = Math.Max(0, ach.Total - ach.Unlocked);
        _view.AchievementsFilterItem.Tag = _achievementFilter switch
        {
            AchievementFilter.Unlocked => $"Unlocked ({ach.Unlocked})",
            AchievementFilter.Locked => $"Locked ({lockedCount})",
            _ => $"All ({ach.Total})"
        };

        var now = DateTimeOffset.UtcNow;
        var filtered = AchievementRowModel.FilterAndSort(ach.Items, _achievementFilter);
        _achievementRows = filtered.Select(item => new AchievementRowModel(item, now)).ToList();

        if (_achievementRows.Count == 0)
        {
            _view.AchievementsList.Visibility = Visibility.Collapsed;
            _view.AchievementsEmptyText.Text = _achievementFilter == AchievementFilter.Unlocked
                ? "No unlocked achievements yet."
                : "Every achievement is unlocked!";
            _view.AchievementsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        _view.AchievementsEmptyText.Visibility = Visibility.Collapsed;
        _view.AchievementsList.Visibility = Visibility.Visible;
        _view.AchievementsList.ItemsSource = _achievementRows;
        _view.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, LoadVisibleAchievementIcons);
    }

    private void LoadVisibleAchievementIcons()
    {
        if (!ReferenceEquals(_menu.List, _view.AchievementsItems) || _menu.Tile is not { } tile || _achievementRows.Count == 0)
        {
            return;
        }

        var center = _view.AchievementsList.SelectedIndex >= 0 ? _view.AchievementsList.SelectedIndex : 0;
        if (Visuals.Child<ScrollViewer>(_view.AchievementsList) is { ViewportHeight: > 0 } scroller)
        {
            center = Math.Max(center, (int)scroller.VerticalOffset);
        }

        var from = Math.Max(0, center - 6);
        var to = Math.Min(_achievementRows.Count - 1, center + 14);
        var cts = _achievementIconsCts ??= new CancellationTokenSource();
        var token = cts.Token;
        var gameKey = tile.Game.Key;

        for (var i = from; i <= to; i++)
        {
            var row = _achievementRows[i];
            if (row.IconRequested || row.Icon is not null || row.Item.DisplayIconUrl is not { } url)
            {
                continue;
            }

            row.IconRequested = true;
            _ = LoadRowIconAsync(row, gameKey, url, token);
        }
    }

    private async Task LoadRowIconAsync(AchievementRowModel row, string gameKey, string url, CancellationToken token)
    {
        var icon = await Task.Run(() => AchievementIcons.LoadAsync(gameKey, url, token), token);
        if (icon is not null && !token.IsCancellationRequested && ReferenceEquals(_menu.List, _view.AchievementsItems))
        {
            row.Icon = icon;
        }
    }

    private void CancelAchievementIcons()
    {
        _achievementIconsCts?.Cancel();
        _achievementIconsCts?.Dispose();
        _achievementIconsCts = null;
    }

    private void ClearAchievementsBrowser()
    {
        CancelAchievementIcons();
        _achievementRows = [];
        _view.AchievementsList.ItemsSource = null;
    }

    private async Task SyncGameAchievementsAsync(bool quiet)
    {
        if (_syncingAchievements || _menu.Tile is not { } tile)
        {
            return;
        }

        _syncingAchievements = true;
        _view.AchievementsSyncItem.Tag = "Syncing...";
        try
        {
            var synced = await Achievements.SyncGameAsync(tile.Game);
            _continue.ForgetInfo();
            _continue.Update();

            if (tile.Game.Store == GameStore.Xbox && StoreSessions.SignedIn(GameStore.Xbox))
            {
                XboxAccountApi.InvalidateProfileCache();
                _host.RefreshAccount(force: true);
            }

            if (!ReferenceEquals(_menu.List, _view.AchievementsItems) || _menu.Tile != tile)
            {
                return;
            }

            PopulateAchievementsRows(synced);
            _menu.Subtitle = synced is { Total: > 0 }
                ? $"{synced.Unlocked} of {synced.Total} unlocked ({synced.Percentage}%)"
                : "No achievements found for this game";
            if (!quiet)
            {
                _menu.ShowItems(_view.AchievementsSyncItem);
            }
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Could not sync achievements for {tile.Game.Key}: {ex.Message}");
            if (!quiet)
            {
                _notices.Show("Achievements could not be synced right now.");
            }
        }
        finally
        {
            _syncingAchievements = false;
            _view.AchievementsSyncItem.Tag = null;
        }
    }

    // ----- Save Guard snapshots -----

    private void OpenSaveSnapshots()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        RefreshSaveSnapshotsRows(tile);
        _menu.Show(_view.SaveSnapshotsItems, null, "Up to 3 rotating backups of this game's save folder");
    }

    private void RefreshSaveSnapshotsRows(GameTile tile)
    {
        _menu.ClearRows(_view.SaveSnapshotsItems);
        var folder = SaveGuard.FindSaveFolder(tile.Game);
        _view.BackupSaveNowItem.IsEnabled = folder is not null;
        _view.BackupSaveNowItem.Tag = folder is null ? "No save folder found" : null;
        _view.SaveFolderSettingItem.Tag = SaveGuard.CustomSaveFolder(tile.Game) is { Length: > 0 }
            ? "Custom"
            : folder is not null ? "Auto" : "Not found";

        var now = DateTimeOffset.UtcNow;
        var snapshots = SaveGuard.SnapshotsFor(tile.Game);
        for (var i = 0; i < snapshots.Count; i++)
        {
            AddRestoreRow(tile, snapshots[i], $"Restore snapshot {i + 1}", snapshots[i].Describe(now));
        }

        if (SaveGuard.BeforeRestoreFor(tile.Game) is { } before)
        {
            AddRestoreRow(tile, before, "Undo last restore", before.Describe(now));
        }
    }

    private bool _saveBusy;

    /// <summary>A row that puts a snapshot back. It asks first: the save as it is now is replaced.</summary>
    private void AddRestoreRow(GameTile tile, SaveSnapshot snapshot, string label, string detail)
    {
        Button? row = null;
        row = _menu.AddRow(_view.SaveSnapshotsItems, _view.BackupSaveNowItem, label, detail, async () =>
        {
            if (_saveBusy)
            {
                return;
            }

            if (!ReferenceEquals(_menu.Armed, row))
            {
                _menu.Armed = row;
                row!.Tag = "Press again to restore";
                _notices.Show($"{tile.Title}'s save now is replaced. It is kept, and Undo last restore brings it back.");
                return;
            }

            _menu.Armed = null;
            _saveBusy = true;
            _notices.Show($"Restoring {tile.Title}'s save...");
            try
            {
                var ok = await Task.Run(() => SaveGuard.RestoreSnapshot(snapshot, SaveGuard.FindSaveFolder(tile.Game)));
                RefreshSaveSnapshotsRows(tile);
                _menu.ShowItems(_view.BackupSaveNowItem);
                _notices.Show(ok
                    ? $"{tile.Title}'s save from {snapshot.Describe(DateTimeOffset.UtcNow)} is back."
                    : $"{tile.Title}'s save could not be restored.");
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
                Program.Log($"Could not restore save snapshot: {ex.Message}");
                _notices.Show($"{tile.Title}'s save could not be restored.");
            }
            finally
            {
                _saveBusy = false;
            }
        });

        // Moving off a row pressed once disarms it, and its own detail comes back.
        row.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_menu.Armed, row))
            {
                _menu.Armed = null;
                row.Tag = detail;
            }
        };
    }

    private async void BackupSaveNow()
    {
        if (_saveBusy || _menu.Tile is not { } tile)
        {
            return;
        }

        _saveBusy = true;
        _notices.Show($"Backing up saves for {tile.Title}...");
        try
        {
            var created = await Task.Run(() => SaveGuard.CreateSnapshot(tile.Game));
            RefreshSaveSnapshotsRows(tile);
            _menu.ShowItems(_view.BackupSaveNowItem);
            _notices.Show(created is not null
                ? $"Saved backup for {tile.Title} ({CleanResult.Size(created.SizeBytes)})."
                : $"Could not back up saves for {tile.Title}. Set its save folder if needed.");
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Could not back up saves: {ex.Message}");
            _notices.Show($"Could not back up saves for {tile.Title}.");
        }
        finally
        {
            _saveBusy = false;
        }
    }

    private void EditSaveFolder()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Save folder",
            "Full path to this game's save files. Leave empty to find it automatically.",
            SaveGuard.CustomSaveFolder(tile.Game) ?? SaveGuard.FindSaveFolder(tile.Game), text =>
            {
                SaveGuard.SaveCustomFolder(tile.Game, text);
                RefreshSaveSnapshotsRows(tile);
                _menu.ShowItems(_view.SaveFolderSettingItem);
            });
    }

    /// <summary>
    /// Picks the save folder with Windows' own folder picker, so a game whose saves were not found needs no
    /// path typed in, which the player asked for on 2026-11-12. It opens on the folder in use, or on
    /// Documents, where most games keep their saves. The library stops reading the controller while the
    /// picker has the focus, so presses meant for the picker never reach the menu behind it.
    /// </summary>
    private void BrowseSaveFolder()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var current = SaveGuard.CustomSaveFolder(tile.Game) ?? SaveGuard.FindSaveFolder(tile.Game);
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"{tile.Title}'s save folder",
            InitialDirectory = current is { Length: > 0 } && Directory.Exists(current)
                ? current
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        var picked = picker.ShowDialog(_host.Window) == true;
        if (picked)
        {
            SaveGuard.SaveCustomFolder(tile.Game, picker.FolderName);
            RefreshSaveSnapshotsRows(tile);
        }

        _menu.ShowItems(_view.BrowseSaveFolderItem);
        if (picked)
        {
            _notices.Show($"{tile.Title}'s saves are in {picker.FolderName}.");
        }
    }
}
