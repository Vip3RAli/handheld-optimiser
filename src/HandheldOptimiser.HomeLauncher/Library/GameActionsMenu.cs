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
internal sealed partial class GameActionsMenu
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

}
