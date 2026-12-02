using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using HandheldOptimiser.PowerService;
using MusicFields = HandheldOptimiser.PowerService.AutoTdpProtocol.Music.Fields;
using MusicProto = HandheldOptimiser.PowerService.AutoTdpProtocol.Music;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Runs the stats screen: the launcher started by TDP Engine with --screen-stats while the switch is on in
/// the widget. One at a time. While a monitor is in use it turns the Ally's panel on beside it (see
/// <see cref="PanelKeeper"/>) and fills it with the time and big readings, asked of TDP Engine each second as
/// the overlay does. Other windows and the mouse are kept off the panel (see <see cref="PanelGuard"/>). Undocked it shows nothing and waits. It ends, putting the screens back, when switched off
/// or when TDP Engine has not answered for a few seconds, as when the service stops.
/// </summary>
internal static class ScreenStatsApp
{
    /// <summary>
    /// The single instance mutex, in the player's session. TDP Engine looks for it to tell whether the stats
    /// screen is running; its copy is ScreenStatsHost.MutexName in the service.
    /// </summary>
    internal const string MutexName = "HandheldOptimiser.ScreenStats";

    private static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    // Seconds without an answer before it gives up.
    private const int MissesToEnd = 5;

    // Seconds undocked before it closes, so a monitor that drops for a moment as it wakes does not end it.
    // TDP Engine starts it again once a monitor is plugged in.
    private const int UndockedToEnd = 5;

    // Seconds between looks at the Wi-Fi, which changes slowly and costs more to ask than the rest.
    private const int WifiEvery = 10;

    // Seconds between polls to YouTube Music when running.
    private const int MusicEvery = 2;

    // Seconds between rescanning a slideshow folder for newly added or removed photos.
    private static readonly TimeSpan FolderRescanEvery = TimeSpan.FromSeconds(30);

    public static void Run()
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            return;
        }

        // Text redrawn once a second needs no GPU, which is the game's.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Program.Log($"Unhandled error in the stats screen: {e.Exception}");
            e.Handled = true;
        };

        var panel = new PanelKeeper();
        using var guard = new PanelGuard();
        using var readings = new OverlayReadings();
        var fps = new FpsAverage();
        var window = new ScreenStatsWindow();
        var timer = new DispatcherTimer { Interval = Every };
        var misses = 0;
        var busy = false;
        var hidden = false;
        var undocked = 0;
        (int? Quality, string? Name) wifi = (null, null);
        var wifiAge = WifiEvery;

        string? slideFolder = null;
        List<string> slideFiles = [];
        var slideIndex = 0;
        var lastSlideAdvance = DateTime.UtcNow;
        var lastFolderScan = DateTime.MinValue;

        var musicAge = MusicEvery;
        var musicPolling = false;
        StatsMusic? currentMusic = null;

        // Hidden while locked, or while a monitor is plugged in but the panel cannot be had, it can wait for
        // hours, so its memory is handed back once as it hides, as the library does behind a game. The next
        // reading after that brings back only what it uses.
        void Hide()
        {
            guard.Stop();
            window.HideAway();
            if (!hidden)
            {
                hidden = true;
                Native.TrimWorkingSet();
            }
        }

        // Switched off by the player, the Ally's screen goes off with it. Ended any other way, only what was
        // changed here is put back.
        void End(string why, bool switchedOff = false)
        {
            timer.Stop();
            Program.Log($"Stats screen closed: {why}");
            window.Close();
            guard.Stop();
            if (switchedOff)
            {
                panel.SwitchOff();
            }
            else
            {
                panel.PutBack();
            }

            app.Shutdown();
        }

        timer.Tick += async (_, _) =>
        {
            // A slow answer is not stacked on by the next second's question.
            if (busy)
            {
                return;
            }

            busy = true;
            try
            {
                var process = OverlayReadings.ForegroundProcess();
                var fullScreen = Native.IsFullScreenExperience() || OverlayReadings.IsD3DFullScreen();
                var status = await AutoTdp.OverlayAsync(process, fullScreen);
                if (status is null)
                {
                    if (++misses >= MissesToEnd)
                    {
                        End("TDP Engine stopped answering");
                    }

                    return;
                }

                misses = 0;
                if (!status.ScreenStats)
                {
                    End("switched off", switchedOff: true);
                    return;
                }

                // Locked, the Ally's screen is turned off, and turned on again once unlocked.
                if (SessionLock.IsLocked())
                {
                    Hide();
                    panel.TurnOffWhileLocked();
                    return;
                }

                if (panel.Keep() is not { } bounds)
                {
                    Hide();

                    // The same test TDP Engine starts it by, so the two never take turns starting and ending it.
                    if (Monitors.Docked())
                    {
                        undocked = 0;
                    }
                    else if (++undocked >= UndockedToEnd)
                    {
                        End("undocked");
                    }

                    return;
                }

                hidden = false;
                undocked = 0;

                if (++wifiAge >= WifiEvery)
                {
                    wifi = SystemStatus.ReadWifi();
                    wifiAge = 0;
                }

                var reading = readings.Read(status) with { Fps = fps.Add(process, status.Fps) };
                var header = new StatsHeader(reading.Battery, reading.Charging, status.BatteryCare == true,
                    wifi.Quality, wifi.Name, reading.MemoryUsedGb, reading.MemoryTotalGb, status.Mode, status.Running);

                DockedHudBackgroundKind bgKind;
                string? photoPath;
                string? folderPath;
                int slideSeconds;
                int dimPercent;
                bool blur;
                bool showNowPlaying;
                using (LibrarySettings.ReadOnce())
                {
                    bgKind = LibrarySettings.DockedHudBackground;
                    photoPath = LibrarySettings.DockedHudPhotoPath;
                    folderPath = LibrarySettings.DockedHudFolderPath;
                    slideSeconds = LibrarySettings.DockedHudSlideSeconds;
                    dimPercent = LibrarySettings.DockedHudDim;
                    blur = LibrarySettings.DockedHudBlur;
                    showNowPlaying = LibrarySettings.DockedHudNowPlaying;
                }

                string? activePhoto = null;
                if (bgKind == DockedHudBackgroundKind.Photo)
                {
                    activePhoto = photoPath;
                }
                else if (bgKind == DockedHudBackgroundKind.Slideshow)
                {
                    var nowUtc = DateTime.UtcNow;
                    if (!string.Equals(slideFolder, folderPath, StringComparison.OrdinalIgnoreCase)
                        || nowUtc - lastFolderScan >= FolderRescanEvery)
                    {
                        var folderChanged = !string.Equals(slideFolder, folderPath, StringComparison.OrdinalIgnoreCase);
                        slideFolder = folderPath;
                        lastFolderScan = nowUtc;
                        slideFiles = ScanPhotos(folderPath);
                        if (folderChanged)
                        {
                            slideIndex = 0;
                            lastSlideAdvance = nowUtc;
                        }
                    }

                    if (slideFiles.Count > 1 && (nowUtc - lastSlideAdvance).TotalSeconds >= slideSeconds)
                    {
                        slideIndex = (slideIndex + 1) % slideFiles.Count;
                        lastSlideAdvance = nowUtc;
                    }

                    activePhoto = ScreenStatsLayout.PickSlide(slideFiles, slideIndex);
                }

                if (!showNowPlaying)
                {
                    currentMusic = null;
                }
                else if (++musicAge >= MusicEvery && !musicPolling)
                {
                    musicAge = 0;
                    musicPolling = true;
                    _ = PollMusicAsync().ContinueWith(task =>
                    {
                        app.Dispatcher.BeginInvoke(() =>
                        {
                            musicPolling = false;
                            currentMusic = task.IsCompletedSuccessfully ? task.Result : null;
                            window.ShowMusic(currentMusic);
                        });
                    }, TaskScheduler.Default);
                }

                window.SetBackdrop(activePhoto, dimPercent, blur);
                window.ShowMusic(showNowPlaying ? currentMusic : null);
                window.ShowReadings(ScreenStatsLayout.Tiles(reading, status.Running ? status.TargetFps : 0, status.Mode), header, DateTime.Now);
                window.ShowOn(bounds);
                guard.Keep(bounds);
            }
            finally
            {
                busy = false;
            }
        };

        app.Startup += (_, _) => timer.Start();

        // Signing out or shutting down: the screens are put back before Windows ends this program.
        app.SessionEnding += (_, _) => End("signing out or shutting down");
        Program.Log("Stats screen started");
        try
        {
            app.Run();
        }
        finally
        {
            // Whatever ended it, the player gets their screens back.
            panel.PutBack();
        }
    }

    private static List<string> ScanPhotos(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(folderPath)
                .Where(ScreenStatsLayout.IsPhotoFile)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static async Task<StatsMusic?> PollMusicAsync()
    {
        try
        {
            if (!Mutex.TryOpenExisting(MusicProto.MutexName, out var musicMutex))
            {
                return null;
            }

            musicMutex.Dispose();
        }
        catch
        {
            return null;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", MusicProto.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await pipe.ConnectAsync(connectCts.Token);

            var request = Encoding.UTF8.GetBytes($"{{\"{MusicFields.Command}\":\"{MusicProto.State}\"}}\n");
            using var ioCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            await pipe.WriteAsync(request, ioCts.Token);
            await pipe.FlushAsync(ioCts.Token);

            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var line = await reader.ReadLineAsync(ioCts.Token);
            if (string.IsNullOrWhiteSpace(line) || JsonNode.Parse(line) is not JsonObject obj)
            {
                return null;
            }

            var playing = obj[MusicFields.Playing]?.GetValue<bool>() == true;
            var title = obj[MusicFields.Title]?.GetValue<string>()?.Trim();
            if (!playing || string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var artist = obj[MusicFields.Artist]?.GetValue<string>()?.Trim() ?? string.Empty;
            var art = obj[MusicFields.Art]?.GetValue<string>()?.Trim();
            return new StatsMusic(title, artist, art, true);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
