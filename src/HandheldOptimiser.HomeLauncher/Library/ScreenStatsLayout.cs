using System.Globalization;
using System.IO;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>How a tile's value reads against what is safe: as normal, getting warm, or a problem.</summary>
internal enum StatTone
{
    Normal,
    Warm,
    Hot
}

/// <summary>One tile of the stats screen: a short name, a big value, and its unit beside it.</summary>
/// <param name="Fraction">How far along the line under the value is filled, 0 to 1, or null for no line.</param>
/// <param name="Caption">A few small words at the tile's top right, such as the frame rate aimed for, or none.</param>
/// <param name="SecondaryValue">Optional secondary reading shown beside the primary value (e.g. CPU clock GHz).</param>
/// <param name="SecondaryUnit">Unit for <paramref name="SecondaryValue"/>.</param>
internal sealed record StatTile(string Label, string Value, string Unit, StatTone Tone = StatTone.Normal,
    double? Fraction = null, string Caption = "", string SecondaryValue = "", string SecondaryUnit = "");

/// <summary>What the Now Playing strip on the Docked HUD shows while YouTube Music is playing.</summary>
internal sealed record StatsMusic(string Title, string Artist, string? ArtUrl, bool Playing);

/// <summary>What the badges at the stats screen's top right show.</summary>
/// <param name="Battery">The charge, 0 to 100, or null with no battery.</param>
/// <param name="Charging">On mains power.</param>
/// <param name="BatteryCare">Whether charging stops at 80%.</param>
/// <param name="WifiQuality">0 to 100 when connected, 0 when not, null with no Wi-Fi adapter.</param>
/// <param name="WifiName">The network's name, or null when not connected.</param>
/// <param name="MemoryUsedGb">System RAM in use, in gigabytes.</param>
/// <param name="MemoryTotalGb">Total usable system RAM, in gigabytes.</param>
/// <param name="PowerMode">TDP Engine's active mode ("auto" or "manual"), or null when unknown.</param>
/// <param name="EngineRunning">Whether TDP Engine is actively managing power.</param>
internal sealed record StatsHeader(int? Battery = null, bool Charging = false, bool BatteryCare = false,
    int? WifiQuality = null, string? WifiName = null, double? MemoryUsedGb = null, double? MemoryTotalGb = null,
    string? PowerMode = null, bool EngineRunning = false)
{
    /// <summary>Wi-Fi quality as 0 to 4 bars, as the library's top bar counts them.</summary>
    public int WifiBars => new SystemStatus(null, false, WifiQuality).WifiBars;

    /// <summary>The words beside the bars: the network's name, or that there is none.</summary>
    public string WifiText => WifiQuality is > 0 ? string.IsNullOrWhiteSpace(WifiName) ? "WI-FI" : WifiName : "OFFLINE";

    /// <summary>How much of the battery's picture is filled, 0 to 1.</summary>
    public double BatteryFraction => Math.Clamp((Battery ?? 0) / 100.0, 0, 1);

    /// <summary>The charge has run low, which only matters while it is not charging.</summary>
    public bool BatteryLow => !Charging && Battery is < ScreenStatsLayout.LowBattery;

    /// <summary>Battery Care is on and holding the charge at 80% or above on mains power.</summary>
    public bool BatteryCareActive => BatteryCare && Charging && Battery is >= 80;

    /// <summary>RAM usage formatted for the header pill, or empty when unknown.</summary>
    public string MemoryText => MemoryUsedGb is { } used && MemoryTotalGb is { } total and > 0
        ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0} GB", used, Math.Round(total))
        : string.Empty;

    /// <summary>Active TDP Engine mode formatted for the header pill, or empty when unknown.</summary>
    public string ModeText => string.Equals(PowerMode, AutoTdpProtocol.AutoModeName, StringComparison.OrdinalIgnoreCase)
        ? "AUTO TDP"
        : string.Equals(PowerMode, AutoTdpProtocol.ManualMode, StringComparison.OrdinalIgnoreCase)
            ? "MANUAL"
            : string.Empty;
}

/// <summary>A rectangle of the Windows desktop, in pixels.</summary>
internal readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    /// <summary>Whether the two share any pixel.</summary>
    public bool Overlaps(ScreenRect other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;

    /// <summary>Whether this one covers all of the other.</summary>
    public bool Covers(ScreenRect other) => X <= other.X && Y <= other.Y && Right >= other.Right && Bottom >= other.Bottom;
}

/// <summary>
/// What the stats screen shows, and where the Ally's panel goes beside the monitor. No window and no Windows
/// calls, so it can be tested.
/// </summary>
internal static class ScreenStatsLayout
{
    /// <summary>The panel's size for the stats screen: 720p, as big text needs no more.</summary>
    public const int PanelWidth = 1280;
    public const int PanelHeight = 720;

    /// <summary>The charge below which the battery's badge turns red.</summary>
    public const int LowBattery = 20;

    // What each line under a value is measured against. The Ally's highest power limit is 30 W and it slows itself at 95 °C.
    private const double MostWatts = 30;
    private const double MostDegrees = 95;

    // Shown for a reading that is not known.
    private const string Unknown = "–";

    // The processor's temperature from which its tile turns amber, then red. The Ally slows itself at 95 °C.
    private const int WarmDegrees = 80;
    private const int HotDegrees = 90;

    private static readonly CultureInfo Numbers = CultureInfo.InvariantCulture;

    /// <summary>
    /// The six tiles, in order: frame rate, power (with mode), temperature, processor (use + clock),
    /// graphics (use + VRAM) and RAM. They are always all there, so nothing moves about; a reading not known
    /// shows a dash, and has no line under it.
    /// </summary>
    /// <param name="targetFps">The frame rate TDP Engine aims for, or 0 for none.</param>
    /// <param name="powerMode">TDP Engine's active mode ("auto" or "manual"), or null when unknown.</param>
    public static IReadOnlyList<StatTile> Tiles(OverlayReading reading, int targetFps = 0, string? powerMode = null) =>
    [
        Fps(reading.Fps, targetFps),
        Power(reading, powerMode),
        new("TEMP", reading.Temperature is { } degrees ? degrees.ToString(Numbers) : Unknown,
            reading.Temperature is null ? string.Empty : "°C", TemperatureTone(reading.Temperature),
            Part(reading.Temperature, MostDegrees)),
        Cpu(reading),
        Gpu(reading),
        Ram(reading)
    ];

    /// <summary>
    /// The time's digits as the player's own settings write them, without seconds and without am or pm, which
    /// <see cref="ClockPeriod"/> gives to be set small beside them.
    /// </summary>
    public static string ClockTime(DateTime now, CultureInfo culture) =>
        now.ToString(culture.DateTimeFormat.ShortTimePattern.Replace("tt", string.Empty).Replace("t", string.Empty).Trim(), culture).Trim();

    /// <summary>"am" or "pm" where the player's settings write the time with one, otherwise nothing.</summary>
    public static string ClockPeriod(DateTime now, CultureInfo culture) =>
        culture.DateTimeFormat.ShortTimePattern.Contains('t') ? now.ToString("tt", culture).ToLower(culture) : string.Empty;

    /// <summary>The day and date under the time, in capitals, such as "SUNDAY 25 OCTOBER".</summary>
    public static string Date(DateTime now, CultureInfo culture) => now.ToString("dddd d MMMM", culture).ToUpper(culture);

    public static StatTone TemperatureTone(int? degrees) => degrees switch
    {
        >= HotDegrees => StatTone.Hot,
        >= WarmDegrees => StatTone.Warm,
        _ => StatTone.Normal
    };

    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    /// <summary>Whether a file path has a supported background photo extension.</summary>
    public static bool IsPhotoFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return PhotoExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Picks a photo from a slideshow list, wrapping around cleanly.</summary>
    public static string? PickSlide(IReadOnlyList<string> files, int index) =>
        files.Count == 0 ? null : files[((index % files.Count) + files.Count) % files.Count];

    /// <summary>
    /// Whether a background photo combined with its dimming scrim still reads as light, so headings can switch
    /// to dark ink for contrast.
    /// </summary>
    public static bool IsLightBackground(double photoLuminance, int dimPercent) =>
        Math.Clamp(photoLuminance, 0, 1) * (1.0 - Math.Clamp(dimPercent, 0, 90) / 100.0) >= 0.52;

    /// <summary>
    /// Samples average relative luminance (0 = black, 1 = white) from a BGRA32 pixel buffer, optionally
    /// restricted to the top <paramref name="maxFractionY"/> fraction of the image.
    /// </summary>
    public static double AverageLuminance(ReadOnlySpan<byte> bgraPixels, int width, int height, int stride, double maxFractionY = 1.0)
    {
        if (width <= 0 || height <= 0 || stride < width * 4)
        {
            return 0;
        }

        var maxY = Math.Max(1, (int)Math.Round(height * Math.Clamp(maxFractionY, 0.01, 1.0)));
        double sum = 0;
        long count = 0;
        for (var y = 0; y < maxY; y += 4)
        {
            var rowOffset = y * stride;
            for (var x = 0; x < width; x += 4)
            {
                var i = rowOffset + x * 4;
                if (i + 2 >= bgraPixels.Length)
                {
                    break;
                }

                var b = bgraPixels[i];
                var g = bgraPixels[i + 1];
                var r = bgraPixels[i + 2];
                sum += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                count++;
            }
        }

        return count > 0 ? sum / count : 0;
    }

    /// <summary>
    /// The limit TDP Engine holds, as TDP. On Auto it holds none, and the firmware does not say the limit it
    /// uses, so the power drawn now is shown instead, named POWER so it is not taken for a limit.
    /// </summary>
    private static StatTile Power(OverlayReading reading, string? powerMode)
    {
        var modeLabel = string.Equals(powerMode, AutoTdpProtocol.AutoModeName, StringComparison.OrdinalIgnoreCase)
            ? "AUTO TDP"
            : string.Equals(powerMode, AutoTdpProtocol.ManualMode, StringComparison.OrdinalIgnoreCase)
                ? "MANUAL"
                : string.Empty;

        static string CombineCaption(string mode, bool boost) => (mode, boost) switch
        {
            ({ Length: > 0 }, true) => $"{mode} · BOOST",
            ({ Length: > 0 }, false) => mode,
            (_, true) => "BOOST",
            _ => string.Empty
        };

        return reading switch
        {
            { Watts: { } watts } => new("TDP", watts.ToString(Numbers), "W", Fraction: Part(watts, MostWatts),
                Caption: CombineCaption(modeLabel, watts > MostWatts)),
            { PowerDrawn: { } drawn } => new("POWER", Math.Round(drawn).ToString(Numbers), "W", Fraction: Part(drawn, MostWatts),
                Caption: CombineCaption(modeLabel, drawn > MostWatts)),
            _ => new("TDP", Unknown, string.Empty, Caption: modeLabel)
        };
    }

    private static StatTile Cpu(OverlayReading reading)
    {
        var secondaryValue = reading.CpuGhz is { } ghz ? ghz.ToString("0.0", Numbers) : string.Empty;
        var secondaryUnit = reading.CpuGhz is null ? string.Empty : "GHz";
        return reading.Cpu is { } percent
            ? new("CPU", Math.Clamp(Math.Round(percent), 0, 100).ToString(Numbers), "%",
                Fraction: Part(percent, 100), SecondaryValue: secondaryValue, SecondaryUnit: secondaryUnit)
            : new("CPU", Unknown, string.Empty, SecondaryValue: secondaryValue, SecondaryUnit: secondaryUnit);
    }

    private static StatTile Gpu(OverlayReading reading)
    {
        var caption = reading.GpuMemoryUsedGb is { } used
            ? reading.GpuMemoryTotalGb is { } total and > 0
                ? $"VRAM {used.ToString("0.0", Numbers)} / {Math.Round(total).ToString(Numbers)} GB"
                : $"VRAM {used.ToString("0.0", Numbers)} GB"
            : string.Empty;
        return reading.Gpu is { } percent
            ? new("GPU", Math.Clamp(Math.Round(percent), 0, 100).ToString(Numbers), "%", Fraction: Part(percent, 100), Caption: caption)
            : new("GPU", Unknown, string.Empty, Caption: caption);
    }

    private static StatTile Ram(OverlayReading reading)
    {
        var caption = reading.MemoryTotalGb is { } total and > 0
            ? $"OF {Math.Round(total).ToString(Numbers)} GB"
            : string.Empty;
        return reading.MemoryUsedGb is { } used
            ? new("RAM", used.ToString("0.0", Numbers), "GB",
                Fraction: reading.MemoryTotalGb is { } t and > 0 ? Part(used, t) : null, Caption: caption)
            : new("RAM", Unknown, string.Empty, Caption: caption);
    }

    /// <summary>
    /// The frame rate. With a frame rate aimed for, the tile names it and its line fills as the game nears it;
    /// with none there is nothing to measure against, so no line. Turns amber when noticeably below target.
    /// </summary>
    private static StatTile Fps(double? fps, int targetFps)
    {
        var caption = targetFps > 0 ? "TARGET " + targetFps.ToString(Numbers) : string.Empty;
        if (fps is not { } frames)
        {
            return new("FPS", Unknown, string.Empty, Caption: caption);
        }

        var tone = targetFps > 0 && frames >= 5 && frames < targetFps * 0.85 ? StatTone.Warm : StatTone.Normal;
        return new("FPS", Math.Round(frames).ToString(Numbers), string.Empty, Tone: tone,
            Fraction: targetFps > 0 ? Part(frames, targetFps) : null, Caption: caption);
    }

    /// <summary>A reading as a part of the most it can be, 0 to 1, or null when it is not known.</summary>
    private static double? Part(double? value, double most) => value is { } known ? Math.Clamp(known / most, 0, 1) : null;

    /// <summary>
    /// The panel's size: 720p when it offers that, otherwise the size it has now, as a size the panel does
    /// not list may be refused.
    /// </summary>
    /// <param name="offered">Every width and height the panel lists.</param>
    public static (int Width, int Height) PanelSize(IEnumerable<(int Width, int Height)> offered, int currentWidth, int currentHeight) =>
        offered.Contains((PanelWidth, PanelHeight)) ? (PanelWidth, PanelHeight) : (currentWidth, currentHeight);

    /// <summary>
    /// Where each monitor and the panel go once the panel is turned on beside them. The main monitor (the one at
    /// the desktop's corner, or else the first) is put at the corner, which keeps it the main screen, so games
    /// and the library open there; the others keep their places around it. The panel goes above them all,
    /// centred over the main monitor. It sat under them until 2026-12-02, but the mouse is kept off it, and in
    /// Xbox mode the pointer is drawn by Windows (see <see cref="PointerTrail"/>), which draws an arrow on past
    /// the screen's edge: at the bottom of the monitor its lower part showed on the top of the panel. An arrow
    /// hangs down from its tip, so at the monitor's top edge it falls on the monitor instead.
    /// </summary>
    public static (IReadOnlyList<ScreenRect> Monitors, ScreenRect Panel) Arrange(IReadOnlyList<ScreenRect> monitors,
        int panelWidth, int panelHeight)
    {
        if (monitors.Count == 0)
        {
            return (monitors, new ScreenRect(0, 0, panelWidth, panelHeight));
        }

        var main = MainMonitor(monitors);
        var moved = monitors.Select(m => m with { X = m.X - main.X, Y = m.Y - main.Y }).ToList();
        var top = moved.Min(m => m.Y);
        return (moved, new ScreenRect((main.Width - panelWidth) / 2, top - panelHeight, panelWidth, panelHeight));
    }

    /// <summary>Whether a window is on the panel, which is where its middle is.</summary>
    public static bool IsOn(ScreenRect window, ScreenRect panel)
    {
        var x = window.X + window.Width / 2;
        var y = window.Y + window.Height / 2;
        return x >= panel.X && x < panel.Right && y >= panel.Y && y < panel.Bottom;
    }

    /// <summary>
    /// Where a window on the panel goes on the monitor: the same distance from the corner as it was on the
    /// panel, made smaller only when it is bigger than the monitor's free area, and kept inside it.
    /// </summary>
    /// <param name="area">The monitor's free area, without its taskbar.</param>
    public static ScreenRect MoveOff(ScreenRect window, ScreenRect panel, ScreenRect area)
    {
        var width = Math.Min(window.Width, area.Width);
        var height = Math.Min(window.Height, area.Height);
        var x = Math.Clamp(area.X + window.X - panel.X, area.X, area.Right - width);
        var y = Math.Clamp(area.Y + window.Y - panel.Y, area.Y, area.Bottom - height);
        return new ScreenRect(x, y, width, height);
    }

    /// <summary>
    /// Where a window that fills one area goes to fill another, as a maximised or full screen window does.
    /// It keeps how far it reaches past each edge, as a maximised window's border does.
    /// </summary>
    public static ScreenRect Fill(ScreenRect window, ScreenRect from, ScreenRect to) => new(
        to.X - (from.X - window.X),
        to.Y - (from.Y - window.Y),
        to.Width + window.Width - from.Width,
        to.Height + window.Height - from.Height);

    /// <summary>
    /// Where the mouse is kept: around every monitor, which leaves out the panel as it sits above them all.
    /// When that would take in the panel, as when Windows would not move it under, only the main monitor.
    /// </summary>
    /// <returns>The area, or null when there is no monitor.</returns>
    public static ScreenRect? CursorArea(IReadOnlyList<ScreenRect> monitors, ScreenRect panel)
    {
        if (monitors.Count == 0)
        {
            return null;
        }

        var left = monitors.Min(m => m.X);
        var top = monitors.Min(m => m.Y);
        var all = new ScreenRect(left, top, monitors.Max(m => m.Right) - left, monitors.Max(m => m.Bottom) - top);
        return all.Overlaps(panel) ? MainMonitor(monitors) : all;
    }

    /// <summary>The main monitor: the one at the desktop's corner, or else the first.</summary>
    public static ScreenRect MainMonitor(IReadOnlyList<ScreenRect> monitors) =>
        monitors.FirstOrDefault(m => m is { X: 0, Y: 0 }, monitors[0]);
}
