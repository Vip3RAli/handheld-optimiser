namespace HandheldOptimiser.PowerService;

/// <summary>
/// The fans in Auto: a step from 0 to 10, written as <see cref="FanCurves.Blend"/>'s curve. Finer than
/// Dynamic's three curves, so the fans can rise a little for boost without jumping to full. It follows the
/// temperature, steps up as soon as the power limit jumps or boost turns on, before the heat arrives, and
/// comes down one step at a time, so the fans ease off rather than drop. Pure: asked once a tick.
/// </summary>
internal sealed class FineFans
{
    public const int Steps = 10;

    /// <summary>How long a lower step has to be right before the fans come down one step.</summary>
    public static readonly TimeSpan StepDownAfter = TimeSpan.FromSeconds(15);

    // The temperature range the steps spread over, in degrees under TDP Engine's temperature limit: step 0 at
    // the first and 10 at the second, where Dynamic goes to Full.
    private const int QuietUnderLimit = 20;
    private const int FullUnderLimit = 3;

    // At or above these wattages, the fans spin up at a minimum step before the heat arrives.
    private const int HighPowerWatts = 20;
    private const int HighPowerStep = 5;
    private const int BurstPowerWatts = 28;
    private const int BurstPowerStep = 7;
    private const int HeavyBurstWatts = 35;
    private const int HeavyBurstStep = 8;

    // A rise of the power limit this big this fast, a rapid temperature surge, or boost turning on lifts
    // the fans this many steps before the chip reaches the temperature limit.
    private const int JumpWatts = 5;
    private static readonly TimeSpan JumpWindow = TimeSpan.FromSeconds(10);
    private const int TempSpikeDegrees = 5;
    private static readonly TimeSpan TempSpikeWindow = TimeSpan.FromSeconds(5);
    private const int EarlySteps = 2;

    // While boost is on, the fans never run below this step.
    private const int BoostFloor = 4;

    // The fans come down only once the temperature is this far under what the step they run at wants. A
    // temperature sitting on the line between two steps swapped them every 20 to 60 seconds for a whole
    // evening of Fortnite (2026-10-29).
    public const int StepDownMargin = 3;

    private readonly Queue<(DateTime At, int Watts)> _recentWatts = new();
    private readonly Queue<(DateTime At, int Degrees)> _recentTemperatures = new();
    private int _step = -1;
    private bool _boost;
    private DateTime? _lowerSince;

    /// <summary>The step to run now, 0 to <see cref="Steps"/>.</summary>
    /// <param name="temperature">The processor's temperature, or null when it could not be read.</param>
    /// <param name="watts">The power limit set now, or null when none is.</param>
    /// <param name="topWatts">The top of the power range now.</param>
    /// <param name="temperatureLimit">TDP Engine's temperature limit, which the steps are measured from.</param>
    /// <param name="boost">Whether the processor's boost is on.</param>
    public int Pick(DateTime now, int? temperature, int? watts, int topWatts, int temperatureLimit, bool boost)
    {
        // Without a temperature it keeps what it has, or starts in the middle.
        var floor = Floor(now, watts, topWatts, boost);
        int wanted, keep;
        if (temperature is { } degrees)
        {
            wanted = ForTemperature(degrees, temperatureLimit);
            keep = ForTemperature(degrees + StepDownMargin, temperatureLimit);
            if (TemperatureSpiked(now, degrees))
            {
                wanted = Math.Max(wanted + EarlySteps, Math.Max(_step, 0) + EarlySteps);
                keep = Math.Max(keep, wanted);
            }
        }
        else
        {
            wanted = Math.Max(_step, HighPowerStep);
            keep = Math.Max(_step, HighPowerStep);
        }

        Step(now, Math.Clamp(Math.Max(wanted, floor), 0, Steps), Math.Clamp(Math.Max(keep, floor), 0, Steps));
        return _step;
    }

    /// <summary>The lowest step the power limit and boost allow, whatever the temperature.</summary>
    private int Floor(DateTime now, int? watts, int topWatts, bool boost)
    {
        var floor = 0;
        if (watts is { } power)
        {
            if (power >= HeavyBurstWatts)
            {
                floor = HeavyBurstStep;
            }
            else if (power >= BurstPowerWatts)
            {
                floor = BurstPowerStep;
            }
            else if (power >= HighPowerWatts)
            {
                floor = HighPowerStep;
            }

            if (Jumped(now, power))
            {
                floor = Math.Max(floor, Math.Max(_step, 0) + EarlySteps);
            }
        }

        if (boost && !_boost)
        {
            floor = Math.Max(floor, Math.Max(_step, 0) + EarlySteps);
        }

        _boost = boost;
        return boost ? Math.Max(floor, BoostFloor) : floor;
    }

    private static int ForTemperature(int degrees, int limit)
    {
        var quiet = limit - QuietUnderLimit;
        var full = limit - FullUnderLimit;
        return degrees <= quiet ? 0
            : degrees >= full ? Steps
            : (int)Math.Round((double)(degrees - quiet) * Steps / (full - quiet), MidpointRounding.AwayFromZero);
    }

    /// <summary>Whether the power limit rose by <see cref="JumpWatts"/> within <see cref="JumpWindow"/>. A jump counts once.</summary>
    private bool Jumped(DateTime now, int watts)
    {
        while (_recentWatts.Count > 0 && now - _recentWatts.Peek().At > JumpWindow)
        {
            _recentWatts.Dequeue();
        }

        var jumped = _recentWatts.Count > 0 && watts - _recentWatts.Min(reading => reading.Watts) >= JumpWatts;
        if (jumped)
        {
            _recentWatts.Clear();
        }

        _recentWatts.Enqueue((now, watts));
        return jumped;
    }

    /// <summary>Whether the processor heated by <see cref="TempSpikeDegrees"/> within <see cref="TempSpikeWindow"/>. Counts once.</summary>
    private bool TemperatureSpiked(DateTime now, int degrees)
    {
        while (_recentTemperatures.Count > 0 && now - _recentTemperatures.Peek().At > TempSpikeWindow)
        {
            _recentTemperatures.Dequeue();
        }

        var spiked = _recentTemperatures.Count > 0 && degrees - _recentTemperatures.Min(reading => reading.Degrees) >= TempSpikeDegrees;
        if (spiked)
        {
            _recentTemperatures.Clear();
        }

        _recentTemperatures.Enqueue((now, degrees));
        return spiked;
    }

    /// <param name="wanted">The step the temperature and power want now, which the fans rise to at once.</param>
    /// <param name="keep">The step wanted were it <see cref="StepDownMargin"/> degrees hotter. The fans come down only once this is lower.</param>
    private void Step(DateTime now, int wanted, int keep)
    {
        if (_step < 0 || wanted > _step)
        {
            _step = wanted;
            _lowerSince = null;
        }
        else if (keep >= _step)
        {
            _lowerSince = null;
        }
        else if (_lowerSince is not { } since)
        {
            _lowerSince = now;
        }
        else if (now - since >= StepDownAfter)
        {
            // One step, and the next waits its own 15 seconds.
            _step--;
            _lowerSince = _step > keep ? now : null;
        }
    }
}
