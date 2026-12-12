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
    // ===== NotInstalledCard =====

    private static readonly Duration CardGrow = TimeSpan.FromMilliseconds(240);
    private static readonly Duration CardShrink = TimeSpan.FromMilliseconds(200);
    private static readonly Duration CardFade = TimeSpan.FromMilliseconds(140);

    // The page's own edges, as LibraryWindow.xaml has them, and its place inside the open card: below
    // the card's heading and within its sides. Both leave the games the same width, so the grid has
    // as many columns in the card as it has on its tab in the other layouts.
    // The grid and the row reach nearer the screen's sides than the Old School cards, which the user asked
    // for on 2026-11-16: with the tiles' own margin the games start 24 from the edge.
    private static readonly Thickness PageEdges = new(14, 4, 14, 4);

    // Under the Old School cards there is only the button hints, so the page runs nearly down to them,
    // which is the room the list of categories needs above the cards on the handheld's own screen.
    private static readonly Thickness CardEdges = new(38, 4, 38, 8);

    // In the Console space look the stack itself keeps the room for the reflections under the cards
    // (OldSchoolStack.ReflectionRoom), and the page runs on under the button hints, so the cards stand
    // just above the hints with their reflections running on under them.
    private static readonly Thickness ConsoleCardEdges = new(38, 4, 38, 0);
    private static readonly Thickness OpenCardPage = new(24, 60, 24, 10);
    private static readonly Thickness OpenCardEdges = new(14, 4, 14, 10);

    // Where the small card was when it was opened, which the big one grows from. Whether the page is laid
    // out inside the open card, and whether it is growing, are kept by LibraryNavigation.
    private Rect? _cardFrom;

    // Bumped whenever the card starts to grow or shrink, so an older move does not finish over a newer.
    private int _cardMove;

    /// <summary>
    /// Opens the Not installed card. It grows from its place among the cards at once, and the games are
    /// only made when it has: there may be hundreds, and making them holds everything up for a moment,
    /// which is better spent looking at the open card than at a press that seems to have done nothing.
    /// </summary>
    private void BrowseNotInstalled()
    {
        if (_navigation.CardMoving)
        {
            return;
        }

        _cardFrom = FrontCardPlace();
        _parts.OpenCard.Visibility = Visibility.Visible;
        if (_cardFrom is not { } from || CardAt(from) is not { } at)
        {
            ShowNotInstalled();
            return;
        }

        // Nothing is pressed or moved to on the way, as the cards underneath are on their way out.
        _navigation.BeginCardMove();
        _parts.Scroller.IsHitTestVisible = false;

        var (scale, move, small) = at;
        scale.ScaleX = small.ScaleX;
        scale.ScaleY = small.ScaleY;
        move.X = small.X;
        move.Y = small.Y;

        var turn = ++_cardMove;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var grow = new DoubleAnimation(1, CardGrow) { EasingFunction = ease };
        grow.Completed += (_, _) =>
        {
            if (turn == _cardMove)
            {
                ShowNotInstalled();
            }
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, CardGrow) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, CardGrow) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, CardGrow) { EasingFunction = ease });
        _parts.Scroller.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, CardFade));
    }

    /// <summary>Fills the open card with the games that are not installed, which fade in once they have been drawn.</summary>
    private void ShowNotInstalled()
    {
        // Another window came in front while the card grew: it would only be put away again.
        if (!_window.IsActive)
        {
            SettleCard();
            return;
        }

        _filterBeforeBrowsing = _state.Filter;
        _state.Filter = TileFilter.Uninstalled;
        _host.ShowTiles();
        if (!_navigation.CardOpen)
        {
            // The last of them was installed or hidden meanwhile, and there is nothing to open.
            SettleCard();
            return;
        }

        _host.RestoreFocus();
        _parts.Scroller.Opacity = _parts.OpenCardHeading.Opacity = 0;

        var turn = ++_cardMove;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (turn != _cardMove)
            {
                return;
            }

            var fade = new DoubleAnimation(1, CardFade);
            fade.Completed += (_, _) =>
            {
                if (turn == _cardMove)
                {
                    SettleCard();
                }
            };

            _parts.OpenCardHeading.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, CardFade));
            _parts.Scroller.BeginAnimation(UIElement.OpacityProperty, fade);
        });
    }

    /// <summary>Back from the open Not installed card to the cards, with the focus on the card it grew from.</summary>
    public bool LeaveNotInstalled()
    {
        if (!_layouts.IsBrowsing)
        {
            return false;
        }

        _state.Filter = _filterBeforeBrowsing;
        GameCards.Fresh = true;
        _host.ShowTiles();

        var at = _categories.FindIndex(c => c.Kind == CategoryKind.NotInstalled);
        if (at >= 0)
        {
            _category = at;
            MoveCategoryList(at, animate: false);
            ShowCategoryCards();
            _updateDeals();
            QueueCardReset();
        }

        _host.RestoreFocus(leavingTopBar: true);
        ShrinkCard();
        return true;
    }

    /// <summary>
    /// Lays the page out inside the open card, or as it is without one, when which of the two it should
    /// be has changed: the card was opened or closed, or the layout changed under it.
    /// </summary>
    private void ShowOpenCard()
    {
        var open = _layouts.IsBrowsing;
        if (open == _navigation.CardOpen)
        {
            return;
        }

        _navigation.SetCardOpen(open);
        SettleCard();

        _parts.OpenCardHeading.Visibility = _parts.BackHint.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        _parts.Scroller.Margin = open ? OpenCardPage : default;

        // Inside the open card the game in focus is ringed in the menu panel's green, and the games, none
        // of them installed, are drawn at full strength rather than faded as they are among installed ones.
        if (open)
        {
            _parts.Scroller.Resources["TileRingBrush"] = _parts.Scroller.FindResource("MenuPanelRing");
            _parts.Scroller.Resources["NotInstalledArtOpacity"] = 1d;
        }
        else
        {
            _parts.Scroller.Resources.Remove("TileRingBrush");
            _parts.Scroller.Resources.Remove("NotInstalledArtOpacity");
        }
        MoveSearch(open ? _parts.OpenCardSearch : _parts.TopBar.TopBarCentre);
    }

    /// <summary>How many games the open card holds, or how many of them a search has found.</summary>
    public void UpdateOpenCardCount()
    {
        if (!_layouts.IsBrowsing)
        {
            return;
        }

        var owned = _state.Shown(_options.ShowHidden).Count(t => !t.IsInstalled);
        _parts.OpenCardCount.Text = _state.Tiles.Count != owned ? $"{_state.Tiles.Count} of {owned} games"
            : owned == 1 ? "1 game"
            : $"{owned} games";
    }

    /// <summary>
    /// Moves the search button, its bar and its store button between the top bar and the open card's
    /// heading. The Old School layout has no top bar, and these games are the only ones searched.
    /// </summary>
    private void MoveSearch(Panel to)
    {
        if (ReferenceEquals(_parts.TopBar.SearchButton.Parent, to))
        {
            return;
        }

        FrameworkElement[] parts = [_parts.TopBar.StoreButton, _parts.TopBar.SearchPanel, _parts.TopBar.SearchButton];
        foreach (var part in parts)
        {
            (part.Parent as Panel)?.Children.Remove(part);
        }

        // In the top bar they come straight after the tabs.
        var at = ReferenceEquals(to, _parts.TopBar.TopBarCentre) ? _parts.TopBar.TopBarCentre.Children.IndexOf(_parts.TopBar.FilterStrip) + 1 : 0;
        for (var i = 0; i < parts.Length; i++)
        {
            to.Children.Insert(at + i, parts[i]);
        }
    }

    /// <summary>Where the card at the front of the green cards is drawn, which the open card grows from and shrinks to.</summary>
    private Rect? FrontCardPlace() =>
        ActionStack.Panel is { IsVisible: true } panel
            ? panel.TransformToVisual(_parts.ScaledContent).TransformBounds(panel.FrontCard)
            : null;

    /// <summary>
    /// Shrinks the card back to the small one it was, which is among the cards again by now and fades
    /// in over it with the rest.
    /// </summary>
    private void ShrinkCard()
    {
        // Put away behind another window, where there is no one to watch it shrink.
        if (!_window.IsActive)
        {
            SettleCard();
            return;
        }

        // The cards are laid out first, to see where the small one is.
        _parts.ScaledContent.UpdateLayout();
        if ((FrontCardPlace() ?? _cardFrom) is not { } to)
        {
            return;
        }

        _parts.OpenCard.Visibility = Visibility.Visible;
        if (CardAt(to) is not { } at)
        {
            SettleCard();
            return;
        }

        var (scale, move, small) = at;
        _parts.Scroller.Opacity = 0;
        var turn = ++_cardMove;
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(small.ScaleX, CardShrink) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(small.ScaleY, CardShrink) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(small.X, CardShrink) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(small.Y, CardShrink) { EasingFunction = ease });

        var fade = new DoubleAnimation(1, CardShrink) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (turn == _cardMove)
            {
                SettleCard();
            }
        };

        _parts.Scroller.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>
    /// Gives the open card's back the transforms that move it, at rest to begin with, and works out the
    /// ones that would draw it over a small card: how much smaller, and how far from its own corner.
    /// </summary>
    private (ScaleTransform Scale, TranslateTransform Move, (double ScaleX, double ScaleY, double X, double Y) Small)? CardAt(Rect small)
    {
        // Measured at rest, as its place is worked out with its own transform in it.
        _parts.OpenCardBack.RenderTransform = Transform.Identity;
        _parts.ScaledContent.UpdateLayout();

        var full = new Rect(_parts.OpenCardBack.TranslatePoint(default, _parts.ScaledContent), _parts.OpenCardBack.RenderSize);
        if (full.Width <= 0 || full.Height <= 0 || small.Width <= 0 || small.Height <= 0)
        {
            return null;
        }

        var scale = new ScaleTransform(1, 1);
        var move = new TranslateTransform();
        _parts.OpenCardBack.RenderTransform = new TransformGroup { Children = { scale, move } };
        return (scale, move, (small.Width / full.Width, small.Height / full.Height, small.X - full.X, small.Y - full.Y));
    }

    /// <summary>Ends a move that is part way: the card is fully open or gone, and the page fully there.</summary>
    private void SettleCard()
    {
        _cardMove++;
        _navigation.EndCardMove();
        _parts.Scroller.IsHitTestVisible = true;
        _parts.OpenCardBack.RenderTransform = Transform.Identity;
        _parts.OpenCard.Visibility = _navigation.CardOpen ? Visibility.Visible : Visibility.Collapsed;

        foreach (var faded in new UIElement[] { _parts.Scroller, _parts.OpenCardHeading })
        {
            faded.BeginAnimation(UIElement.OpacityProperty, null);
            faded.Opacity = 1;
        }
    }
}
