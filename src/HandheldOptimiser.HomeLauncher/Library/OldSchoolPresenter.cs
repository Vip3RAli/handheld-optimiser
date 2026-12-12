using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>The kinds of category in the Old School layout's list.</summary>
internal enum CategoryKind
{
    Games,
    NotInstalled,
    Deals,
    Settings,
    Power
}

/// <summary>The parts of the window the Old School layout draws in.</summary>
internal sealed record OldSchoolParts(
    ItemsControl Categories,
    ItemsControl Tiles,
    ItemsControl DealTiles,
    ItemsControl ActionCards,
    ScrollViewer Scroller,
    ScrollViewer TilesScroller,
    StackPanel Page,
    Grid OpenCard,
    Border OpenCardBack,
    FrameworkElement OpenCardHeading,
    TextBlock OpenCardCount,
    Panel OpenCardSearch,
    Button CloseOpenCardButton,
    FrameworkElement BackHint,
    FrameworkElement ScaledContent,
    TextBlock AcceptHint,
    FrameworkElement OptionsHint,
    TopBarView TopBar,
    MenuView Menu,
    ConsoleSpaceLayer ConsoleSpace);

/// <summary>
/// The Old School layout, the Xbox 360's look: a list of categories above one stack of staggered cards. Up
/// and down move between the categories, in place of the tabs and buttons along the top, and the cards below
/// are the open one's: the games of a tab, the deals, or green cards for the settings and for power. The cards
/// move along as the focus does or as they are swiped. The games' wide artwork is only held for the cards on
/// screen, and the library only draws with the GPU while this layout is in front, as the rest of it is drawn
/// in software to stay small behind a game.
///
/// The Not installed card, opened, grows to nearly the size of the screen, and the games that are not
/// installed are a grid that scrolls inside it, with their search in its heading. B, or the arrow in the
/// heading, shrinks it back to the card it was, so the cards are never left for another screen.
/// </summary>
internal sealed partial class OldSchoolPresenter
{
    private readonly Window _window;
    private readonly OldSchoolParts _parts;
    private readonly LibraryState _state;
    private readonly LibraryOptions _options;
    private readonly LibraryNavigation _navigation;
    private readonly LibraryLayoutManager _layouts;
    private readonly NoticePresenter _notices;
    private readonly BackdropPresenter _backdrop;
    private readonly TileArtwork _artwork;
    private readonly TopBarPresenter _topBar;
    private readonly SettingsMenu _settings;
    private readonly PowerMenu _power;
    private readonly ILibraryHost _host;
    private readonly Func<List<DealTile>?> _deals;
    private readonly Func<string?> _focusedDealId;
    private readonly Action _updateDeals;
    private readonly Action _updateEmptyText;

    /// <param name="deals">The deals on show, or null when there are none or the row is off.</param>
    /// <param name="focusedDealId">The deal the focus was last on.</param>
    /// <param name="updateDeals">Shows the deals for the category or tab that is open.</param>
    /// <param name="updateEmptyText">Says what is missing when there is nothing to show.</param>
    public OldSchoolPresenter(Window window, OldSchoolParts parts, LibraryState state, LibraryOptions options,
        LibraryNavigation navigation, LibraryLayoutManager layouts, NoticePresenter notices, BackdropPresenter backdrop,
        TileArtwork artwork, TopBarPresenter topBar, SettingsMenu settings, PowerMenu power, ILibraryHost host,
        Func<List<DealTile>?> deals, Func<string?> focusedDealId, Action updateDeals, Action updateEmptyText)
    {
        _window = window;
        _parts = parts;
        _state = state;
        _options = options;
        _navigation = navigation;
        _layouts = layouts;
        _notices = notices;
        _backdrop = backdrop;
        _artwork = artwork;
        _topBar = topBar;
        _settings = settings;
        _power = power;
        _host = host;
        _deals = deals;
        _focusedDealId = focusedDealId;
        _updateDeals = updateDeals;
        _updateEmptyText = updateEmptyText;

        WatchCardSwipes();
        Visuals.OnItemButtons(parts.ActionCards, OnActionClick, OnActionFocused);
        parts.Categories.AddHandler(UIElement.MouseLeftButtonDownEvent, new MouseButtonEventHandler(OnCategoryPressed));
        parts.CloseOpenCardButton.Click += (_, _) => LeaveNotInstalled();
        window.LayoutUpdated += (_, _) => PlaceFloor();
    }

    // ===== OldSchool =====

    // Long enough to follow, short enough that holding a direction keeps up with the d-pad.
    private static readonly Duration CardMove = TimeSpan.FromMilliseconds(260);

    // How far back the cards start from when the layout or the tab is first shown, to slide in from.
    private const double CardSlideIn = 1.5;

    // A click this soon after a swipe or a tap moved the cards is that being let go, not a press of the
    // card now under it.
    private static readonly TimeSpan SwipeClick = TimeSpan.FromMilliseconds(400);

    private CardStack? _gameCards;
    private CardStack? _dealCards;

    public CardStack GameCards => _gameCards ??= new CardStack(_parts.Tiles);

    public CardStack DealCards => _dealCards ??= new CardStack(_parts.DealTiles);

    // A press on a stack that may turn into a swipe: the stack, the finger (null for the mouse), the
    // card it landed on, and when a swipe or a tap last moved the cards.
    private readonly OldSchoolSwipe _swipe = new();
    private CardStack? _pressed;
    private int? _pressedTouch;
    private int _pressedCard = -1;
    private DateTime _cardsMovedAt = DateTime.MinValue;

    // Where a press in the Old School view began, in the window, and the finger it was: letting go far
    // enough up or down from there moves between the categories.
    private Point? _pressedAt;
    private int? _pressedFinger;

    // How far up or down a press has to move to change category.
    private const double CategorySwipe = 70;

    /// <summary>Brings a card to the front of its stack, with the ones before it sliding away and the rest moving up.</summary>
    public void ShowCard(CardStack stack, int index)
    {
        var count = stack.Items.Items.Count;
        if (!_layouts.IsOldSchool || stack.Panel is not { } panel || index < 0 || index >= count)
        {
            return;
        }

        stack.Front = index;

        if (stack.Fresh)
        {
            stack.Fresh = false;
            panel.BeginAnimation(OldSchoolPanel.PositionProperty, null);
            panel.Position = index - CardSlideIn;
        }

        // With no start given it sets off from wherever the cards are, part way through a move or not.
        var move = new DoubleAnimation(index, CardMove) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly)
        {
            // Software rendering redraws the cards for each step, so take fewer of them.
            Timeline.SetDesiredFrameRate(move, 30);
        }

        panel.BeginAnimation(OldSchoolPanel.PositionProperty, move);
    }

    /// <summary>
    /// A card has been given the focus, which brings it to the front. The mouse and touch give a card
    /// the focus as they press it, before the click arrives, so a card they bring forward is remembered:
    /// that click must not press it as well.
    /// </summary>
    public void CardFocused(CardStack stack, object card, int index)
    {
        stack.BroughtForward = Mouse.LeftButton == MouseButtonState.Pressed && index != stack.Front ? card : null;
        ShowCard(stack, index);
    }

    /// <summary>
    /// Whether a click on a card should do nothing: it brought the card forward, or it is a swipe being
    /// let go over the card.
    /// </summary>
    public bool CardClickSwallowed(CardStack stack, object card)
    {
        if (!_layouts.IsOldSchool)
        {
            return false;
        }

        if (ReferenceEquals(stack.BroughtForward, card))
        {
            stack.BroughtForward = null;
            return true;
        }

        return DateTime.UtcNow - _cardsMovedAt < SwipeClick;
    }

    /// <summary>Puts each stack's card at the front once the cards exist, after the games, the deals or the layout changed.</summary>
    public void QueueCardReset()
    {
        if (!_layouts.IsOldSchool)
        {
            return;
        }

        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            // Only the open category's cards are on screen.
            switch (OpenKind)
            {
                case CategoryKind.Games:
                    ShowCard(GameCards, Math.Max(0, _state.FocusedIndex));
                    _artwork.LoadCardArt(atOnce: true);
                    break;

                // The deal the focus was last on, or where the stack was, as far as there are still deals.
                case CategoryKind.Deals when _deals() is { Count: > 0 } deals:
                    var deal = deals.FindIndex(d => d.Deal.Id == _focusedDealId());
                    ShowCard(DealCards, Math.Clamp(deal >= 0 ? deal : DealCards.Front, 0, deals.Count - 1));
                    break;

                case { } kind when _parts.ActionCards.Items.Count > 0:
                    ShowCard(ActionStack, Math.Clamp(_actionAt.GetValueOrDefault(kind), 0, _parts.ActionCards.Items.Count - 1));
                    break;
            }
        });
    }

    // ----- Swiping along a stack -----

    /// <summary>
    /// Follows touch and the mouse across the window, for swipes along the stacks. Watched from the
    /// window, as the page takes hold of a finger for its own scrolling as soon as it lands.
    /// </summary>
    private void WatchCardSwipes()
    {
        _window.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.StylusDevice is null && InCategoryView(e.OriginalSource))
            {
                _pressedAt = e.GetPosition(_window);
            }

            if (StackUnder(e.OriginalSource) is not { Panel: { } panel } stack)
            {
                return;
            }

            // A press on a card behind the front one is kept from its button, which would take the
            // focus at once and bring the card forward before a swipe had the chance to begin. Letting
            // go without swiping brings it forward instead.
            var card = CardUnder(stack, e.OriginalSource);
            if (card != stack.Front)
            {
                e.Handled = true;
            }

            // Touch arrives as the mouse as well, and is followed as touch.
            if (e.StylusDevice is null)
            {
                BeginPress(stack, null, card, e.GetPosition(panel));
            }
        };

        _window.PreviewMouseMove += (_, e) =>
        {
            if (_pressed is not { Panel: { } panel } stack || _pressedTouch is not null || e.StylusDevice is not null)
            {
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndPress();
            }
            else if (MovePress(e.GetPosition(panel), () => stack.Items.CaptureMouse()))
            {
                e.Handled = true;
            }
        };

        _window.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.StylusDevice is not null)
            {
                return;
            }

            if (_pressed is { } stack && _pressedTouch is null && EndPress())
            {
                _pressedAt = null;
                stack.Items.ReleaseMouseCapture();
                e.Handled = true;
            }
            else if (EndCategorySwipe(e.GetPosition(_window)))
            {
                // The card under the press is let go of, so it is not pressed as well.
                Mouse.Capture(null);
                e.Handled = true;
            }
        };

        _window.PreviewTouchDown += (_, e) =>
        {
            if (_pressedFinger is null && InCategoryView(e.OriginalSource))
            {
                _pressedFinger = e.TouchDevice.Id;
                _pressedAt = e.GetTouchPoint(_window).Position;
            }

            if (_pressed is null && StackUnder(e.OriginalSource) is { Panel: { } panel } stack)
            {
                BeginPress(stack, e.TouchDevice.Id, CardUnder(stack, e.OriginalSource), e.GetTouchPoint(panel).Position);
            }
        };

        _window.PreviewTouchMove += (_, e) =>
        {
            // Holding the finger for the cards takes it from the page, which would scroll with it otherwise.
            if (_pressed is { Panel: { } panel } stack && _pressedTouch == e.TouchDevice.Id
                && MovePress(e.GetTouchPoint(panel).Position, () => e.TouchDevice.Capture(stack.Items)))
            {
                e.Handled = true;
            }
        };

        _window.PreviewTouchUp += (_, e) =>
        {
            var finger = _pressedFinger == e.TouchDevice.Id;
            if (finger)
            {
                _pressedFinger = null;
            }

            if (_pressed is { } stack && _pressedTouch == e.TouchDevice.Id && EndPress())
            {
                _pressedAt = null;
                stack.Items.ReleaseTouchCapture(e.TouchDevice);
                e.Handled = true;
            }
            else if (finger && EndCategorySwipe(e.GetTouchPoint(_window).Position))
            {
                Mouse.Capture(null);
                e.Handled = true;
            }
        };
    }

    /// <summary>Whether a press landed in the Old School view: on the names, the cards or the space around them.</summary>
    private bool InCategoryView(object source) =>
        _layouts.IsOldSchool && !_navigation.MenuOpen && source is Visual pressed && _parts.Scroller.IsAncestorOf(pressed);

    /// <summary>
    /// A press has been let go. When it moved up or down the screen it was a swipe between the
    /// categories: the names follow the finger, so one moving down brings the name above into place.
    /// </summary>
    private bool EndCategorySwipe(Point at)
    {
        if (_pressedAt is not { } from)
        {
            return false;
        }

        _pressedAt = null;
        var across = Math.Abs(at.X - from.X);
        var down = at.Y - from.Y;
        if (!_layouts.IsOldSchool || Math.Abs(down) < CategorySwipe || Math.Abs(down) < across * 1.5)
        {
            return false;
        }

        _cardsMovedAt = DateTime.UtcNow;
        StepCategory(down > 0 ? 1 : -1);
        return true;
    }

    /// <summary>The stack a press landed on, if it landed on one.</summary>
    private CardStack? StackUnder(object source) =>
        !_layouts.IsOldSchool || _navigation.MenuOpen || source is not Visual pressed ? null
        : _parts.Tiles.IsAncestorOf(pressed) ? GameCards
        : _parts.DealTiles.IsAncestorOf(pressed) ? DealCards
        : _parts.ActionCards.IsAncestorOf(pressed) ? ActionStack
        : null;

    /// <summary>Which of a stack's cards a press landed on, or -1 for none.</summary>
    private static int CardUnder(CardStack stack, object source)
    {
        for (var at = source as DependencyObject; at is not null && !ReferenceEquals(at, stack.Items); at = VisualTreeHelper.GetParent(at))
        {
            if (at is ContentPresenter container && stack.Items.ItemContainerGenerator.IndexFromContainer(container) is >= 0 and var card)
            {
                return card;
            }
        }

        return -1;
    }

    private void BeginPress(CardStack stack, int? touch, int card, Point at)
    {
        _pressed = stack;
        _pressedTouch = touch;
        _pressedCard = card;
        _swipe.Begin(at.X, at.Y);
    }

    /// <summary>Moves the cards with a press that has become a swipe. True while it is one.</summary>
    /// <param name="hold">Takes hold of the mouse or the finger for the stack, as the swipe begins.</param>
    private bool MovePress(Point at, Action hold)
    {
        if (_pressed is not { Panel: { } panel } stack)
        {
            _pressed = null;
            return false;
        }

        var swiping = _swipe.Swiping;
        switch (_swipe.Move(panel, stack.Items.Items.Count, at.X, at.Y, Environment.TickCount64))
        {
            case null:
                return false;

            // Up or down: the page's to scroll.
            case false:
                _pressed = null;
                return false;
        }

        if (!swiping)
        {
            // The card under the press is let go of, so it is not pressed when the swipe ends.
            hold();
            stack.BroughtForward = null;
        }

        return true;
    }

    /// <summary>
    /// A press has been let go. A swipe settles the cards on the nearest one, and a tap on a card behind
    /// the front one brings it forward. True if it was either, and so not a press of the front card.
    /// </summary>
    private bool EndPress()
    {
        var stack = _pressed;
        _pressed = null;
        _pressedTouch = null;
        if (stack?.Panel is not { } panel)
        {
            return false;
        }

        int card;
        if (_swipe.Swiping)
        {
            card = _swipe.End(panel, stack.Items.Items.Count, Environment.TickCount64);
        }
        else if (_pressedCard >= 0 && _pressedCard != stack.Front)
        {
            card = _pressedCard;
        }
        else
        {
            return false;
        }

        // Touch presses the card under it once the finger has lifted, which must not press it as well.
        _cardsMovedAt = DateTime.UtcNow;

        // Giving it the focus brings it to the front. The card that already has the focus raises no
        // focus event, so the cards are sent to it as well.
        if (ItemContainers.At(stack.Items, card) is { } container)
        {
            Visuals.Child<Button>(container)?.Focus();
        }

        stack.BroughtForward = null;
        ShowCard(stack, card);
        return true;
    }

    /// <summary>A game's card's size in real pixels on this screen, which is what its artwork is made at.</summary>
    public (int Width, int Height) CardPixels()
    {
        var toDevice = PresentationSource.FromVisual(_window)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        var drawn = _layouts.Scale * (GameCards.Panel?.Fit ?? 1);
        return ((int)Math.Round(OldSchoolStack.CardWidth * drawn * toDevice.M11),
            (int)Math.Round(OldSchoolStack.CardHeight * drawn * toDevice.M22));
    }

    public bool DisplayOff { get; set; }

    /// <summary>
    /// Draws with the GPU while the Old School layout is in front, where moving the cards every frame is
    /// more than software rendering keeps up with, and in software the rest of the time, which keeps the
    /// library small and the graphics driver out of it behind a game. The open Not installed card is
    /// part of that layout: changing over as it opens and closes would stall it as it grows.
    /// </summary>
    public void UpdateRenderMode()
    {
        UpdateLook();
        var active = _window.IsActive && !DisplayOff;
        var needsGpu = _layouts.Layout == LibraryLayout.OldSchool || _options.Background == BackgroundKind.Trailer;
        var mode = needsGpu && active ? RenderMode.Default : RenderMode.SoftwareOnly;
        if (RenderOptions.ProcessRenderMode == mode)
        {
            return;
        }

        RenderOptions.ProcessRenderMode = mode;

        using var process = Process.GetCurrentProcess();
        Program.Log($"Drawing {(mode == RenderMode.Default ? "with the GPU" : "in software")}, at {process.PrivateMemorySize64 / (1024 * 1024)} MB");
    }

    // ===== Console space =====

    /// <summary>
    /// Puts the Old School layout in the look the player chose, and everything else back as it always was:
    /// Console space only while the Old School layout is on screen. Its lines and motes move only while the
    /// library is in front. Called with the GPU switch, which runs on every change of layout and focus.
    /// </summary>
    public void UpdateLook()
    {
        var console = _layouts.Layout == LibraryLayout.OldSchool && LibrarySettings.OldSchoolLook == OldSchoolLook.ConsoleSpace;
        _parts.ConsoleSpace.Show(console, _window.IsActive && !DisplayOff);
        if (console == OldSchoolPanel.ConsoleSpace && console == ConsoleSpaceLook.On)
        {
            return;
        }

        OldSchoolPanel.ConsoleSpace = console;
        OldSchoolListPanel.Recede = console;
        ConsoleSpaceLook.Apply(console);
        SetPageEdges();

        // Every stack is laid out again: the cards are drawn a little smaller in Console space.
        foreach (var stack in new[] { _parts.Tiles, _parts.DealTiles, _parts.ActionCards })
        {
            Visuals.Child<OldSchoolPanel>(stack)?.InvalidateMeasure();
        }

        Visuals.Child<OldSchoolListPanel>(_parts.Categories)?.InvalidateArrange();
        FitCategories();
    }

    /// <summary>
    /// The page's edges for what is on screen. In the Console space look the page also runs on down under
    /// the button hints, so the cards' reflections go on under the hints' glass rather than stopping above
    /// them, which keeps room above the cards for the categories on the handheld's own screen.
    /// </summary>
    private void SetPageEdges()
    {
        var oldSchool = _layouts.IsOldSchool;
        var under = OldSchoolPanel.ConsoleSpace && oldSchool && !_layouts.IsBrowsing;
        var edges = _layouts.IsBrowsing ? OpenCardEdges : oldSchool ? (OldSchoolPanel.ConsoleSpace ? ConsoleCardEdges : CardEdges) : PageEdges;
        _parts.Scroller.Padding = edges;
        Grid.SetRowSpan(_parts.Scroller, under ? 2 : 1);
    }

    /// <summary>The width the cards have inside the page with those edges.</summary>
    private double PageWidth(Thickness edges) =>
        _parts.Scroller.ActualWidth - edges.Left - edges.Right - _parts.Tiles.Margin.Left - _parts.Tiles.Margin.Right;

    /// <summary>
    /// Keeps the Console space floor under the cards on screen, wherever docked mode and the screen's
    /// size put them: it runs away to the line through the cards' middles and is dark below the front card.
    /// </summary>
    private void PlaceFloor()
    {
        if (!OldSchoolPanel.ConsoleSpace || !_window.IsActive)
        {
            return;
        }

        var stack = _parts.TilesScroller.IsVisible ? _parts.Tiles
            : _parts.ActionCards.IsVisible ? _parts.ActionCards
            : _parts.DealTiles;
        if (Visuals.Child<OldSchoolPanel>(stack) is not { IsVisible: true, ActualHeight: > 0 } panel)
        {
            return;
        }

        try
        {
            var card = panel.FrontCard;
            var toLayer = panel.TransformToVisual(_parts.ConsoleSpace);
            var middle = toLayer.Transform(new Point(0, card.Top + (card.Height / 2))).Y;
            var bottom = toLayer.Transform(new Point(0, card.Bottom)).Y;
            _parts.ConsoleSpace.PlaceFloor(middle, bottom);
        }
        catch (InvalidOperationException)
        {
            // Not in the window just now, as while the layout changes; the next pass puts it right.
        }
    }

}
