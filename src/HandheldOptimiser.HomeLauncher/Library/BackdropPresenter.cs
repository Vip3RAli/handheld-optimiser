using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed record TrailerProgressUi(Border Pill, TextBlock Icon, TextBlock Text, Border Track, Border Fill);

/// <summary>
/// What is behind the library: the focused game's colours or artwork, the Xbox 360's green behind the
/// categories that have no game to take colours from, or nothing. Two layers, so a new picture fades in
/// over the old.
/// </summary>
/// <param name="front">The layer a new picture fades in on.</param>
/// <param name="back">The layer the old one stays solid on underneath.</param>
/// <param name="video">The muted video layer for Game trailer mode.</param>
/// <param name="videoShade">The gradient shade above the trailer video.</param>
/// <param name="keepsGreen">
/// Whether the green stays whichever game is picked, as it does around the open Not installed card.
/// </param>
/// <param name="trailerProgress">Optional hint-bar pill saying that a trailer or artwork is being fetched.</param>
internal sealed class BackdropPresenter(Rectangle front, Rectangle back, Rectangle video, Rectangle videoShade,
    LibraryState state, LibraryOptions options, LibraryNavigation navigation, Func<bool> keepsGreen,
    TrailerProgressUi? trailerProgress = null)
{
    /// <summary>
    /// How long the focus has to rest on a game before its picture is made. Long enough that holding a
    /// direction across a row does not load every game passed on the way.
    /// </summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);

    private static readonly Duration FadeTime = TimeSpan.FromMilliseconds(200);

    // The green of the Xbox 360's own cards.
    private static readonly Color Green = Color.FromRgb(0x86, 0xB5, 0x1C);
    private static readonly Color DeepGreen = Color.FromRgb(0x24, 0x4A, 0x08);
    private const string GreenKey = "category:green";

    // The game whose colours or artwork are behind the library, or on their way there.
    private string? _key;
    private CancellationTokenSource? _load;

    // Active animated hero playback, disposed whenever the game changes or the library goes behind a game.
    private AnimatedBackdrop? _animation;
    private WriteableBitmap? _animationTarget;
    private DispatcherTimer? _animationTimer;
    private bool _decodingFrame;
    private int _animationGeneration;
    private TrailerBackdrop? _trailer;
    private WriteableBitmap? _trailerTarget;
    private bool _trailerRendering;

    // The game behind the library, and what resting asks of its trailer. The count tells work started for
    // one rest, or one wake, that another has since taken its place.
    private GameTile? _tile;
    private bool _resting;
    private bool _pauseTrailer;
    private bool _clearArtwork;
    private int _restCount;
    private Brush? _shadedArtwork;

    // The resting artwork going from game to game, and whether it has covered the picked game's yet.
    private CancellationTokenSource? _slides;
    private bool _covered;
    private static readonly Duration SlideFadeTime = TimeSpan.FromMilliseconds(1500);

    /// <summary>A resting picture has been put up to fill the screen, so nothing should be left over it.</summary>
    public event Action? Filled;

    private static readonly Duration RestFadeTime = TimeSpan.FromMilliseconds(900);

    /// <summary>
    /// Puts the game's colours, or its artwork when the player chose that, behind the library once the
    /// focus has settled on it. Artwork falls back to the colours for a game with none.
    /// </summary>
    public void Queue(GameTile tile)
    {
        // The open Not installed card keeps its green around it, whichever game is picked, and so does
        // every game when the player chose the green for the background.
        if (keepsGreen() || options.Background == BackgroundKind.Green)
        {
            ShowGreen();
            return;
        }

        if (tile.Game.Key == _key || !navigation.InFront)
        {
            return;
        }

        HideDownloadProgress();
        _key = tile.Game.Key;
        _tile = tile;
        _ = LoadAsync(tile, ReplaceLoad());
    }

    private CancellationToken ReplaceLoad()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = new CancellationTokenSource();
        return _load.Token;
    }

    /// <summary>Shows the focused game's background again, after a setting that affects it changed.</summary>
    public void Reload()
    {
        _key = null;
        if (state.FocusedTile is { } tile)
        {
            Queue(tile);
        }
    }

    /// <summary>Forgets which game is behind the library, so the next focus loads it again.</summary>
    public void Forget() => _key = null;

    /// <summary>The Xbox 360's green behind the categories that have no game to take colours from.</summary>
    public async void ShowGreen()
    {
        if (_key == GreenKey || !navigation.InFront || options.Background == BackgroundKind.Plain)
        {
            return;
        }

        _key = GreenKey;
        HideDownloadProgress();
        var token = ReplaceLoad();

        try
        {
            var (width, height) = Pixels();
            var shade = Shade(options.Strength);
            var backdrop = await Task.Run(() => Backdrops.Gradient(Green, DeepGreen, width, height, shade));
            if (!token.IsCancellationRequested)
            {
                Show(backdrop);
            }
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Green backdrop generation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The library has been left alone. A trailer pauses and fades to the game's artwork, if the player
    /// chose that; one still on its way arrives paused.
    /// </summary>
    /// <param name="clearArtwork">
    /// Whether the interface is out of the way, so a trailer's or an artwork background's picture can fill
    /// the screen, sharp and unshaded.
    /// </param>
    /// <param name="slideEvery">
    /// How often the screen then moves on to another game's artwork, or zero to stay on the picked game's.
    /// </param>
    public void Rest(bool pauseTrailer, bool clearArtwork, TimeSpan slideEvery)
    {
        _resting = true;
        _pauseTrailer = pauseTrailer;
        _clearArtwork = clearArtwork;
        _restCount++;
        HoldIfResting();

        StopSlides();
        if (clearArtwork && slideEvery > TimeSpan.Zero)
        {
            _slides = new CancellationTokenSource();
            _ = SlideAsync(slideEvery, _slides.Token);
        }
    }

    /// <summary>Carries a paused trailer on, and puts the shaded background back.</summary>
    public void Wake()
    {
        var held = _resting && _pauseTrailer;
        _resting = false;
        _pauseTrailer = false;
        _restCount++;
        var covered = _covered;
        StopSlides();

        // A plain background has no picture to go back to, only another game's to take away.
        if (covered && _shadedArtwork is null)
        {
            ShowBrush(null);
        }

        if (_shadedArtwork is { } shaded)
        {
            _shadedArtwork = null;
            ShowBrush(shaded);
        }

        if (held && _trailer is { } trailer)
        {
            trailer.Resume();
            StartRendering();
            video.Visibility = videoShade.Visibility = Visibility.Visible;
            FadeVideo(1, FadeTime, null);
        }
    }

    private void HoldIfResting()
    {
        if (_resting)
        {
            _ = HoldAsync();
        }
    }

    private async Task HoldAsync()
    {
        var rest = _restCount;
        var pausing = _pauseTrailer && _trailer is not null;

        // Not over the green, nor for a game that is not installed, which has only its colours behind it.
        if (_clearArtwork && !_covered && (pausing || options.Background == BackgroundKind.Artwork)
            && _tile is { IsInstalled: true } tile && tile.Game.Key == _key)
        {
            var (width, height) = Pixels();
            (width, height) = Backdrops.CapSize(width, height);
            try
            {
                // Cut to cover the screen, with no colours or shade: nothing is over it to be read.
                var clear = await Task.Run(async () =>
                    (await Wallpapers.FindAsync(tile.Game) ?? await Artwork.FindAsync(tile.Game)) is { } path
                        ? Backdrops.Card(path, width, height)
                        : null);
                if (rest != _restCount)
                {
                    return;
                }

                if (clear is not null)
                {
                    var brush = new ImageBrush(clear) { Stretch = Stretch.Fill };
                    brush.Freeze();
                    _shadedArtwork ??= front.Fill;
                    ShowBrush(brush);
                    Filled?.Invoke();
                }
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
                // The shaded artwork already there does instead.
                Program.Log($"The resting artwork could not be made: {ex.Message}");
            }
        }

        if (rest != _restCount || !_pauseTrailer || _trailer is not { } trailer)
        {
            return;
        }

        FadeVideo(0, RestFadeTime, () =>
        {
            if (rest == _restCount)
            {
                trailer.Pause();
                StopRendering();
                video.Visibility = videoShade.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void StopSlides()
    {
        _slides?.Cancel();
        _slides?.Dispose();
        _slides = null;
        _covered = false;
    }

    /// <summary>
    /// Fills the resting screen with one installed game's artwork after another. A trailer the player chose
    /// to keep playing is left on.
    /// </summary>
    private async Task SlideAsync(TimeSpan every, CancellationToken stopped)
    {
        var games = state.Shown(false).Where(t => t is { IsInstalled: true, IsApp: false }).ToList();
        var queue = new Queue<GameTile>(IdleClock.After(games, games.FindIndex(t => t.Game.Key == _key)));

        try
        {
            while (queue.Count > 1)
            {
                await Task.Delay(every, stopped);
                if (_trailer is not null && !_pauseTrailer)
                {
                    continue;
                }

                var (width, height) = Pixels();
                (width, height) = Backdrops.CapSize(width, height);

                // A game with no artwork is dropped, and the next one tried at once.
                while (queue.TryDequeue(out var tile))
                {
                    var picture = await Task.Run(async () =>
                    {
                        var card = (await Wallpapers.FindAsync(tile.Game) ?? await Artwork.FindAsync(tile.Game)) is { } path
                            ? Backdrops.Card(path, width, height)
                            : null;

                        // As for the library's own backgrounds: decoding leaves buffers only a collection frees.
                        GC.Collect();
                        return card;
                    });
                    if (stopped.IsCancellationRequested)
                    {
                        return;
                    }

                    if (picture is null)
                    {
                        continue;
                    }

                    queue.Enqueue(tile);
                    var brush = new ImageBrush(picture) { Stretch = Stretch.Fill };
                    brush.Freeze();
                    _covered = true;
                    _shadedArtwork ??= front.Fill;
                    ShowBrush(brush, SlideFadeTime);
                    Filled?.Invoke();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Woken.
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"The resting artwork stopped changing: {ex.Message}");
        }
    }

    private void FadeVideo(double to, Duration time, Action? done)
    {
        var fade = new DoubleAnimation(video.Opacity, to, time) { FillBehavior = FillBehavior.Stop };
        if (done is not null)
        {
            fade.Completed += (_, _) => done();
        }

        video.Opacity = videoShade.Opacity = to;
        video.BeginAnimation(UIElement.OpacityProperty, fade);
        videoShade.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void StartRendering()
    {
        if (!_trailerRendering)
        {
            _trailerRendering = true;
            CompositionTarget.Rendering += OnTrailerRender;
        }
    }

    private void StopRendering()
    {
        if (_trailerRendering)
        {
            _trailerRendering = false;
            CompositionTarget.Rendering -= OnTrailerRender;
        }
    }

    /// <summary>Lets go of the background while a game is in front, along with the rest of the memory.</summary>
    public void Clear()
    {
        StopSlides();
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _key = null;
        StopAnimation();
        StopVideo();
        HideDownloadProgress();

        foreach (var layer in new[] { back, front })
        {
            layer.BeginAnimation(UIElement.OpacityProperty, null);
            layer.Opacity = 0;
            layer.Fill = null;
        }
    }

    private void StopAnimation()
    {
        _animationGeneration++;
        _animationTimer?.Stop();
        _animationTimer = null;
        _decodingFrame = false;
        _animationTarget = null;
        _animation?.Dispose();
        _animation = null;
    }

    private static double Shade(ColourStrength strength) => strength switch
    {
        ColourStrength.Subtle => 1,
        ColourStrength.Strong => 0.55,
        _ => 0.7
    };

    private async Task LoadAsync(GameTile tile, CancellationToken superseded)
    {
        try
        {
            await Task.Delay(SettleDelay, superseded);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Games not installed have no artwork on the device, so each one's would be fetched as the focus
        // passes, which made moving through Ready to install slow. Their colours are shown instead; the user
        // asked for this on 2026-11-14.
        var background = options.Background is BackgroundKind.Artwork or BackgroundKind.AnimatedArtwork or BackgroundKind.Trailer
            && !tile.IsInstalled
            ? BackgroundKind.Colours
            : options.Background;
        var blur = options.Blur;
        var (width, height) = Pixels();
        var (from, to) = tile.BackdropColours;
        var shade = Shade(options.Strength);

        if (background == BackgroundKind.AnimatedArtwork && (Artwork.IsAnimatedDue(tile.Game) || Artwork.IsDue(tile.Game)))
        {
            ShowFetchingArtwork();
        }

        if (background == BackgroundKind.AnimatedArtwork)
        {
            var animSetup = await Task.Run(async () =>
            {
                if (await Artwork.FindAnimatedAsync(tile.Game) is not { } animPath)
                {
                    return ((AnimatedBackdrop, byte[], int)?)null;
                }

                var anim = AnimatedBackdrop.Open(animPath, width, height, blur, from, to, shade);
                if (anim is null)
                {
                    return null;
                }

                if (superseded.IsCancellationRequested)
                {
                    anim.Dispose();
                    return null;
                }

                var initial = anim.InitialFullFrame(out var firstDelayMs);
                return (anim, initial, firstDelayMs);
            });

            if (animSetup is { } ready)
            {
                if (superseded.IsCancellationRequested)
                {
                    ready.Item1.Dispose();
                    return;
                }

                ShowAnimated(ready.Item1, ready.Item2, ready.Item3);
                return;
            }
        }

        // A full screen wallpaper takes the banner's place. One not yet on disk is fetched after the banner is
        // up, so a first visit to a game is not left waiting.
        var wallpaper = background == BackgroundKind.Artwork ? Wallpapers.Cached(tile.Game) : default;

        if (background is BackgroundKind.Artwork or BackgroundKind.Trailer && wallpaper.Path is null && Artwork.IsDue(tile.Game))
        {
            ShowFetchingArtwork();
        }

        // Built at the screen's own size off the UI thread, so showing it is only a copy.
        var backdrop = await Task.Run(async () =>
        {
            if (background == BackgroundKind.Plain)
            {
                return null;
            }

            if (background is BackgroundKind.Artwork or BackgroundKind.AnimatedArtwork or BackgroundKind.Trailer
                && (wallpaper.Path ?? await Artwork.FindAsync(tile.Game)) is { } path
                && Backdrops.FromArtwork(path, width, height, blur, from, to, shade) is { } artwork)
            {
                // Decoding artwork (up to 4K) leaves tens of MB of buffers behind, some of them outside
                // the managed heap where only a collection frees them. Left alone they pile up with
                // every game passed, in a process that is meant to stay small.
                GC.Collect();
                return artwork;
            }

            return Backdrops.Gradient(from, to, width, height, shade);
        });

        if (superseded.IsCancellationRequested)
        {
            return;
        }

        Show(backdrop);
        HoldIfResting();

        if (wallpaper.Due)
        {
            ShowFetchingArtwork();
            var late = await Task.Run(async () => await Wallpapers.FindAsync(tile.Game) is { } path
                ? Backdrops.FromArtwork(path, width, height, blur, from, to, shade)
                : null);
            if (superseded.IsCancellationRequested)
            {
                return;
            }

            HideDownloadProgress();
            if (late is not null)
            {
                Show(late);
                HoldIfResting();
            }
        }

        if (background == BackgroundKind.Trailer)
        {
            try
            {
                var trailerPath = await Task.Run(
                    () => Trailers.FindAsync(tile.Game, superseded, fraction => UpdateDownloadProgress(fraction, superseded)),
                    superseded);
                if (superseded.IsCancellationRequested || trailerPath is null)
                {
                    return;
                }

                var trailer = await Task.Run(() => TrailerBackdrop.Open(trailerPath), superseded);
                if (trailer is null)
                {
                    return;
                }

                if (superseded.IsCancellationRequested)
                {
                    trailer.Dispose();
                    return;
                }

                ShowTrailer(trailer, shade);
            }
            finally
            {
                if (!superseded.IsCancellationRequested)
                {
                    HideDownloadProgress();
                }
            }
        }
    }

    /// <summary>The backdrop layer's size in real pixels, which is what the picture is made at.</summary>
    private (int Width, int Height) Pixels()
    {
        var toDevice = PresentationSource.FromVisual(front)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        var width = (int)Math.Round(front.ActualWidth * toDevice.M11);
        var height = (int)Math.Round(front.ActualHeight * toDevice.M22);

        // Before the first layout pass there is no size yet; any sensible one will do until the next.
        return width > 0 && height > 0 ? (width, height) : (1920, 1080);
    }

    /// <summary>
    /// Fades the new background in over the old, which stays solid underneath: one see-through layer
    /// costs far less to draw than two. Null fades to the plain background.
    /// </summary>
    private void Show(ImageSource? backdrop)
    {
        StopAnimation();
        StopVideo();
        HideDownloadProgress();

        Brush? brush = null;
        if (backdrop is not null)
        {
            brush = new ImageBrush(backdrop) { Stretch = Stretch.Fill };
            brush.Freeze();
        }

        RenderOptions.SetBitmapScalingMode(back, RenderOptions.GetBitmapScalingMode(front));
        RenderOptions.SetBitmapScalingMode(front, BitmapScalingMode.NearestNeighbor);
        ShowBrush(brush);
    }

    private void ShowAnimated(AnimatedBackdrop animation, byte[] initialPixels, int firstDelayMs)
    {
        StopAnimation();
        StopVideo();
        HideDownloadProgress();

        var wb = new WriteableBitmap(animation.Width, animation.Height, 96, 96, PixelFormats.Bgr32, null);
        wb.WritePixels(new Int32Rect(0, 0, animation.Width, animation.Height), initialPixels, animation.Width * 4, 0);

        // Not frozen so WritePixels updates are reflected directly in the brush.
        var brush = new ImageBrush(wb) { Stretch = Stretch.Fill };

        RenderOptions.SetBitmapScalingMode(back, RenderOptions.GetBitmapScalingMode(front));
        RenderOptions.SetBitmapScalingMode(front, BitmapScalingMode.LowQuality);
        ShowBrush(brush);

        _animation = animation;
        _animationTarget = wb;
        var generation = _animationGeneration;

        _animationTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(firstDelayMs),
            DispatcherPriority.Background,
            (_, _) => OnAnimationTick(generation),
            front.Dispatcher);
        _animationTimer.Start();
    }

    private async void OnAnimationTick(int generation)
    {
        if (generation != _animationGeneration || _decodingFrame || _covered || _animation is null || _animationTarget is null || !navigation.InFront)
        {
            return;
        }

        _decodingFrame = true;
        _animationTimer?.Stop();

        var anim = _animation;
        var target = _animationTarget;

        try
        {
            var result = await Task.Run(() => anim.AdvanceFrame());

            if (generation != _animationGeneration || !ReferenceEquals(_animationTarget, target))
            {
                return;
            }

            if (result is { } next)
            {
                target.WritePixels(new Int32Rect(0, anim.FirstRow, anim.Width, anim.PictureHeight), next.BandPixels, anim.Width * 4, 0);
                if (_animationTimer is not null)
                {
                    _animationTimer.Interval = TimeSpan.FromMilliseconds(next.DelayMs);
                    _animationTimer.Start();
                }
            }
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Animated backdrop frame failed: {ex.Message}");
        }
        finally
        {
            if (generation == _animationGeneration)
            {
                _decodingFrame = false;
            }
        }
    }

    private void ShowBrush(Brush? brush, Duration? over = null)
    {
        var previous = front.Fill;
        var previousOpacity = front.Opacity;
        if (brush is null && previous is null)
        {
            return;
        }

        back.BeginAnimation(UIElement.OpacityProperty, null);
        front.BeginAnimation(UIElement.OpacityProperty, null);

        if (brush is null)
        {
            // Nothing new to show: the old one fades away on the back layer from its current opacity.
            front.Fill = null;
            front.Opacity = 0;
            back.Fill = previous;
            back.BeginAnimation(UIElement.OpacityProperty, Fade(previousOpacity, 0, () => back.Fill = null, over));
            return;
        }

        back.Fill = previous;
        back.Opacity = previous is null ? 0 : previousOpacity;
        front.Fill = brush;

        // Once the new one is solid the old one is covered, and can go.
        front.BeginAnimation(UIElement.OpacityProperty, Fade(0, 1, () =>
        {
            if (ReferenceEquals(front.Fill, brush))
            {
                back.Fill = null;
                back.Opacity = 0;
            }
        }, over));
    }

    private void ShowTrailer(TrailerBackdrop trailer, double shade)
    {
        StopAnimation();
        StopVideo();
        HideDownloadProgress();

        var wb = new WriteableBitmap(trailer.Width, trailer.Height, 96, 96, PixelFormats.Bgr32, null);
        trailer.CopyInitialFrame(wb);

        video.Fill = new ImageBrush(wb) { Stretch = Stretch.UniformToFill };
        videoShade.Fill = BuildVideoShadeBrush(shade);

        video.BeginAnimation(UIElement.OpacityProperty, null);
        videoShade.BeginAnimation(UIElement.OpacityProperty, null);
        video.Opacity = 0;
        videoShade.Opacity = 0;
        video.Visibility = Visibility.Visible;
        videoShade.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation(0, 1, FadeTime) { FillBehavior = FillBehavior.Stop };
        video.BeginAnimation(UIElement.OpacityProperty, fade);
        videoShade.BeginAnimation(UIElement.OpacityProperty, fade);
        video.Opacity = 1;
        videoShade.Opacity = 1;

        _trailer = trailer;
        _trailerTarget = wb;
        StartRendering();

        // Arrived while the library rests: it fades straight back out to the artwork.
        HoldIfResting();
    }

    private void StopVideo()
    {
        StopRendering();
        _shadedArtwork = null;
        _covered = false;
        _trailer?.Dispose();
        _trailer = null;
        _trailerTarget = null;

        video.BeginAnimation(UIElement.OpacityProperty, null);
        videoShade.BeginAnimation(UIElement.OpacityProperty, null);
        video.Opacity = 0;
        videoShade.Opacity = 0;
        video.Visibility = Visibility.Collapsed;
        videoShade.Visibility = Visibility.Collapsed;
        video.Fill = null;
        videoShade.Fill = null;
        HideDownloadProgress();
    }

    private void ShowFetchingArtwork()
    {
        if (trailerProgress is null)
        {
            return;
        }

        trailerProgress.Icon.Text = "\uEB9F";
        trailerProgress.Text.Text = "Fetching artwork\u2026";
        trailerProgress.Track.Visibility = Visibility.Collapsed;
        trailerProgress.Pill.Visibility = Visibility.Visible;
    }

    private void UpdateDownloadProgress(double? fraction, CancellationToken superseded)
    {
        if (trailerProgress is null || superseded.IsCancellationRequested)
        {
            return;
        }

        if (!front.Dispatcher.CheckAccess())
        {
            front.Dispatcher.BeginInvoke(() => UpdateDownloadProgress(fraction, superseded));
            return;
        }

        if (superseded.IsCancellationRequested)
        {
            return;
        }

        trailerProgress.Icon.Text = "\uE714";
        trailerProgress.Pill.Visibility = Visibility.Visible;
        if (fraction is null)
        {
            trailerProgress.Text.Text = "Finding trailer…";
            trailerProgress.Track.Visibility = Visibility.Collapsed;
            trailerProgress.Fill.Width = 0;
            return;
        }

        var clamped = Math.Clamp(fraction.Value, 0.0, 1.0);
        var pct = (int)Math.Round(clamped * 100);
        trailerProgress.Text.Text = $"Downloading trailer… {pct}%";
        trailerProgress.Track.Visibility = Visibility.Visible;
        trailerProgress.Fill.Width = Math.Round(trailerProgress.Track.Width * clamped);
    }

    private void HideDownloadProgress()
    {
        if (trailerProgress is null)
        {
            return;
        }

        trailerProgress.Pill.Visibility = Visibility.Collapsed;
        trailerProgress.Track.Visibility = Visibility.Collapsed;
        trailerProgress.Fill.Width = 0;
    }

    private void OnTrailerRender(object? sender, EventArgs e)
    {
        if (_trailer is { } trailer && _trailerTarget is { } target)
        {
            trailer.TryCopyLatestFrame(target);
        }
    }

    private static LinearGradientBrush BuildVideoShadeBrush(double shade)
    {
        var topAlpha = (byte)Math.Clamp(Math.Round(110 + (1.0 - shade) * 80), 80, 220);
        var midAlpha = (byte)Math.Clamp(Math.Round(150 + (1.0 - shade) * 70), 110, 235);
        var botAlpha = (byte)Math.Clamp(Math.Round(225 + (1.0 - shade) * 25), 200, 250);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(topAlpha, 0x0F, 0x11, 0x15), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(midAlpha, 0x0F, 0x11, 0x15), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(botAlpha, 0x0F, 0x11, 0x15), 1.0));
        brush.Freeze();
        return brush;
    }

    private static DoubleAnimation Fade(double from, double to, Action done, Duration? over = null)
    {
        var fade = new DoubleAnimation(from, to, over ?? FadeTime);

        // Software rendering redraws the whole window for each step, so take fewer of them.
        Timeline.SetDesiredFrameRate(fade, 30);
        fade.Completed += (_, _) => done();
        return fade;
    }
}
