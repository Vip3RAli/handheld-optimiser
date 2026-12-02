using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// The stats screen's window: it fills the handheld's panel with the time, a row of badges (Power mode, RAM,
/// Wi-Fi, battery, Battery Care), an optional Now Playing music strip, and six tiles, each an icon, a name,
/// a big value and a thin line that fills with it. It is drawn at 1280 by 720 and scaled to the panel,
/// whatever its size and scaling. It never takes the keyboard or the controller from the game, and is not in
/// the taskbar or Alt+Tab.
/// </summary>
internal sealed partial class ScreenStatsWindow : Window
{
    private const int ExStyle = -20;
    private const int ExToolWindow = 0x00000080;
    private const int ExNoActivate = 0x08000000;

    private static readonly nint TopMost = -1;
    private const uint NoActivate = 0x0010;
    private const uint ShowWindowFlag = 0x0040;

    // A hairline: thinner than a pixel of the 720p drawing, so it reads as a faint, exact rule.
    private const double Hairline = 0.5;
    private const double TileWidth = (ScreenStatsLayout.PanelWidth - 96) / 3.0;

    // The battery's picture: how wide its inside is when full.
    private const double BatteryInside = 27;

    private static readonly HttpClient ArtHttp = HttpClients.Create(TimeSpan.FromSeconds(10), useCookies: false, addUserAgent: true);

    // Names and the clock in a geometric face, values in a fixed width one so digits do not shift as they change.
    private static readonly FontFamily Geometric = new("Bahnschrift, Segoe UI");
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    // Dark translucent glass over black or a custom photo.
    private static readonly Brush WindowFill = Frozen(Color.FromRgb(0x08, 0x0A, 0x0D));
    private static readonly Brush CardFill = Frozen(Color.FromArgb(0xB8, 0x0C, 0x10, 0x16));
    private static readonly Brush CardEdge = Frozen(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Rule = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Track = Frozen(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Dim = Frozen(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));

    // The one accent, a quiet jade, for what is live and for the frame rate. Amber and red are for heat and a low battery.
    private static readonly Brush Jade = Frozen(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x9C, 0xA3, 0xAF));
    private static readonly Brush ValueBrush = Frozen(Color.FromRgb(0xF3, 0xF4, 0xF6));
    private static readonly Brush UnitBrush = Frozen(Color.FromRgb(0x6B, 0x72, 0x80));

    // Words outside the tiles: crisp off-white with a subtle shadow on dark backgrounds, dark ink on light backgrounds.
    private static readonly Brush SoftWhite = Frozen(Color.FromRgb(0xEB, 0xEF, 0xF5));
    private static readonly Brush DarkInk = Frozen(Color.FromRgb(0x11, 0x18, 0x27));
    private static readonly Brush DarkSoftInk = Frozen(Color.FromRgb(0x1F, 0x29, 0x37));
    private static readonly Brush DarkRule = Frozen(Color.FromArgb(0x38, 0x00, 0x00, 0x00));
    private static readonly Brush LightBgCardFill = Frozen(Color.FromArgb(0xD4, 0x0A, 0x0E, 0x14));
    private static readonly Brush LightBgCardEdge = Frozen(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
    private static readonly Brush LightBgLabelBrush = Frozen(Color.FromRgb(0xD1, 0xD5, 0xDB));
    private static readonly Brush LightBgUnitBrush = Frozen(Color.FromRgb(0xB4, 0xBC, 0xC8));
    private static readonly Brush WarmBrush = Frozen(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly Brush HotBrush = Frozen(Color.FromRgb(0xF8, 0x71, 0x71));

    private static readonly BlurEffect SoftBlur = FrozenEffect(new BlurEffect { Radius = 18 });
    private static readonly DropShadowEffect ClockShadow = FrozenEffect(new DropShadowEffect
    {
        BlurRadius = 12,
        ShadowDepth = 2,
        Opacity = 0.75,
        Color = Colors.Black
    });
    private static readonly DropShadowEffect LightClockShadow = FrozenEffect(new DropShadowEffect
    {
        BlurRadius = 10,
        ShadowDepth = 0,
        Opacity = 0.7,
        Color = Colors.White
    });
    private static readonly Brush TopVignetteBrush = FrozenGradient(
        Color.FromArgb(0xA6, 0x00, 0x00, 0x00), Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0.34);

    // The icons, each drawn in a 24 by 24 square with a thin line. One for each tile, in the tiles' order:
    // a target, a bolt, a thermometer, a chip, a graphics card and a memory stick.
    private static readonly Geometry[] TileIcons =
    [
        Outline(new EllipseGeometry(new Point(12, 12), 8, 8), new EllipseGeometry(new Point(12, 12), 3, 3),
            Geometry.Parse("M12,1.5 V5 M12,19 V22.5 M1.5,12 H5 M19,12 H22.5")),
        Outline(Geometry.Parse("M13.5,2 L5,13.5 H11.5 L10.5,22 L19,10.5 H12.5 Z")),
        Outline(Geometry.Parse("M9.5,5 A2.5,2.5 0 0 1 14.5,5 V13.2 A5,5 0 1 1 9.5,13.2 Z M12,9 V15"),
            new EllipseGeometry(new Point(12, 17), 1.6, 1.6)),
        Outline(new RectangleGeometry(new Rect(5.5, 5.5, 13, 13), 2, 2), new RectangleGeometry(new Rect(9.5, 9.5, 5, 5), 0.8, 0.8),
            Geometry.Parse("M9,2 V5.5 M15,2 V5.5 M9,18.5 V22 M15,18.5 V22 M2,9 H5.5 M2,15 H5.5 M18.5,9 H22 M18.5,15 H22")),
        Outline(new RectangleGeometry(new Rect(4.5, 6.5, 18, 10.5), 2, 2), new EllipseGeometry(new Point(16, 11.75), 3, 3),
            Geometry.Parse("M1.5,4.5 V20 M7,20 H13 M8.5,10 V13.5")),
        Outline(new RectangleGeometry(new Rect(3, 6.5, 18, 11), 2, 2),
            Geometry.Parse("M7.5,10 V14 M12,10 V14 M16.5,10 V14 M7.5,6.5 V4.5 M12,6.5 V4.5 M16.5,6.5 V4.5 M7.5,17.5 V19.5 M12,17.5 V19.5 M16.5,17.5 V19.5"))
    ];

    private static readonly Geometry BoltIcon = TileIcons[1];
    private static readonly Geometry ShieldIcon = Outline(
        Geometry.Parse("M12,2.5 L19.5,5.5 V11 C19.5,16 16,19.8 12,21.5 C8,19.8 4.5,16 4.5,11 V5.5 Z M8.8,11.8 L11.2,14.2 L15.4,9.6"));
    private static readonly Geometry MusicIcon = Outline(
        Geometry.Parse("M9.5,17.5 V6 L18.5,4 V15.5"),
        new EllipseGeometry(new Point(7.5, 17.5), 2.2, 1.8),
        new EllipseGeometry(new Point(16.5, 15.5), 2.2, 1.8));

    private readonly TextBlock _clock = Text(Geometric, 128, FontWeights.Light, ValueBrush);
    private readonly TextBlock _period = Text(Geometric, 30, FontWeights.SemiBold, SoftWhite);
    private readonly TextBlock _date = Text(Geometric, 21, FontWeights.SemiBold, SoftWhite);

    private readonly Rectangle[] _wifiBars = new Rectangle[4];
    private readonly Border _wifiBadge;
    private readonly Border _batteryFill = new() { CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Path _batteryBolt = Glyph(BoltIcon, Jade, 18);
    private readonly Path _batteryCareIcon = Glyph(ShieldIcon, Jade, 18);
    private readonly TextBlock _batteryText = Text(Mono, 17, FontWeights.Normal, ValueBrush);
    private readonly Border _batteryBadge;

    private readonly Image _musicArt = new() { Stretch = Stretch.UniformToFill };
    private readonly Path _musicArtFallback = Glyph(MusicIcon, Jade, 44);
    private readonly TextBlock _musicTitle = Text(Geometric, 28, FontWeights.SemiBold, ValueBrush);
    private readonly TextBlock _musicArtist = Text(Geometric, 19, FontWeights.Normal, LabelBrush);
    private readonly Border _musicStrip;

    private readonly TileParts[] _tiles = new TileParts[6];
    private readonly Border _headerRule = new() { Height = Hairline, Margin = new Thickness(32, 0, 32, 0), VerticalAlignment = VerticalAlignment.Bottom, Background = Rule };

    private readonly Image _photoImage = new()
    {
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
    private readonly Rectangle _dimScrim = new() { Fill = Brushes.Black, Opacity = 0, Visibility = Visibility.Collapsed };
    private readonly Rectangle _topVignette = new() { Fill = TopVignetteBrush, Visibility = Visibility.Collapsed };

    private string? _loadedPhotoPath;
    private double _photoTopLuma;
    private double _photoOverallLuma;
    private int _lastDim = -1;
    private bool? _lastBlur;
    private bool? _lastLightHeader;
    private bool? _lastLightCards;
    private string? _loadedArtUrl;
    private ScreenRect? _placed;

    public ScreenStatsWindow()
    {
        Title = "Handheld Optimiser - Docked HUD";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = WindowFill;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Cursor = System.Windows.Input.Cursors.None;

        _clock.Effect = ClockShadow;
        _period.Effect = ClockShadow;
        _date.Effect = ClockShadow;

        _wifiBadge = Badge(WifiBars());
        _batteryBadge = Badge(BatteryPicture(), _batteryBolt, _batteryCareIcon, _batteryText);
        _musicStrip = BuildMusicStrip();

        var page = new Grid { Width = ScreenStatsLayout.PanelWidth, Height = ScreenStatsLayout.PanelHeight };
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(188) });
        page.RowDefinitions.Add(new RowDefinition());
        page.RowDefinitions.Add(new RowDefinition());
        for (var column = 0; column < 3; column++)
        {
            page.ColumnDefinitions.Add(new ColumnDefinition());
        }

        var header = Header();
        Grid.SetColumnSpan(header, 3);
        page.Children.Add(header);

        Grid.SetColumnSpan(_headerRule, 3);
        page.Children.Add(_headerRule);

        // Two rows of three tiles under it.
        for (var i = 0; i < _tiles.Length; i++)
        {
            var tile = Tile(i);
            // The three columns are equal, so the middle tile takes the two gaps and all three come out the same width.
            tile.Margin = new Thickness(i % 3 == 0 ? 32 : i % 3 == 1 ? 16 : 0, i < 3 ? 18 : 8, i % 3 == 2 ? 32 : i % 3 == 1 ? 16 : 0, i < 3 ? 8 : 28);
            Grid.SetRow(tile, 1 + i / 3);
            Grid.SetColumn(tile, i % 3);
            page.Children.Add(tile);
        }

        // Custom photo (if any), dimming scrim, and top gradient vignette sit behind the scaled 720p layout.
        RenderOptions.SetBitmapScalingMode(_photoImage, BitmapScalingMode.HighQuality);
        var back = new Grid();
        back.Children.Add(_photoImage);
        back.Children.Add(_dimScrim);
        back.Children.Add(_topVignette);
        back.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = page });
        Content = back;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
    }

    /// <summary>Applies the custom photo (or plain black when null), dimming level, and optional soft blur.</summary>
    public void SetBackdrop(string? photoPath, int dimPercent, bool blur)
    {
        var normalized = string.IsNullOrWhiteSpace(photoPath) ? null : photoPath;
        if (!string.Equals(normalized, _loadedPhotoPath, StringComparison.OrdinalIgnoreCase))
        {
            _loadedPhotoPath = normalized;
            BitmapImage? decoded = null;
            _photoTopLuma = 0;
            _photoOverallLuma = 0;
            if (normalized is not null && File.Exists(normalized))
            {
                try
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(normalized, UriKind.Absolute);
                    bitmap.DecodePixelWidth = ScreenStatsLayout.PanelWidth;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    decoded = bitmap;
                    (_photoTopLuma, _photoOverallLuma) = SamplePhotoLuminance(bitmap);
                }
                catch
                {
                    decoded = null;
                    _photoTopLuma = 0;
                    _photoOverallLuma = 0;
                }
            }

            _photoImage.Source = decoded;
            _photoImage.Visibility = decoded is null ? Visibility.Collapsed : Visibility.Visible;
        }

        var hasPhoto = _photoImage.Source is not null;
        var overlayVisibility = hasPhoto ? Visibility.Visible : Visibility.Collapsed;
        if (_dimScrim.Visibility != overlayVisibility)
        {
            _dimScrim.Visibility = overlayVisibility;
        }

        var clampedDim = Math.Clamp(dimPercent, 0, 90);
        if (_lastDim != clampedDim)
        {
            _lastDim = clampedDim;
            _dimScrim.Opacity = clampedDim / 100.0;
        }

        if (_lastBlur != blur)
        {
            _lastBlur = blur;
            _photoImage.Effect = blur ? SoftBlur : null;
        }

        var lightHeader = hasPhoto && ScreenStatsLayout.IsLightBackground(_photoTopLuma, clampedDim);
        var lightCards = hasPhoto && ScreenStatsLayout.IsLightBackground(_photoOverallLuma, clampedDim);
        var vignetteVisibility = hasPhoto && !lightHeader ? Visibility.Visible : Visibility.Collapsed;
        if (_topVignette.Visibility != vignetteVisibility)
        {
            _topVignette.Visibility = vignetteVisibility;
        }

        ApplyAdaptiveTone(lightHeader, lightCards);
    }

    /// <summary>Shows or hides the Now Playing card in the header.</summary>
    public void ShowMusic(StatsMusic? music)
    {
        if (music is null || string.IsNullOrWhiteSpace(music.Title))
        {
            if (_musicStrip.Visibility != Visibility.Collapsed)
            {
                _musicStrip.Visibility = Visibility.Collapsed;
            }

            return;
        }

        _musicTitle.Text = music.Title;
        _musicArtist.Text = music.Artist;
        _musicArtist.Visibility = string.IsNullOrWhiteSpace(music.Artist) ? Visibility.Collapsed : Visibility.Visible;

        var normalizedUrl = NormalizeArtUrl(music.ArtUrl);
        if (!string.Equals(normalizedUrl, _loadedArtUrl, StringComparison.Ordinal))
        {
            _loadedArtUrl = normalizedUrl;
            _musicArt.Source = null;
            _musicArt.Visibility = Visibility.Collapsed;
            _musicArtFallback.Visibility = Visibility.Visible;

            if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                _ = LoadAlbumArtAsync(normalizedUrl!, uri);
            }
        }

        if (_musicStrip.Visibility != Visibility.Visible)
        {
            _musicStrip.Visibility = Visibility.Visible;
        }
    }

    private static string? NormalizeArtUrl(string? url)
    {
        var trimmed = url?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.StartsWith("//", StringComparison.Ordinal) ? "https:" + trimmed : trimmed;
    }

    private async Task LoadAlbumArtAsync(string url, Uri uri)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/*;q=0.8");
            using var response = await ArtHttp.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return;
            }

            var art = new BitmapImage();
            art.BeginInit();
            art.StreamSource = new MemoryStream(bytes);
            art.DecodePixelWidth = 240;
            art.CacheOption = BitmapCacheOption.OnLoad;
            art.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            art.EndInit();
            art.Freeze();

            await Dispatcher.BeginInvoke(() =>
            {
                if (!string.Equals(_loadedArtUrl, url, StringComparison.Ordinal))
                {
                    return;
                }

                _musicArt.Source = art;
                _musicArt.Visibility = Visibility.Visible;
                _musicArtFallback.Visibility = Visibility.Collapsed;
            });
        }
        catch (Exception ex)
        {
            Program.Log($"Docked HUD album art could not be loaded: {ex.Message}");
        }
    }

    private static (double Top, double Overall) SamplePhotoLuminance(BitmapSource source)
    {
        try
        {
            var bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var width = bgra.PixelWidth;
            var height = bgra.PixelHeight;
            var stride = width * 4;
            if (width <= 0 || height <= 0)
            {
                return (0, 0);
            }

            var pixels = new byte[height * stride];
            bgra.CopyPixels(pixels, stride, 0);
            return (ScreenStatsLayout.AverageLuminance(pixels, width, height, stride, 0.28),
                ScreenStatsLayout.AverageLuminance(pixels, width, height, stride, 1.0));
        }
        catch
        {
            return (0, 0);
        }
    }

    private void ApplyAdaptiveTone(bool lightHeader, bool lightCards)
    {
        if (_lastLightHeader != lightHeader)
        {
            _lastLightHeader = lightHeader;
            _clock.Foreground = lightHeader ? DarkInk : ValueBrush;
            _period.Foreground = lightHeader ? DarkSoftInk : SoftWhite;
            _date.Foreground = lightHeader ? DarkSoftInk : SoftWhite;
            var shadow = lightHeader ? LightClockShadow : ClockShadow;
            _clock.Effect = shadow;
            _period.Effect = shadow;
            _date.Effect = shadow;
            _headerRule.Background = lightHeader ? DarkRule : Rule;
        }

        if (_lastLightCards != lightCards)
        {
            _lastLightCards = lightCards;
            var fill = lightCards ? LightBgCardFill : CardFill;
            var edge = lightCards ? LightBgCardEdge : CardEdge;
            var label = lightCards ? LightBgLabelBrush : LabelBrush;
            var unit = lightCards ? LightBgUnitBrush : UnitBrush;

            _musicStrip.Background = fill;
            _musicStrip.BorderBrush = edge;
            _wifiBadge.Background = fill;
            _wifiBadge.BorderBrush = edge;
            _batteryBadge.Background = fill;
            _batteryBadge.BorderBrush = edge;

            for (var i = 0; i < _tiles.Length; i++)
            {
                var parts = _tiles[i];
                parts.Card.Background = fill;
                parts.Card.BorderBrush = edge;
                if (i != 0)
                {
                    parts.Icon.Stroke = label;
                    parts.Label.Foreground = label;
                }

                parts.Caption.Foreground = unit;
                parts.Unit.Foreground = unit;
                parts.SecondaryUnit.Foreground = unit;
            }
        }
    }

    /// <summary>Shows this second's readings, the badges and the time.</summary>
    public void ShowReadings(IReadOnlyList<StatTile> tiles, StatsHeader header, DateTime now)
    {
        var culture = CultureInfo.CurrentCulture;
        _clock.Text = ScreenStatsLayout.ClockTime(now, culture);
        _period.Text = ScreenStatsLayout.ClockPeriod(now, culture);
        _date.Text = Spaced(ScreenStatsLayout.Date(now, culture));
        ShowBadges(header);

        for (var i = 0; i < _tiles.Length && i < tiles.Count; i++)
        {
            var parts = _tiles[i];
            var tile = tiles[i];
            var tone = tile.Tone switch
            {
                StatTone.Hot => HotBrush,
                StatTone.Warm => WarmBrush,
                _ => null
            };

            parts.Label.Text = Spaced(tile.Label);
            parts.Caption.Text = Spaced(tile.Caption);
            parts.Value.Text = tile.Value;
            parts.Unit.Text = tile.Unit;
            parts.Value.Foreground = tone ?? (i == 0 ? Jade : ValueBrush);

            var hasSecondary = tile.SecondaryValue.Length > 0;
            parts.Value.FontSize = hasSecondary ? 74 : 104;
            parts.Unit.FontSize = hasSecondary ? 26 : 34;
            parts.Unit.Margin = hasSecondary ? new Thickness(6, 0, 0, 14) : new Thickness(12, 0, 0, 21);
            parts.SecondaryDivider.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            parts.SecondaryValue.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            parts.SecondaryUnit.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            parts.SecondaryValue.Text = tile.SecondaryValue;
            parts.SecondaryUnit.Text = tile.SecondaryUnit;

            // The line under the value: two columns sharing its width, the first as wide as the reading is far along.
            var fraction = tile.Fraction ?? 0;
            parts.Filled.Width = new GridLength(fraction, GridUnitType.Star);
            parts.Empty.Width = new GridLength(1 - fraction, GridUnitType.Star);
            parts.Fill.Background = tone ?? Jade;
            parts.Line.Visibility = tile.Fraction is null ? Visibility.Hidden : Visibility.Visible;
        }
    }

    /// <summary>Shows the window over this part of the desktop, in pixels: the Ally's panel.</summary>
    public void ShowOn(ScreenRect bounds)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (_placed != bounds || !IsVisible)
        {
            // Placed before it shows, so it never flashes up on the monitor first.
            SetWindowPos(handle, TopMost, bounds.X, bounds.Y, bounds.Width, bounds.Height, NoActivate);
            _placed = bounds;
        }

        if (!IsVisible)
        {
            Show();
        }

        // Kept on top of its screen, and where it was put, should Windows move it as the screens change.
        SetWindowPos(handle, TopMost, bounds.X, bounds.Y, bounds.Width, bounds.Height, NoActivate | ShowWindowFlag);
    }

    /// <summary>Hides the window while there is no panel for it, as when undocked.</summary>
    public void HideAway()
    {
        if (IsVisible)
        {
            Hide();
        }

        _placed = null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // It never takes the keyboard or the controller, and stays out of the taskbar and Alt+Tab.
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtrW(handle, ExStyle);
        SetWindowLongPtrW(handle, ExStyle, style | ExToolWindow | ExNoActivate);
    }

    /// <summary>
    /// The top of the screen: the time with its small "pm" over the date at the left, and the badges at the
    /// right. The line under the badges saying the readings were live was taken away, as the player found the
    /// corner busy (2026-11-13).
    /// </summary>
    private Grid Header()
    {
        _period.VerticalAlignment = VerticalAlignment.Top;
        _period.Margin = new Thickness(10, 30, 0, 0);
        var time = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-6, 0, 0, 0) };
        time.Children.Add(_clock);
        time.Children.Add(_period);

        _date.Margin = new Thickness(2, -12, 0, 0);
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(time);
        left.Children.Add(_date);

        var badges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16, 22, 16, 0)
        };
        badges.Children.Add(_wifiBadge);
        badges.Children.Add(_batteryBadge);

        var header = new Grid { Margin = new Thickness(36, 8, 32, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(left, 0);
        Grid.SetColumn(badges, 1);
        Grid.SetColumn(_musicStrip, 2);
        header.Children.Add(left);
        header.Children.Add(badges);
        header.Children.Add(_musicStrip);
        return header;
    }

    private Border BuildMusicStrip()
    {
        _musicArtFallback.HorizontalAlignment = HorizontalAlignment.Center;
        _musicArtFallback.VerticalAlignment = VerticalAlignment.Center;
        var artBox = new Border
        {
            Width = 112,
            Height = 112,
            CornerRadius = new CornerRadius(9),
            Background = Track,
            ClipToBounds = true,
            Child = new Grid { Children = { _musicArtFallback, _musicArt } }
        };

        var eyebrow = Text(Geometric, 12, FontWeights.SemiBold, Jade);
        eyebrow.Text = Spaced("NOW PLAYING");

        _musicTitle.FontSize = 24;
        _musicTitle.TextWrapping = TextWrapping.Wrap;
        _musicTitle.LineHeight = 28;
        _musicTitle.MaxHeight = 60;
        _musicTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        _musicTitle.Margin = new Thickness(0, 4, 0, 0);

        _musicArtist.FontSize = 17;
        _musicArtist.TextTrimming = TextTrimming.CharacterEllipsis;
        _musicArtist.Margin = new Thickness(0, 4, 0, 0);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 4, 0) };
        text.Children.Add(eyebrow);
        text.Children.Add(_musicTitle);
        text.Children.Add(_musicArtist);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(artBox, 0);
        Grid.SetColumn(text, 1);
        layout.Children.Add(artBox);
        layout.Children.Add(text);

        return new Border
        {
            Background = CardFill,
            BorderBrush = CardEdge,
            BorderThickness = new Thickness(Hairline),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12),
            Width = TileWidth,
            Height = 148,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = layout
        };
    }

    /// <summary>
    /// One tile: its icon and name, with a few small words at the right, over a hairline; the big value and
    /// its unit; and the thin line that fills with the reading. The frame rate's, the first, is in jade.
    /// </summary>
    private Border Tile(int index)
    {
        var accent = index == 0 ? Jade : LabelBrush;
        var label = Text(Geometric, 19, FontWeights.SemiBold, accent);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(11, 1, 0, 0);
        var caption = Text(Geometric, 14, FontWeights.SemiBold, UnitBrush);
        caption.HorizontalAlignment = HorizontalAlignment.Right;
        caption.VerticalAlignment = VerticalAlignment.Center;

        var icon = Glyph(TileIcons[index], accent, 26);
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        name.Children.Add(icon);
        name.Children.Add(label);
        var top = new Grid();
        top.Children.Add(name);
        top.Children.Add(caption);

        var rule = new Border { Height = Hairline, Background = Rule, Margin = new Thickness(0, 12, 0, 0) };

        var value = Text(Mono, 104, FontWeights.SemiBold, ValueBrush);
        var unit = Text(Geometric, 34, FontWeights.Normal, UnitBrush);
        unit.Margin = new Thickness(12, 0, 0, 21);
        unit.VerticalAlignment = VerticalAlignment.Bottom;

        var secondaryDivider = new Border
        {
            Width = 1,
            Height = 44,
            Background = Rule,
            Margin = new Thickness(18, 0, 18, 12),
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed
        };
        var secondaryValue = Text(Mono, 54, FontWeights.SemiBold, ValueBrush);
        secondaryValue.VerticalAlignment = VerticalAlignment.Bottom;
        secondaryValue.Margin = new Thickness(0, 0, 0, 8);
        secondaryValue.Visibility = Visibility.Collapsed;
        var secondaryUnit = Text(Geometric, 22, FontWeights.Normal, UnitBrush);
        secondaryUnit.VerticalAlignment = VerticalAlignment.Bottom;
        secondaryUnit.Margin = new Thickness(6, 0, 0, 14);
        secondaryUnit.Visibility = Visibility.Collapsed;

        var reading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(-5, 0, 0, 0) };
        reading.Children.Add(value);
        reading.Children.Add(unit);
        reading.Children.Add(secondaryDivider);
        reading.Children.Add(secondaryValue);
        reading.Children.Add(secondaryUnit);

        var filled = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        var empty = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var fill = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Jade };
        var line = new Grid { Height = 3 };
        line.ColumnDefinitions.Add(filled);
        line.ColumnDefinitions.Add(empty);
        var track = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Track };
        Grid.SetColumnSpan(track, 2);
        line.Children.Add(track);
        line.Children.Add(fill);

        var inside = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(rule, Dock.Top);
        DockPanel.SetDock(line, Dock.Bottom);
        inside.Children.Add(top);
        inside.Children.Add(rule);
        inside.Children.Add(line);
        inside.Children.Add(reading);

        // No shadow under it, as the player chose on 2026-11-11.
        var card = new Border
        {
            Background = CardFill,
            BorderBrush = CardEdge,
            BorderThickness = new Thickness(Hairline),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(24, 16, 24, 18),
            Child = inside
        };
        _tiles[index] = new TileParts(card, icon, label, caption, value, unit, secondaryDivider, secondaryValue, secondaryUnit, line, fill, filled, empty);
        return card;
    }

    /// <summary>The badges as they stand now. One with nothing to say is left out: no Wi-Fi adapter, no battery.</summary>
    private void ShowBadges(StatsHeader header)
    {
        _wifiBadge.Visibility = header.WifiQuality is null ? Visibility.Collapsed : Visibility.Visible;
        for (var bar = 0; bar < _wifiBars.Length; bar++)
        {
            _wifiBars[bar].Fill = bar < header.WifiBars ? ValueBrush : Dim;
        }

        _batteryBadge.Visibility = header.Battery is null ? Visibility.Collapsed : Visibility.Visible;
        _batteryFill.Width = BatteryInside * header.BatteryFraction;
        _batteryFill.Background = header.BatteryLow ? HotBrush : header.Charging ? Jade : ValueBrush;
        _batteryCareIcon.Visibility = header.BatteryCareActive ? Visibility.Visible : Visibility.Collapsed;
        _batteryBolt.Visibility = header.Charging && !header.BatteryCareActive ? Visibility.Visible : Visibility.Collapsed;
        _batteryText.Text = header.Battery is { } percent ? percent.ToString(CultureInfo.InvariantCulture) + "%" : string.Empty;
    }

    /// <summary>Four bars of rising height, lit from the left by the signal's strength.</summary>
    private StackPanel WifiBars()
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (var bar = 0; bar < _wifiBars.Length; bar++)
        {
            _wifiBars[bar] = new Rectangle
            {
                Width = 4,
                Height = 6 + bar * 4,
                RadiusX = 1,
                RadiusY = 1,
                Fill = Dim,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 2.5, 0)
            };
            bars.Children.Add(_wifiBars[bar]);
        }

        return bars;
    }

    /// <summary>A battery: an outline with its cap at the right, filled from the left by the charge.</summary>
    private StackPanel BatteryPicture()
    {
        _batteryFill.Height = 10;
        var body = new Border
        {
            Width = BatteryInside + 6,
            Height = 16,
            CornerRadius = new CornerRadius(3.5),
            BorderBrush = LabelBrush,
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(1.8),
            Child = _batteryFill
        };
        var cap = new Border { Width = 2.5, Height = 7, CornerRadius = new CornerRadius(0, 1.5, 1.5, 0), Background = LabelBrush, Margin = new Thickness(1.5, 0, 0, 0) };

        var picture = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        picture.Children.Add(body);
        picture.Children.Add(cap);
        return picture;
    }

    /// <summary>A badge: a faint pill with a hairline edge round an icon and its words.</summary>
    private static Border Badge(params FrameworkElement[] parts)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var part in parts)
        {
            part.VerticalAlignment = VerticalAlignment.Center;
            if (row.Children.Count > 0)
            {
                part.Margin = new Thickness(9, 0, 0, 0);
            }

            if (part is TextBlock words)
            {
                // A long network name is cut short rather than pushing the badges into the clock.
                words.MaxWidth = 250;
                words.TextTrimming = TextTrimming.CharacterEllipsis;
            }

            row.Children.Add(part);
        }

        return new Border
        {
            Background = CardFill,
            BorderBrush = CardEdge,
            BorderThickness = new Thickness(Hairline),
            CornerRadius = new CornerRadius(17),
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(10, 0, 0, 0),
            Child = row
        };
    }

    private static TextBlock BadgeText(string text)
    {
        var words = Text(Mono, 17, FontWeights.Normal, ValueBrush);
        words.Text = text;
        return words;
    }

    /// <summary>An icon's lines, drawn at this size in this colour.</summary>
    private static Path Glyph(Geometry shape, Brush brush, double size) => new()
    {
        Data = shape,
        Stroke = brush,
        StrokeThickness = 1.6,
        StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>Several shapes as one icon. The first is always the full square, so every icon scales alike.</summary>
    private static Geometry Outline(params Geometry[] parts)
    {
        var group = new GeometryGroup();

        // Nothing to see: it only makes each icon's bounds the same 24 by 24 square.
        group.Children.Add(Geometry.Parse("M0,0 M24,24"));
        foreach (var part in parts)
        {
            group.Children.Add(part);
        }

        group.Freeze();
        return group;
    }

    /// <summary>Capitals set a little apart, with a hair space between each, as WPF has no letter spacing.</summary>
    private static string Spaced(string text) => string.Join(' ', text.ToCharArray());

    private static TextBlock Text(FontFamily family, double size, FontWeight weight, Brush brush) => new()
    {
        FontFamily = family,
        FontSize = size,
        FontWeight = weight,
        Foreground = brush,
        TextTrimming = TextTrimming.None
    };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static T FrozenEffect<T>(T effect) where T : Effect
    {
        effect.Freeze();
        return effect;
    }

    private static LinearGradientBrush FrozenGradient(Color top, Color bottom, double stop)
    {
        var brush = new LinearGradientBrush(
            [new GradientStop(top, 0), new GradientStop(bottom, stop)],
            new Point(0, 0),
            new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>The parts of a tile that change with its reading.</summary>
    private sealed record TileParts(Border Card, Path Icon, TextBlock Label, TextBlock Caption, TextBlock Value, TextBlock Unit,
        Border SecondaryDivider, TextBlock SecondaryValue, TextBlock SecondaryUnit, Grid Line, Border Fill,
        ColumnDefinition Filled, ColumnDefinition Empty);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint window, int index);

    [LibraryImport("user32.dll")]
    private static partial nint SetWindowLongPtrW(nint window, int index, nint value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
