using System.Globalization;

namespace HandheldOptimiser.PowerService;

/// <summary>
/// Reads and sets display brightness for the Game Bar widget across the built-in screen (WMI) and
/// external DDC/CI monitors. Like <see cref="RadeonHost"/>, it runs the launcher in the signed-in
/// player's desktop session because Session 0 services have no desktop monitor handles.
/// </summary>
internal sealed class DisplayBrightnessHost
{
    private const string LauncherExe = "HandheldOptimiser.HomeLauncher.exe";

    // Longer than a run ever takes, so a slow DDC/CI monitor does not hold the widget's answer for long.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // Refresh every 15 seconds, or immediately whenever the number of present monitors changes (dock/undock).
    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(15);

    private readonly string _launcher = Path.Combine(AppContext.BaseDirectory, LauncherExe);
    private readonly object _gate = new();
    private DisplayBrightness[]? _displays;
    private DateTime _readAt = DateTime.MinValue;
    private int _lastMonitorCount = -1;
    private bool _reading;

    /// <summary>
    /// Adds the cached display brightness list to <paramref name="status"/>. Only while the widget shows its
    /// sliders (<paramref name="wanted"/>) does it start a background read, when the cache is stale or a
    /// monitor was plugged in or unplugged. Every other client is answered from the cache, as each read
    /// starts the launcher in the player's session, which on 2026-12-11 had happened every 15 seconds for
    /// days whatever asked the service, and logged a line each time the screen was locked.
    /// </summary>
    public AutoTdpStatus AddTo(AutoTdpStatus status, bool wanted)
    {
        DisplayBrightness[]? displays;
        lock (_gate)
        {
            displays = _displays;
        }

        if (!wanted)
        {
            return status with { Displays = displays };
        }

        var present = Monitors.Present();
        bool read;
        lock (_gate)
        {
            read = !_reading && (present != _lastMonitorCount || DateTime.UtcNow - _readAt > ReadEvery);
            if (read)
            {
                _reading = true;
            }
        }

        if (read)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Run(DisplayBrightness.Argument);
                }
                finally
                {
                    lock (_gate)
                    {
                        _reading = false;
                    }
                }
            }, CancellationToken.None);
        }

        return status with { Displays = displays };
    }

    /// <summary>A brightness change from the widget. Answered with the last status, its Error saying why not.</summary>
    public AutoTdpStatus Answer(AutoTdpRequest request, AutoTdpStatus last) =>
        Set(request.BrightnessDisplay, request.BrightnessLevel) is { } problem ? last with { Error = problem } : last;

    /// <summary>Sets a display's brightness (0..100%), waiting for the result.</summary>
    public string? Set(string? displayId, int? level)
    {
        if (!DisplayBrightness.IsValidChange(displayId, level))
        {
            return "The request did not say which display to brighten, or what level to set.";
        }

        Log.Write($"Display brightness: {displayId} to {level!.Value}%");
        return Run($"{DisplayBrightness.Argument} {displayId} {level.Value.ToString(CultureInfo.InvariantCulture)}");
    }

    private string? Run(string arguments)
    {
        var problem = SessionLauncher.Run(_launcher, arguments, Timeout, out var code, out var output);
        var present = Monitors.Present();
        var parsed = code == 0 ? DisplayBrightness.ParseLine(output) : null;

        lock (_gate)
        {
            _readAt = DateTime.UtcNow;
            _lastMonitorCount = present;
            if (parsed is not null)
            {
                _displays = parsed;
            }
        }

        if (problem is not null)
        {
            Log.Write($"Display brightness: {problem}");
            return "Display brightness could not be reached. " + problem;
        }

        return code != 0 ? "Display brightness could not be changed." : null;
    }
}
