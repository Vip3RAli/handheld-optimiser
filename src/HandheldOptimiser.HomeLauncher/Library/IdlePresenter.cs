using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>The parts of the window that go away while the library rests.</summary>
/// <param name="Always">Hidden whenever anything is.</param>
/// <param name="TopBar">Hidden when everything is.</param>
/// <param name="TopBarCentre">Hidden in its place when the clock is to stay.</param>
/// <param name="Space">
/// A layout's own scenery over the backdrop, which stays until a resting picture is there to take its place.
/// </param>
internal sealed record IdleParts(Window Window, UIElement[] Always, UIElement TopBar, UIElement TopBarCentre, UIElement Space);

/// <summary>
/// Rests the library once it has been left alone for the chosen time: the interface fades away, and a game
/// trailer pauses and gives way to the game's artwork. The next press, key, click or touch only brings it
/// all back, so nothing is started by someone who could not see what had the focus.
/// </summary>
internal sealed class IdlePresenter
{
    private static readonly Duration FadeOut = TimeSpan.FromMilliseconds(900);
    private static readonly Duration FadeIn = TimeSpan.FromMilliseconds(200);

    // A finger's tap reaches WPF as a touch and then as a click. The hidden parts stay out of reach long
    // enough for both, or the tap that woke the library would press whatever was under it.
    private static readonly TimeSpan ReachDelay = TimeSpan.FromMilliseconds(500);

    // WPF reports a mouse move when things move under a still pointer, and a mouse on a desk jitters.
    private const double MouseSlack = 4;

    private readonly IdleParts _parts;
    private readonly LibraryNavigation _navigation;
    private readonly BackdropPresenter _backdrop;
    private readonly DealsPresenter _deals;
    private readonly IdleClock _clock = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _reach;
    private readonly List<UIElement> _hidden = [];
    private Point? _mouse;
    private int _seconds;
    private bool _spaceGone;

    public IdlePresenter(IdleParts parts, LibraryNavigation navigation, BackdropPresenter backdrop, DealsPresenter deals)
    {
        _parts = parts;
        _navigation = navigation;
        _backdrop = backdrop;
        _deals = deals;

        backdrop.Filled += ClearSpace;

        var dispatcher = parts.Window.Dispatcher;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick(), dispatcher);
        _timer.Stop();
        _reach = new DispatcherTimer(ReachDelay, DispatcherPriority.Background, (_, _) => Reach(), dispatcher);
        _reach.Stop();

        var window = parts.Window;
        window.PreviewKeyDown += (_, e) => e.Handled |= Input();
        window.PreviewMouseDown += (_, e) => e.Handled |= Input();
        window.PreviewMouseWheel += (_, e) => e.Handled |= Input();
        window.PreviewTouchDown += (_, e) => e.Handled |= Input();
        window.PreviewTouchMove += (_, _) => Input();
        window.PreviewMouseMove += OnMouseMove;
    }

    /// <summary>Begins the wait afresh, as the library comes to the front or the screen comes back.</summary>
    public void Start()
    {
        _seconds = LibrarySettings.IdleSeconds;
        Input();
        if (_seconds > 0)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    /// <summary>Stops waiting and puts everything back at once, as the library goes behind a game or the screen goes off.</summary>
    public void Stop()
    {
        _timer.Stop();
        if (_clock.Input(DateTime.UtcNow))
        {
            Wake(animate: false);
        }
    }

    /// <summary>The player did something.</summary>
    /// <returns>Whether that woke the library, so it should do nothing else.</returns>
    public bool Input()
    {
        if (!_clock.Input(DateTime.UtcNow))
        {
            return false;
        }

        Wake(animate: true);
        return true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var at = e.GetPosition(_parts.Window);
        if (_mouse is not { } last)
        {
            _mouse = at;
        }
        else if (Math.Abs(at.X - last.X) > MouseSlack || Math.Abs(at.Y - last.Y) > MouseSlack)
        {
            _mouse = at;
            Input();
        }
    }

    private void Tick()
    {
        if (!_clock.Tick(DateTime.UtcNow, _seconds, _navigation.Input == InputTarget.Page))
        {
            return;
        }

        if (_clock.Resting)
        {
            Rest();
        }
        else
        {
            Wake(animate: true);
        }
    }

    private void Rest()
    {
        var mode = LibrarySettings.IdleInterface;
        var hide = mode != IdleInterface.Nothing;
        Program.Log($"Left alone for {IdleClock.Describe(_seconds)}: resting");

        if (hide)
        {
            _reach.Stop();
            _hidden.AddRange(_parts.Always);
            _hidden.Add(mode == IdleInterface.Everything ? _parts.TopBar : _parts.TopBarCentre);
            foreach (var part in _hidden)
            {
                part.IsHitTestVisible = false;
                Fade(part, 0, FadeOut);
            }

            _parts.Window.Cursor = Cursors.None;
        }

        _deals.Resting = hide;
        _backdrop.Rest(LibrarySettings.IdlePausesTrailers, clearArtwork: hide,
            TimeSpan.FromSeconds(LibrarySettings.IdleArtworkSeconds));
    }

    private void Wake(bool animate)
    {
        foreach (var part in _hidden)
        {
            Restore(part, animate);
        }

        if (_spaceGone)
        {
            _spaceGone = false;
            Restore(_parts.Space, animate);
        }

        _parts.Window.ClearValue(FrameworkElement.CursorProperty);
        _deals.Resting = false;
        _backdrop.Wake();

        if (animate)
        {
            _reach.Start();
        }
        else
        {
            Reach();
        }
    }

    // Never made pressable again with the rest: the scenery takes no input to begin with.
    private void ClearSpace()
    {
        if (!_spaceGone)
        {
            _spaceGone = true;
            Fade(_parts.Space, 0, FadeOut);
        }
    }

    private static void Restore(UIElement part, bool animate)
    {
        if (animate)
        {
            Fade(part, 1, FadeIn);
        }
        else
        {
            part.BeginAnimation(UIElement.OpacityProperty, null);
            part.Opacity = 1;
        }
    }

    /// <summary>Lets the parts that were hidden be pressed again.</summary>
    private void Reach()
    {
        _reach.Stop();
        foreach (var part in _hidden)
        {
            part.IsHitTestVisible = true;
        }

        _hidden.Clear();
    }

    private static void Fade(UIElement part, double to, Duration time)
    {
        var fade = new DoubleAnimation(part.Opacity, to, time) { FillBehavior = FillBehavior.Stop };

        // Software rendering redraws the whole window for each step, so take fewer of them.
        Timeline.SetDesiredFrameRate(fade, 30);
        part.Opacity = to;
        part.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
