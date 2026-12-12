using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

public partial class LibraryWindow
{
    /// <summary>The games the grid can show: all but the hidden ones, unless those are shown too.</summary>
    private IEnumerable<GameTile> ShownTiles() => _state.Shown(_options.ShowHidden);

    /// <summary>The tabs of the filter strip, in order. See <see cref="TileFilter.Options"/>.</summary>
    private List<TileFilter> FilterOptions() => TileFilter.Options(ShownTiles(), _options.ShowFilter);

    /// <summary>Shows the tiles of the current filter and rebuilds the filter strip to match the library.</summary>
    private void ApplyFilter()
    {
        var options = FilterOptions();

        // The filtered store's last game may just have been uninstalled, or the last favourite unstarred.
        if (!options.Contains(_state.Filter))
        {
            _state.Filter = TileFilter.All;
        }

        TopBar.FilterTabs.Children.Clear();
        foreach (var option in options)
        {
            TopBar.FilterTabs.Children.Add(FilterTab(option));
        }

        // Searching works across every tab; switching tabs resets any previous query cleanly in SetFilter.
        TopBar.SearchButton.Visibility = Visibility.Visible;

        // The Not installed tab is a grid whatever the layout, so a change of tab may change how they are laid out.
        ApplyTilePanel();
        _oldSchool.RefreshCategories();

        // Favourites first, each group in the chosen order. On Ready to install, games downloading come before
        // everything, so they are easy to find; the user asked for that on 2026-11-14.
        _state.Tiles = _state.Sorted(ShownTiles().Where(_state.Filter.Shows).Where(_search.Found), _options.Sort)
            .OrderByDescending(t => t.IsFavourite)
            .OrderByDescending(t => !t.IsInstalled && t.IsInstalling).ToList();

        // The game on Jump back in: the front card in the NXE layout, and not twice when it is a favourite in the
        // others. Left alone while searching, which shows every match.
        // The last game played first, with a badge, in every layout since the user asked on 2026-11-16, and
        // shown once whether or not it is a favourite.
        var lastPlayed = _search.IsOpen ? null : _continue.LastPlayed();
        if (lastPlayed is not null)
        {
            _state.Tiles = HomeOrder.Arrange(_state.Tiles, lastPlayed);
        }

        // A game owned on two stores is one tile, the copy first in the order, with the other in its Options menu.
        // Not on Ready to install, whose games are each a store's to install, nor while searching, which shows all.
        foreach (var tile in _state.AllTiles)
        {
            tile.IsLastPlayed = ReferenceEquals(tile, lastPlayed);
            tile.OtherCopies = [];
        }

        if (!_search.IsOpen && !_state.Filter.NotInstalled)
        {
            var (merged, others) = SameGame.Merge(
                _state.Tiles,
                t => t.Title,
                t => t.StoreName,
                t => t.IsInstalled && !t.IsApp,
                t => SteamShortcuts.IsShortcut(t.Game) || AddedPrograms.IsAdded(t.Game));
            foreach (var (tile, copies) in others)
            {
                tile.OtherCopies = copies;
                if (lastPlayed is not null && copies.Contains(lastPlayed))
                {
                    lastPlayed.IsLastPlayed = false;
                    tile.IsLastPlayed = true;
                    lastPlayed = tile;
                }

                if (_state.FocusedKey is { } focused && copies.Any(c => c.Game.Key == focused))
                {
                    _state.FocusedKey = tile.Game.Key;
                }
            }

            _state.Tiles = merged;
        }

        _continue.UpdateCoverDetails(_state.AllTiles, lastPlayed);

        // The grid's pictures are a fifth smaller on the Games tab, which the user asked for on 2026-11-16, and as
        // they were on Ready to install, whose hundreds of games are a grid in every layout.
        var small = !_state.Filter.NotInstalled;
        Resources["GridTileWidth"] = small ? 144d : 180d;
        Resources["GridTileHeight"] = small ? 216d : 270d;
        UpdateHeadings();
        _tilesUnbound = false;
        Tiles.ItemsSource = _state.Tiles;
        _play.SyncTileStates();
        AcceptHint.Text = _state.FocusedTile is { IsSessionActive: true } ? "Resume" : _state.Filter.Accept;
        _oldSchool.UpdateOpenCardCount();

        // The pictures of games that are not installed are only kept while their tab is open.
        if (!_state.Filter.NotInstalled)
        {
            _artwork.UnloadNotInstalled();
        }

        _continue.Update();
        UpdateDeals();
        UpdateEmptyText();
        _artwork.LoadSquares();
        _oldSchool.QueueCardReset();
    }

    private void UpdateEmptyText()
    {
        // Until the first scan is in, the text says the games are being looked for.
        if (!_state.Scanned)
        {
            return;
        }

        // An Old School category with cards of its own is never empty.
        if (_oldSchool.OpenKind is { } kind && kind != CategoryKind.Games)
        {
            EmptyText.Text = string.Empty;
            return;
        }

        EmptyText.Text = _search.Text.Length > 0 || _search.Store is not null
            ? _state.Tiles.Count == 0
                ? $"No matches{(_search.Text.Length > 0 ? $" for \"{_search.Text}\"" : string.Empty)} in {_state.Filter.Name}{(_search.Store is { } store ? $" on {Game.NameOf(store)}" : string.Empty)}."
                : string.Empty
            : _state.Filter.Apps
            ? _state.Tiles.Count == 0
                ? "No apps yet. Press Menu, then Games & Stores, then Add Custom App."
                : string.Empty
            : _state.AllTiles.All(t => !t.IsInstalled || t.IsApp) && !_state.Filter.NotInstalled
            ? "No installed games were found in Steam, Xbox, Epic Games, Battle.net, GOG, the EA App or Ubisoft Connect.\nInstall a game, or press Menu, then Games & Stores, then Add Custom App."
            : _state.Tiles.Count == 0 ? "Every game is hidden. Turn on Show hidden games to bring them back. Press Menu, then Home Screen."
            : string.Empty;
    }

    private RadioButton FilterTab(TileFilter filter)
    {
        var label = new TextBlock
        {
            Text = filter.Name,
            Margin = new Thickness(8, 0, 2, 0),
            FontFamily = FontFamily,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = TabIcon(filter);
        if (icon is UIElement element)
        {
            panel.Children.Add(element);
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = icon.ToString(),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }

        var tab = new RadioButton
        {
            Style = (Style)FindResource("FilterTab"),
            GroupName = "StoreFilter",
            Content = panel,
            ToolTip = filter.Name,
            IsChecked = filter == _state.Filter
        };

        label.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(RadioButton.IsChecked))
        {
            Source = tab,
            Converter = (System.Windows.Data.IValueConverter)FindResource("BoolToVis")
        });
        panel.Children.Add(label);

        tab.Click += (_, _) => SetFilter(filter);
        return tab;
    }

    /// <summary>
    /// What a tab's round button shows: a store's logo for its tab, and a symbol from Windows' icon font
    /// for the others.
    /// </summary>
    private static object TabIcon(TileFilter filter)
    {
        var logo = filter is { Store: { } store, Apps: false, NotInstalled: false }
            ? store == GameStore.Emulator ? StoreLogos.ForConsole("Arcade") : StoreLogos.For(store)
            : null;

        if (logo is null)
        {
            // Apps, a download, a star, a tag collection, an added program, and a controller for the games.
            return filter.Apps ? ""
                : filter.NotInstalled ? ""
                : filter.Favourites ? ""
                : filter.Tag is not null ? ""
                : filter.Store is not null ? ""
                : "";
        }

        // Filled in the colour of the button's own symbol, which is dark on the tab that is open.
        var shape = new System.Windows.Shapes.Path { Data = logo, Stretch = System.Windows.Media.Stretch.Uniform, Width = 20, Height = 20 };
        shape.SetBinding(System.Windows.Shapes.Shape.FillProperty, new System.Windows.Data.Binding
        {
            Path = new PropertyPath(System.Windows.Documents.TextElement.ForegroundProperty),
            RelativeSource = System.Windows.Data.RelativeSource.Self
        });
        return shape;
    }

    private void SetFilter(TileFilter filter)
    {
        if (filter == _state.Filter)
        {
            return;
        }

        _search.Reset();
        _state.SwitchFilter(filter);

        // Another tab's Old School cards slide in, as they do when the layout is first shown.
        _oldSchool.GameCards.Fresh = true;
        ApplyFilter();

        // From the Not installed grid's own tabs to a tab of games: that tab's category is the open one.
        _oldSchool.OpenCategoryOfFilter();
        _oldSchool.ShowCategoryCards();
        UpdateDeals();
        RestoreFocus();
    }

    /// <summary>
    /// Puts the focus back on the game it was on. A rescan or a new cover must not pull the d-pad off the
    /// top bar or out of the search box, so the focus stays there unless it is the top bar asking to leave.
    /// </summary>
    private void RestoreFocus(bool leavingTopBar = false)
    {
        if (!MayRestoreFocus(leavingTopBar))
        {
            return;
        }

        // An Old School category with cards of its own, not games: the card at the front of those.
        if (_oldSchool.OpenKind is { } kind && kind != CategoryKind.Games)
        {
            _oldSchool.FocusFrontCard();
            return;
        }

        if (_state.Tiles.Count == 0)
        {
            return;
        }

        // Wait for the item containers to exist after ItemsSource changes.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            // Asked again: a menu may have opened, or the d-pad gone to the top bar, while this waited.
            if (!MayRestoreFocus(leavingTopBar))
            {
                return;
            }

            // Back on the deal it was on, when that deal is still listed.
            if (_deals.RestoreDealFocus())
            {
                return;
            }

            var index = Math.Max(0, _state.FocusedIndex);
            _grid.Focus(index);

            // A tile that kept the focus raises no focus event, and its background (or its pictures, for a
            // game that is not installed) may have been released.
            if (index < _state.Tiles.Count)
            {
                _backdrop.Queue(_state.Tiles[index]);
                _artwork.LoadNotInstalledNear(index);
            }
        });
    }

    /// <summary>Shows a notice for a few seconds, wherever the player is looking. Empty takes the last one away.</summary>
    private string Notice
    {
        set => _notices.Show(value);
    }

    /// <summary>
    /// The tile or card the player is looking at, for a notice that names none: the front card in the Old
    /// School layout, and in the others whatever has the focus, or the game it was last on.
    /// </summary>
    private INoticeHost? NoticeHost()
    {
        if (_oldSchool.OpenStack is { } stack && stack.Front >= 0 && stack.Front < stack.Items.Items.Count
            && stack.Items.Items[stack.Front] is INoticeHost card)
        {
            return card;
        }

        return Keyboard.FocusedElement is FrameworkElement { DataContext: INoticeHost focused } ? focused
            : _state.FocusedTile;
    }

    /// <summary>Shows the games a search now finds, from the top.</summary>
    private void ShowFound()
    {
        ApplyFilter();

        // The pictures are loaded around the focus, which is in the top bar: the first games found get theirs.
        Scroller.ScrollToTop();
        if (_state.Tiles.Count > 0)
        {
            _state.FocusedKey = _state.Tiles[0].Game.Key;
            _artwork.LoadNotInstalledNear(0);
        }
    }

    /// <summary>A game's Old School card's size in real pixels on this screen, which its artwork is made at.</summary>
    private (int Width, int Height) CardPixels() => _oldSchool.CardPixels();

    /// <summary>The deals on show, for the Old School categories, or null when there are none or the row is off.</summary>
    private List<DealTile>? DealsShown() => _deals.Shown;

    /// <summary>The deal the focus was last on.</summary>
    private string? FocusedDealId() => _deals.FocusedDealId;

    /// <summary>Shows the deals for the category or tab that is open.</summary>
    private void UpdateDeals() => _deals.UpdateDeals();

    /// <summary>
    /// The Games heading above the games, in the grid and the row on the Games tab with the section titles on, and
    /// every game's store badge, as this layout's Home Screen settings say.
    /// </summary>
    private void UpdateHeadings()
    {
        GamesHeading.Text = _state.Filter.Name;
        GamesHeading.Visibility = !_layouts.IsOldSchool && !_layouts.IsBrowsing
            && _state.Tiles.Count > 0 && LibrarySettings.SectionTitles ? Visibility.Visible : Visibility.Collapsed;
        Resources["StoreBadgeVisibility"] = LibrarySettings.StoreBadge ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Whether an element is one of the top bar's buttons the d-pad goes along.</summary>
    private bool IsTopBarButton(object? element) => _topBar.IsButton(element);

    /// <summary>
    /// Whether the focus may go back to the page now: the library is in front with nothing over the page,
    /// and the d-pad is not on the top bar, unless it is the top bar or the search box asking to leave.
    /// </summary>
    private bool MayRestoreFocus(bool leavingTopBar) =>
        _navigation.MayRestoreFocus(leavingTopBar) && (leavingTopBar || !_topBar.IsButton(Keyboard.FocusedElement));

}
