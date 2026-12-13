using System.Globalization;

namespace HandheldOptimiser.PowerService;

/// <summary>
/// The AMD Radeon settings for the widget (see <see cref="RadeonState"/>). The service never loads AMD's ADLX
/// itself: asked about these from the service's session, ADLX crashed the process (tried on an Ally on
/// 2026-10-28), and in this process that would take the fans and the power limit down with it. Instead the
/// launcher is run as the player with --radeon, which reads or sets them and prints what it found. Each run
/// takes about a fifth of a second.
/// </summary>
internal sealed class RadeonHost
{
    private const string LauncherExe = "HandheldOptimiser.HomeLauncher.exe";

    // Longer than a run ever takes, so a stuck driver does not hold the widget's answer for long.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // How long an answer is held up for a client that waits for the read. The library gives up on an answer after
    // five seconds, so this is less than that.
    private static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(3);

    // Read again at most this often while the widget shows these settings, so a change made in Radeon Software or
    // another app shows there, without starting a program every couple of seconds.
    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(10);

    // The widget asks every two seconds while it can be seen. Asked again after longer than this, it has just
    // been opened, perhaps straight from Radeon Software, so the settings are read at once.
    private static readonly TimeSpan OpenedAfter = TimeSpan.FromSeconds(5);

    // The longest gap once reads keep finding nothing.
    private static readonly TimeSpan LongestGap = TimeSpan.FromMinutes(5);

    private readonly string _launcher = Path.Combine(AppContext.BaseDirectory, LauncherExe);
    private readonly object _gate = new();
    private RadeonState _state = RadeonState.Unknown;
    private DateTime _readAt = DateTime.MinValue;
    private DateTime _wantedAt = DateTime.MinValue;
    private int _foundNothing;
    private Task? _reading;

    /// <summary>
    /// The status with the Radeon settings as last read, null for each until a read has found it. Each read starts
    /// the launcher in the player's session, so there is one only for a client that shows or uses these settings.
    /// Every other client, such as the overlay each second, is answered with what is already known.
    /// </summary>
    /// <param name="wanted">
    /// Starts a read in the background when one is due. The answer is not held up for it: its result shows in the
    /// next answer, which suits the widget, as it asks every couple of seconds.
    /// </param>
    /// <param name="wait">
    /// Reads now and answers with the result. For the library, which asks once and acts on the answer: a game's
    /// profile puts back the settings it was told of here.
    /// </param>
    public async Task<AutoTdpStatus> AddToAsync(AutoTdpStatus status, bool wanted, bool wait, CancellationToken cancel)
    {
        Task? read = null;
        if (wanted || wait)
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                if (_reading is null && (wait || IsDue(now - _readAt, now - _wantedAt, _foundNothing)))
                {
                    _reading = Task.Run(Read, CancellationToken.None);
                }

                if (wanted)
                {
                    _wantedAt = now;
                }

                read = _reading;
            }
        }

        if (wait && read is not null)
        {
            await Task.WhenAny(read, Task.Delay(WaitFor, cancel)).ConfigureAwait(false);
        }

        lock (_gate)
        {
            return With(status, _state);
        }
    }

    /// <summary>Whether the widget's request starts a read: it has just been opened, or the last read is old.</summary>
    public static bool IsDue(TimeSpan sinceRead, TimeSpan sinceWanted, int foundNothing) =>
        sinceWanted > OpenedAfter || sinceRead > Gap(foundNothing);

    /// <summary>
    /// How long to leave it before the next background read, after <paramref name="foundNothing"/> reads in a row
    /// that found nothing. The widget keeps asking while nothing is known, as it hides its GPU tab until then, so
    /// on a device without AMD's driver, or with the screen locked, the gap doubles each time up to the longest.
    /// </summary>
    public static TimeSpan Gap(int foundNothing)
    {
        var gap = ReadEvery * Math.Pow(2, Math.Clamp(foundNothing - 1, 0, 10));
        return gap < LongestGap ? gap : LongestGap;
    }

    private void Read()
    {
        try
        {
            Run(RadeonState.Argument);
        }
        finally
        {
            lock (_gate)
            {
                _reading = null;
            }
        }
    }

    /// <summary>The status carrying <paramref name="state"/>.</summary>
    public static AutoTdpStatus With(AutoTdpStatus status, RadeonState state) => status with
    {
        Rsr = state.Rsr,
        RsrSharpness = state.RsrSharpness,
        RsrSharpnessRange = state.RsrSharpnessRange?.ToArray(),
        Afmf = state.Afmf,
        AntiLag = state.AntiLag,
        Chill = state.Chill,
        ChillMin = state.ChillMin,
        ChillMax = state.ChillMax,
        ChillRange = state.ChillRange?.ToArray(),
        Sharpening = state.Sharpening,
        SharpeningStrength = state.SharpeningStrength,
        SharpeningRange = state.SharpeningRange?.ToArray(),
        FreeSync = state.FreeSync,
        VariBright = state.VariBright,
    };

    /// <summary>A Radeon setting changed from the widget. Answered with the last status, its Error saying why not.</summary>
    public AutoTdpStatus Answer(AutoTdpRequest request, AutoTdpStatus last) =>
        Set(request.RadeonFeature, request.RadeonOn, request.RadeonValue) is { } problem ? last with { Error = problem } : last;

    /// <summary>Switches a setting on or off, or sets its number, waiting for the result.</summary>
    /// <returns>Why it was not changed, in plain words, or null.</returns>
    public string? Set(string? feature, bool? on, int? value)
    {
        if (!RadeonState.IsChange(feature, on, value))
        {
            return "The request did not say which Radeon setting to change, or what to.";
        }

        var to = on is { } switched
            ? (switched ? RadeonState.OnName : RadeonState.OffName)
            : value!.Value.ToString(CultureInfo.InvariantCulture);
        Log.Write($"Radeon settings: {feature} to {to}, from the widget");
        return Run($"{RadeonState.Argument} {feature} {to}");
    }

    /// <summary>Runs the launcher as the player and keeps what it found.</summary>
    /// <returns>Why nothing was found, or null.</returns>
    private string? Run(string arguments)
    {
        var problem = SessionLauncher.Run(_launcher, arguments, Timeout, out var code, out var output);
        var state = code == 0 ? RadeonState.Parse(output) : null;
        lock (_gate)
        {
            _readAt = DateTime.UtcNow;
            _foundNothing = state is null || state == RadeonState.Unknown ? _foundNothing + 1 : 0;
            if (state is { } found)
            {
                _state = found;
            }
        }

        if (problem is not null)
        {
            Log.Write($"Radeon settings: {problem}");
            return "Radeon settings could not be reached. " + problem;
        }

        return state is null ? "Radeon settings could not be read. The graphics driver may not offer them." : null;
    }
}
