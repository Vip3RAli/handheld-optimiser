using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed partial class OldSchoolPresenter
{
    // ===== Categories =====

    /// <summary>One name in the list. A tab of games carries the filter that shows them.</summary>
    private sealed record Category(string Name, CategoryKind Kind, TileFilter Filter = default);

    /// <summary>What the Old School layout calls the games owned and not installed, the player's name for them.</summary>
    private const string ReadyToInstall = "Ready to install";

    private static readonly Duration CategoryMove = TimeSpan.FromMilliseconds(240);

    private List<Category> _categories = [];
    private int _category;

    // Where the list is, or is on its way to. Not kept within the count when the list goes round.
    private double _categoryPosition;

    // The tab the games were on before the Not installed card was opened, to go back to.
    private TileFilter _filterBeforeBrowsing = TileFilter.All;

    // The card of each category that has cards of its own, where the focus was last.
    private readonly Dictionary<CategoryKind, int> _actionAt = [];
    private CardStack? _actionCards;

    // The Restart or Shut down card that has been pressed once and acts on the next press.
    private ActionCard? _armedCard;

    public CardStack ActionStack => _actionCards ??= new CardStack(_parts.ActionCards);

    /// <summary>The kind of category that is open, while the layout is Old School.</summary>
    public CategoryKind? OpenKind => _layouts.IsOldSchool && _category < _categories.Count ? _categories[_category].Kind : null;

    /// <summary>The stack of cards the open category shows.</summary>
    public CardStack? OpenStack => OpenKind switch
    {
        null => null,
        CategoryKind.Games => GameCards,
        CategoryKind.Deals => DealCards,
        _ => ActionStack
    };

    /// <summary>
    /// The categories, in order up the list: the deals when there are some, which puts them one step
    /// down from Games, where the library opens; then a tab for each kind of game, as the top bar has,
    /// the settings and power.
    /// </summary>
    private List<Category> BuildCategories()
    {
        var categories = new List<Category>();
        if (_deals() is { Count: > 0 })
        {
            categories.Add(new Category("Deals", CategoryKind.Deals));
        }

        categories.AddRange(TileFilter.Options(_state.Shown(_options.ShowHidden), _options.ShowFilter)
            .Select(f => f.NotInstalled ? new Category(ReadyToInstall, CategoryKind.NotInstalled, f) : new Category(f.Name, CategoryKind.Games, f)));

        categories.Add(new Category("Settings", CategoryKind.Settings));
        categories.Add(new Category("Power", CategoryKind.Power));
        return categories;
    }

    /// <summary>
    /// Makes the list of categories match the library, after the games or the deals changed, keeping the
    /// open one open, and shows the Old School view or puts it away for the layout in use.
    /// </summary>
    public void RefreshCategories()
    {
        if (_layouts.Layout != LibraryLayout.OldSchool)
        {
            ShowCategoryCards();
            return;
        }

        var categories = BuildCategories();
        if (!categories.SequenceEqual(_categories))
        {
            var open = _category < _categories.Count ? _categories[_category] : null;

            // The same one as before; or the tab the games are on.
            var at = open is null ? -1 : categories.IndexOf(open);
            if (at < 0)
            {
                at = Math.Max(0, categories.FindIndex(c => c.Kind == CategoryKind.Games && c.Filter == _state.Filter));
            }

            _categories = categories;
            _category = at;
            _parts.Categories.ItemsSource = categories;
            MoveCategoryList(at, animate: false);
        }

        ShowCategoryCards();
    }

    /// <summary>Opens the category for the tab the games are on, after the tab was changed some other way.</summary>
    public void OpenCategoryOfFilter()
    {
        var at = _categories.FindIndex(c => c.Kind is CategoryKind.Games or CategoryKind.NotInstalled && c.Filter == _state.Filter);
        if (_layouts.Layout == LibraryLayout.OldSchool && at >= 0 && at != _category)
        {
            _category = at;
            MoveCategoryList(at, animate: false);
        }
    }

    /// <summary>Moves the list so a category is the open one, by the shorter way round.</summary>
    private void MoveCategoryList(int to, bool animate)
    {
        if (Visuals.Child<OldSchoolListPanel>(_parts.Categories) is not { } panel)
        {
            // Not laid out yet: the list is put in place once it is.
            _categoryPosition = to;
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (Visuals.Child<OldSchoolListPanel>(_parts.Categories) is { } made)
                {
                    made.BeginAnimation(OldSchoolListPanel.PositionProperty, null);
                    made.Position = _categoryPosition;
                }
            });
            return;
        }

        var count = _categories.Count;
        var from = OldSchoolList.Step((int)Math.Round(_categoryPosition), 0, count);
        _categoryPosition = animate ? Math.Round(_categoryPosition) + OldSchoolList.Steps(from, to, count) : to;

        if (!animate)
        {
            panel.BeginAnimation(OldSchoolListPanel.PositionProperty, null);
            panel.Position = _categoryPosition;
            return;
        }

        var move = new DoubleAnimation(_categoryPosition, CategoryMove) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        panel.BeginAnimation(OldSchoolListPanel.PositionProperty, move);
    }

    /// <summary>Up or down the list by one: the next category's cards take the place of this one's.</summary>
    public void StepCategory(int step)
    {
        var to = OldSchoolList.Step(_category, step, _categories.Count);
        if (to != _category)
        {
            OpenCategory(to);
        }
    }

    /// <summary>Opens a category: its name comes to the bottom of the list, and its cards slide in.</summary>
    private void OpenCategory(int index)
    {
        if (index < 0 || index >= _categories.Count || _navigation.MenuOpen)
        {
            return;
        }

        DisarmCard();
        _category = index;
        MoveCategoryList(index, animate: true);

        var category = _categories[index];
        _notices.Show(string.Empty);
        if (category.Kind == CategoryKind.Games && category.Filter != _state.Filter)
        {
            _state.Filter = category.Filter;
            GameCards.Fresh = true;
            _host.ShowTiles();
        }
        else
        {
            // Its cards slide in, as another tab's games do.
            if (OpenStack is { } stack)
            {
                stack.Fresh = true;
            }

            ShowCategoryCards();
            _updateDeals();
            _updateEmptyText();
            QueueCardReset();
        }

        _host.RestoreFocus(leavingTopBar: true);
    }

    /// <summary>Shows the open category's stack of cards and puts the others away, or the whole view when the layout is another.</summary>
    public void ShowCategoryCards()
    {
        var oldSchool = _layouts.IsOldSchool;
        var kind = OpenKind;

        // The names take the place of the tabs and buttons along the top, which keep their room so the clock stays put.
        // That goes for the open Not installed card as well, which has the search in its own heading.
        _parts.TopBar.TopBarCentre.Visibility = _layouts.Layout == LibraryLayout.OldSchool ? Visibility.Hidden : Visibility.Visible;
        _parts.Categories.Visibility = oldSchool ? Visibility.Visible : Visibility.Collapsed;
        ShowOpenCard();
        FitCategories();

        // The cards sit at the bottom of the screen, with the names above them. Nothing is left to scroll,
        // so a finger moving up or down is free to move between the categories.
        _parts.Page.VerticalAlignment = oldSchool ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        _parts.Scroller.PanningMode = oldSchool ? PanningMode.None : PanningMode.VerticalOnly;
        SetPageEdges();

        var games = !oldSchool || kind == CategoryKind.Games;
        _parts.TilesScroller.Visibility = games ? Visibility.Visible : Visibility.Collapsed;

        // The quick actions are a game's, and there is nothing for X to open on the other cards.
        _parts.OptionsHint.Visibility = _options.QuickActions && games ? Visibility.Visible : Visibility.Collapsed;

        var actions = kind is CategoryKind.NotInstalled or CategoryKind.Settings or CategoryKind.Power;
        _parts.ActionCards.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
        if (actions)
        {
            var cards = ActionsOf(kind!.Value);
            if (_parts.ActionCards.ItemsSource is not List<ActionCard> shown || !shown.Select(c => c.Name).SequenceEqual(cards.Select(c => c.Name)))
            {
                _parts.ActionCards.ItemsSource = cards;
            }
        }
        else
        {
            _parts.ActionCards.ItemsSource = null;
        }
    }

    /// <summary>Draws the names as much bigger as the cards are drawn to fill a wide screen, so the two keep their proportions.</summary>
    public void FitCategories()
    {
        if (!_layouts.IsOldSchool || _parts.Scroller.ActualWidth <= 0)
        {
            return;
        }

        // The edges first, which in Console space depend on the screen's width. The width is worked out
        // from them rather than read from the viewport, which only catches up at the next layout pass.
        SetPageEdges();
        var fit = OldSchoolStack.Fit(PageWidth(_parts.Scroller.Padding), OldSchoolPanel.ConsoleSpace);
        if (_parts.Categories.LayoutTransform is not ScaleTransform scale || Math.Abs(scale.ScaleX - fit) > 0.005)
        {
            _parts.Categories.LayoutTransform = new ScaleTransform(fit, fit);
        }
    }

    // ----- The cards of the categories that are not games or deals -----

    private List<ActionCard> ActionsOf(CategoryKind kind)
    {
        var cards = new List<ActionCard>();
        switch (kind)
        {
            case CategoryKind.NotInstalled:
                var owned = _state.Shown(_options.ShowHidden).Count(t => !t.IsInstalled);
                cards.Add(new ActionCard("", ReadyToInstall,
                    owned == 1 ? "1 game you own, ready to install" : $"{owned} games you own, ready to install", BrowseNotInstalled));
                break;

            case CategoryKind.Settings:
                if (_topBar.Update is { } update)
                {
                    cards.Add(new ActionCard("", "Update now", $"Handheld Optimiser {Updates.Display(update)} is available",
                        () => _topBar.UpdateNow()));
                }

                cards.Add(new ActionCard("", SettingsMenu.LibraryDisplay, null,
                    () => _settings.OpenCategoryFromCard(_parts.Menu.LibraryDisplayItems)));
                cards.Add(new ActionCard("", SettingsMenu.HomeScreen, null,
                    () => _settings.OpenCategoryFromCard(_parts.Menu.DisplayItems)));
                cards.Add(new ActionCard("", SettingsMenu.GamesApps, null,
                    () => _settings.OpenCategoryFromCard(_parts.Menu.GamesAppsItems)));
                cards.Add(new ActionCard("", SettingsMenu.SleepTweaks, null,
                    () => _settings.OpenCategoryFromCard(_parts.Menu.SleepTweaksItems)));
                cards.Add(new ActionCard("", SettingsMenu.System, null,
                    () => _settings.OpenCategoryFromCard(_parts.Menu.SystemItems)));
                cards.Add(new ActionCard("", "Refresh library", null,
                    _settings.Rescan));
                cards.Add(new ActionCard("", "Close library", null, _settings.Quit));
                break;

            case CategoryKind.Power:
                cards.Add(new ActionCard("", "Sleep", null, _power.Sleep));
                if (Power.CanHibernate)
                {
                    cards.Add(new ActionCard("", "Hibernate", null, _power.Hibernate));
                }

                // These two take a second press, so a stray A cannot end a session.
                ActionCard? restart = null;
                ActionCard? shutDown = null;
                cards.Add(restart = new ActionCard("", "Restart", null, () => ConfirmCard(restart!, Power.Restart)));
                cards.Add(shutDown = new ActionCard("", "Shut down", null, () => ConfirmCard(shutDown!, Power.ShutDown)));
                break;
        }

        return cards;
    }

    /// <summary>
    /// Opens the settings or power category, for the Menu and View buttons: in the Old School layout
    /// those are cards like any others, in place of a menu over the library.
    /// </summary>
    public void OpenCategoryOf(CategoryKind kind)
    {
        var at = _categories.FindIndex(c => c.Kind == kind);
        if (at >= 0 && at != _category)
        {
            OpenCategory(at);
        }
    }

    /// <summary>Arms Restart or Shut down on its first press and acts on its second.</summary>
    private void ConfirmCard(ActionCard card, Func<string?> action)
    {
        if (!ReferenceEquals(_armedCard, card))
        {
            DisarmCard();
            _armedCard = card;
            card.Title = "Press again to confirm";
            return;
        }

        DisarmCard();
        Program.Log($"{card.Name} chosen from its card");

        _power.Act(action);
    }

    /// <summary>Moving off an armed card disarms it, so the second press is always a deliberate one.</summary>
    private void DisarmCard()
    {
        if (_armedCard is { } card)
        {
            card.Title = card.Name;
            _armedCard = null;
        }
    }

    private void OnActionFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Button { DataContext: ActionCard card } || OpenKind is not { } kind)
        {
            return;
        }

        if (!ReferenceEquals(card, _armedCard))
        {
            DisarmCard();
        }

        var index = (_parts.ActionCards.ItemsSource as List<ActionCard>)?.IndexOf(card) ?? -1;
        _actionAt[kind] = index;
        _parts.AcceptHint.Text = "Select";
        CardFocused(ActionStack, card, index);
        _backdrop.ShowGreen();
    }

    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        // A tap on a card behind the front one only brings it forward.
        if (sender is Button { DataContext: ActionCard card } && !CardClickSwallowed(ActionStack, card))
        {
            card.Act();
        }
    }

    /// <summary>A press on a category's name opens it. Everything drawn for the name has it as its data.</summary>
    private void OnCategoryPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: Category category })
        {
            OpenCategory(_categories.IndexOf(category));
            e.Handled = true;
        }
    }

    /// <summary>Left and right along a stack of cards that has the focus.</summary>
    public void NavigateCards(CardStack stack, FocusNavigationDirection direction)
    {
        var to = stack.Front + (direction == FocusNavigationDirection.Left ? -1 : direction == FocusNavigationDirection.Right ? 1 : 0);
        if (to != stack.Front && ItemContainers.At(stack.Items, to) is { } container)
        {
            Visuals.Child<Button>(container)?.Focus();
        }
    }

    /// <summary>Gives the focus to the front card of the open category's stack, once its cards exist.</summary>
    public void FocusFrontCard()
    {
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_navigation.InFront || _navigation.MenuOpen || OpenStack is not { } stack || stack.Items.Items.Count == 0)
            {
                return;
            }

            var at = OpenKind is { } kind && ReferenceEquals(stack, ActionStack) ? _actionAt.GetValueOrDefault(kind) : stack.Front;
            at = Math.Clamp(at, 0, stack.Items.Items.Count - 1);
            if (ItemContainers.At(stack.Items, at) is { } container)
            {
                Visuals.Child<Button>(container)?.Focus();
            }

            // The card that already had the focus raises no focus event.
            ShowCard(stack, at);
            if (OpenKind != CategoryKind.Games)
            {
                _backdrop.ShowGreen();
            }
        });
    }

}
