namespace HandheldOptimiser.HomeLauncher.Library;

internal enum LaunchFocusAction
{
    Wait,
    SwitchToGame,
    Stop
}

/// <summary>
/// Tracks initial focus handoff after launching a game so splash-screen handoffs in Xbox mode do not
/// leave the newly started game behind the library window, without pulling the player back once the
/// game has been in front.
/// </summary>
internal sealed class LaunchFocus
{
    internal static readonly TimeSpan MaxWatch = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan SettledInFrontFor = TimeSpan.FromSeconds(15);
    internal const int MaxAttemptsPerWindow = 3;

    private readonly DateTime _startedAt;
    private readonly Dictionary<nint, int> _attempts = [];
    private readonly HashSet<nint> _seenForeground = [];
    private (nint Handle, DateTime Since)? _frontSince;
    private bool _cancelled;

    public LaunchFocus(DateTime startedAt)
    {
        _startedAt = startedAt;
    }

    public bool GameReachedFront { get; private set; }

    public bool IsDone { get; private set; }

    public void Cancel()
    {
        _cancelled = true;
        IsDone = true;
    }

    public LaunchFocusAction Step(DateTime now, bool libraryInFront, nint gameWindow, nint foregroundWindow, bool foregroundIsGame)
    {
        if (IsDone || _cancelled || now - _startedAt >= MaxWatch)
        {
            IsDone = true;
            return LaunchFocusAction.Stop;
        }

        if (!libraryInFront)
        {
            if (foregroundIsGame && foregroundWindow != 0)
            {
                GameReachedFront = true;
                _seenForeground.Add(foregroundWindow);

                if (_frontSince is { } front && front.Handle == foregroundWindow)
                {
                    if (now - front.Since >= SettledInFrontFor)
                    {
                        IsDone = true;
                        return LaunchFocusAction.Stop;
                    }
                }
                else
                {
                    _frontSince = (foregroundWindow, now);
                }
            }
            else
            {
                _frontSince = null;
            }

            return LaunchFocusAction.Wait;
        }

        _frontSince = null;

        if (gameWindow == 0)
        {
            return LaunchFocusAction.Wait;
        }

        // The player already saw this game window in front and came back to the library.
        if (_seenForeground.Contains(gameWindow))
        {
            IsDone = true;
            return LaunchFocusAction.Stop;
        }

        var attempts = _attempts.GetValueOrDefault(gameWindow);
        if (attempts >= MaxAttemptsPerWindow)
        {
            return LaunchFocusAction.Wait;
        }

        _attempts[gameWindow] = attempts + 1;
        return LaunchFocusAction.SwitchToGame;
    }
}
