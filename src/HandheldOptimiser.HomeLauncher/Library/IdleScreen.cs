namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>How much of the library goes away once it has been left alone.</summary>
internal enum IdleInterface
{
    /// <summary>Only the background is left.</summary>
    Everything,

    /// <summary>The clock, the battery and Wi-Fi stay at the top.</summary>
    AllButClock,

    /// <summary>Nothing is hidden, for a player who only wants the trailer paused.</summary>
    Nothing
}

/// <summary>
/// How long the library has been left alone, and whether that is long enough to rest. The times a player can
/// choose are here too. No window needed, so it is tested.
/// </summary>
internal sealed class IdleClock
{
    /// <summary>The times that can be chosen, in seconds. 0 is off.</summary>
    public static readonly int[] Delays = [0, 30, 60, 120, 180, 300, 600, 900];

    /// <summary>How often the resting artwork can move on to another game, in seconds. 0 is never.</summary>
    public static readonly int[] ArtworkTimes = [0, 30, 60, 120, 180, 300, 600];

    private DateTime _lastInput;

    /// <summary>Whether the library is resting now.</summary>
    public bool Resting { get; private set; }

    /// <summary>The player did something.</summary>
    /// <returns>Whether that woke the library, so the press that did it should do nothing else.</returns>
    public bool Input(DateTime now)
    {
        _lastInput = now;
        var woke = Resting;
        Resting = false;
        return woke;
    }

    /// <summary>Looks whether it is time to rest.</summary>
    /// <param name="seconds">How long the library has to be left alone, or 0 for never.</param>
    /// <param name="allowed">Whether nothing is over the page. While something is, the wait starts again.</param>
    /// <returns>Whether <see cref="Resting"/> changed.</returns>
    public bool Tick(DateTime now, int seconds, bool allowed)
    {
        if (!allowed || seconds <= 0)
        {
            return Input(now);
        }

        if (Resting || now - _lastInput < TimeSpan.FromSeconds(seconds))
        {
            return false;
        }

        Resting = true;
        return true;
    }

    /// <summary>
    /// The order the resting artwork goes through the games in: those after the one picked, round to the
    /// ones before it, and the picked one last. With none picked, from the start.
    /// </summary>
    /// <param name="picked">The picked game's place in the list, or -1.</param>
    public static List<T> After<T>(IReadOnlyList<T> all, int picked) =>
        Enumerable.Range(1, all.Count).Select(i => all[(picked + i) % all.Count]).ToList();

    /// <summary>A time as the menu shows it.</summary>
    public static string Describe(int seconds) => seconds switch
    {
        <= 0 => "Off",
        < 60 => $"{seconds} s",
        _ => $"{seconds / 60} min"
    };
}
