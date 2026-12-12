namespace HandheldOptimiser.PowerService;

/// <summary>What the player asked TDP Engine for.</summary>
/// <param name="TargetFps">The frame rate to hold.</param>
/// <param name="MinWatts">The lowest power limit it may go to.</param>
/// <param name="MaxWatts">The highest power limit it may go to.</param>
/// <param name="TemperatureLimit">The processor temperature, in °C, it lowers the power limit at, whatever the frame rate.</param>
internal sealed record AutoTdpSettings(int TargetFps, int MinWatts, int MaxWatts, int TemperatureLimit);

/// <summary>
/// Finds the lowest power limit that holds a target frame rate. It is fed one reading a second and
/// answers with a new power limit when one is due. No hardware here, so it can be tested on its own.
///
/// Controllers like this tend to go wrong in a few known ways, and each has its own guard:
/// - Chasing noise. Decisions use the middle of three seconds of readings, a change waits for its effect
///   before the next one, and there is a band just under the target where nothing changes. A step down
///   needs 10 seconds of spare frames, not three: quick up, slow down.
/// - Chasing hitches and spikes. Some games jump between a few frames and hundreds from one second to
///   the next (level changes, uncapped menus, stutters). A second that far from the others is not
///   something power fixes, so nothing changes until the readings agree again.
/// - Sawing at an edge. A game capped at the target sits there at any power limit above the edge, so
///   stepping down eventually costs frames, and a noisy frame rate near the target does the same. Each
///   raise becomes a floor that is not stepped below for 30 seconds, doubling up to 4 minutes when the
///   raise came soon after a step down.
/// - Burning power for nothing. A game held back by its processor or its own cap gains nothing from
///   more power. Two raises in a row that gain under 3% are taken back and the limit held for a minute.
///   A game that is already at the top limit has no raises to judge, as when a game idles at a menu
///   that runs at 30 fps. After a minute there, short of the target, it tries a quarter less. If that
///   costs under 15% of the frame rate the lower limit is held as above, and it keeps stepping down
///   while nothing is lost. A step that costs frames is taken back, and the next try waits twice as long.
///   An idle menu's frame rate wanders far from one second to the next, so these steps are judged on
///   10 seconds, the two highest and two lowest left out, rather than the middle of 3.
/// - Holding a cap the game has outgrown. When a hold runs out, one step up of a quarter decides: a gain
///   of 15%, with most seconds above the old ones, hands the game back to the usual raises, and anything
///   less holds the limit again.
/// - Holding a low limit after the game wakes. A held limit is let go straight to the top when the
///   first seconds after a pause fall well under the frames it was held at, or when most of 10 seconds
///   have moved 20% from them, either way, for 4 seconds, as when the player goes from a menu or a sleep
///   screen back into a match.
/// - Reacting to loading screens and pauses. Under 5 frames a second nothing changes.
/// - Heat. At the temperature limit the power limit comes down whatever the frame rate, and climbs back
///   only a watt every 20 seconds once it has cooled a few degrees. Reached twice within 10 minutes, the
///   limit stays a watt under where it was reached for 10 minutes, rather than climbing back into it.
/// </summary>
internal sealed class AutoTdpController
{
    private const int Window = 3;
    private const double MinFrames = 5;

    // Readings this far from the middle one, below or above, make the window too unsteady to act on.
    private const double Unsteady = 2;

    // Below this share of the target the power goes up; at or above Comfortable it may come down.
    private const double Below = 0.97;
    private const double Comfortable = 0.99;
    private const double SteadyLow = 0.97;

    // A raise has to gain this much to count.
    private const double Gain = 1.03;
    private const int WastedRaises = 2;

    // A step down from the top is judged on the middle of 10 seconds rather than 3, and may cost up to 15%:
    // an idle menu's frame rate swings more than that from one second to the next. A held limit is let go
    // when three quarters of the last 10 seconds have moved 20% from where it was held, for 4 seconds running.
    private const int StepDownWindow = 10;
    private const double StepDownLoss = 0.85;
    private const double HeldMoved = 0.20;

    // With no target (Auto's "most frames for the power"), a step down may cost only this much, and is judged
    // against the frame rate at the top rather than the step before, so small losses cannot add up: frames
    // that power still buys are not given away.
    private const double NoTargetLoss = 0.95;

    // P95 frametime equivalent FPS must stay at or above this share of target before lowering power.
    private const double StutterFloor = 0.85;

    // A step down takes a quarter of the limit, at least 2 W: big enough that a game the power is helping
    // loses well over the 15% allowed, where a game that gains nothing from it loses nothing.
    private const int StepDownShare = 4;
    private const int SmallestStepDown = 2;

    private const int CoolBy = 3;
    private const int WarmMargin = 2;
    private const int HeatStep = 2;

    private static readonly TimeSpan SettleAfterRaise = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SettleAfterLower = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SettleAfterHeat = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstFloorHold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestFloorHold = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan RecentlyLowered = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NoGainHold = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestNoGainHold = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan CoolRaiseEvery = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan HeldMovedFor = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FirstStepDownWait = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestStepDownWait = TimeSpan.FromMinutes(4);

    private AutoTdpSettings _settings;
    private readonly Queue<double> _readings = new();

    // The same readings over a longer window, for judging a step down from the top.
    private readonly Queue<double> _longReadings = new();

    // P95 frametime equivalent FPS over the longer window, so stutters keep power from stepping down.
    private readonly Queue<double> _lowReadings = new();

    private DateTime _nextChange = DateTime.MinValue;

    // The last change and the frame rate before it, judged once it has had time to work.
    private (Step Kind, int From, double FpsBefore)? _judging;

    // With no target, the frame rate at the top limit, taken as it last stepped down from there, which every
    // step down is judged against until it steps down from the top again.
    private double? _topFps;

    // The game needed this much, so the limit is not stepped below it until the time given.
    private int _floor;
    private int _bouncedFloor;
    private DateTime _lastLowered = DateTime.MinValue;
    private DateTime _floorUntil = DateTime.MinValue;
    private TimeSpan _floorHold = FirstFloorHold;

    // Raises that gained nothing, and the limit they started from.
    private int _wasted;
    private int _wastedFrom;
    private double _wastedFromFps;
    private int _noGainCap;
    private DateTime _noGainUntil = DateTime.MinValue;
    private TimeSpan _noGainHold = NoGainHold;
    private int _cleanLowers;

    // The frame rate when the limit was held, to let it go when the game changes, and since when it has
    // been far from it.
    private double _noGainFps;
    private DateTime? _movedSince;

    // Short of the target at the top limit: since when, how long before a step down is tried, and
    // whether a step down just cost nothing, so the next one comes without waiting.
    private DateTime? _atTopSince;
    private TimeSpan _stepDownWait = FirstStepDownWait;
    private bool _steppingDown;

    // A limit is held because power bought nothing, so it is checked with a step up when the hold runs out.
    private bool _heldNoGain;

    // A pause (under 5 frames a second) came while a limit was held, as when a game wakes from a sleep
    // screen or loads. If the first seconds after it are this far short of the frames held at, the game
    // has changed, and the limit goes straight to the top.
    private bool _pausedWhileHeld;
    private const double AfterPauseShort = 0.8;

    // A step up has to gain this much to show the power helps again: a game that needs the power gains
    // about 20% from a quarter more watts, where an idle menu's middle reading wanders by 10%.
    private const double StepUpGain = 1.15;

    // The longer window's high quarter before a step up, which most seconds after it have to beat.
    private double _stepUpBeforeHigh;

    // Set by heat: the limit stays at or under this until it has cooled, then climbs back slowly.
    private bool _hot;
    private int? _heatCeiling;
    private DateTime _nextCoolRaise = DateTime.MinValue;

    // When the temperature limit was last reached, and, once it has been reached twice within HeatMemory,
    // a ceiling a watt under where it was reached, kept for HeatMemory after the last time.
    private static readonly TimeSpan HeatMemory = TimeSpan.FromMinutes(10);
    private DateTime _lastHeatHit = DateTime.MinValue;
    private int? _rememberedHeat;
    private DateTime _rememberedUntil = DateTime.MinValue;

    // Session-level settled wattage tracking for remembering what the game actually needed.
    private const int MinLearnedSeconds = 30;
    private readonly int[] _gameplayWatts = new int[AutoTdpProtocol.HighestWatts + 1];
    private int _gameplaySeconds;
    private readonly int[] _noGainWatts = new int[AutoTdpProtocol.HighestWatts + 1];
    private int _noGainSeconds;

    public AutoTdpController(AutoTdpSettings settings, int startWatts)
    {
        _settings = settings;
        Watts = Math.Clamp(startWatts, settings.MinWatts, settings.MaxWatts);
        _floor = settings.MinWatts;
    }

    /// <summary>The power limit in watts it wants right now.</summary>
    public int Watts { get; private set; }

    public AutoTdpState State { get; private set; } = AutoTdpState.Settling;

    /// <summary>The frame rate its last decision went on: the middle of the last few seconds, not one second's count.</summary>
    public double? DecidedFps { get; private set; }

    /// <summary>The settled gameplay power limit to remember when the session ends, or null when not enough data.</summary>
    public int? LearnedWatts =>
        _gameplaySeconds >= MinLearnedSeconds && _gameplaySeconds >= _noGainSeconds
            ? MedianWatts(_gameplayWatts, null, _gameplaySeconds)
        : _gameplaySeconds + _noGainSeconds >= MinLearnedSeconds
            ? MedianWatts(_gameplayWatts, _noGainWatts, _gameplaySeconds + _noGainSeconds)
        : null;

    /// <summary>One second's reading.</summary>
    /// <param name="fps">The game's frames in the last second.</param>
    /// <param name="temperature">The processor's temperature in °C, or null when it cannot be read.</param>
    /// <param name="lowFps">Optional P95 frametime equivalent FPS for stutter awareness.</param>
    /// <returns>The new power limit when it should change, otherwise null.</returns>
    public int? Tick(DateTime now, double fps, double? temperature, double? lowFps = null)
    {
        var result = TickCore(now, fps, temperature, lowFps);
        RecordSettled();
        return result;
    }

    private int? TickCore(DateTime now, double fps, double? temperature, double? lowFps)
    {
        if (CoolDown(now, temperature, gameplay: fps >= MinFrames) is { } cooler)
        {
            return cooler;
        }

        if (_hot)
        {
            _wasted = 0;
            return null;
        }

        if (fps < MinFrames)
        {
            // Whatever was being judged is lost in the pause.
            _readings.Clear();
            _longReadings.Clear();
            _lowReadings.Clear();
            _judging = null;
            _wasted = 0;
            _cleanLowers = 0;
            _pausedWhileHeld = IsHeld(now);
            State = AutoTdpState.Waiting;
            return null;
        }

        if (now < _nextChange)
        {
            State = AutoTdpState.Settling;
            return null;
        }

        _readings.Enqueue(fps);
        while (_readings.Count > Window)
        {
            _readings.Dequeue();
        }

        _longReadings.Enqueue(fps);
        while (_longReadings.Count > StepDownWindow)
        {
            _longReadings.Dequeue();
        }

        _lowReadings.Enqueue(lowFps ?? fps);
        while (_lowReadings.Count > StepDownWindow)
        {
            _lowReadings.Dequeue();
        }

        if (_readings.Count < Window)
        {
            State = AutoTdpState.Settling;
            return null;
        }

        var sorted = _readings.Order().ToArray();
        var middle = sorted[sorted.Length / 2];
        var target = (double)_settings.TargetFps;

        // Checked before the window is judged steady, as a game waking up is anything but.
        if (_pausedWhileHeld)
        {
            _pausedWhileHeld = false;
            if (IsHeld(now) && middle < _noGainFps * AfterPauseShort && middle < target * Below)
            {
                return BackToTop(now);
            }
        }
        var low = sorted[0];
        var unsteady = low * Unsteady < middle || sorted[^1] > middle * Unsteady;

        // Steps down and back up are judged on the longer window, which already leaves out hitches and
        // spikes. An idle menu has a stray second every few, so a step judged that way is kept through one:
        // dropping it left the limit wherever the step had put it, and the raises took over from there.
        var longJudge = _judging is { Kind: Step.Down or Step.Up };

        if (unsteady && !longJudge)
        {
            // A hitch or a spike: whatever was being judged is lost in it too.
            _judging = null;
            _wasted = 0;
            State = AutoTdpState.Settling;
            return null;
        }

        if (longJudge && _longReadings.Count < StepDownWindow)
        {
            State = AutoTdpState.Settling;
            return null;
        }

        if (Judge(now, longJudge ? LongMiddle() : middle) is { } takenBack)
        {
            return takenBack;
        }

        if (unsteady)
        {
            // The step has been judged, but nothing new is decided on an unsteady window.
            State = AutoTdpState.Settling;
            return null;
        }

        DecidedFps = middle;

        // Measured on the longer window, and only when three quarters of its seconds have moved: an idle
        // menu's seconds stray 20% either way all the time, so its middle wanders that far now and then,
        // and a hold let go there handed the limit to raises judged on three noisy seconds, which climbed
        // to the top. A new scene moves nearly every second at once.
        if (middle < target * Below && now < _noGainUntil && _longReadings.Count >= StepDownWindow && HeldMovedAway())
        {
            // The game changed, so what power could not do before it may do now.
            _movedSince ??= now;
            if (now - _movedSince >= HeldMovedFor)
            {
                // Either way the game has changed, so straight to the top rather than climbing back three
                // watts at a time. Fewer frames is what power fixes. More frames means the cap the limit was
                // held for has gone: Fortnite keeps its 30 fps for a minute after waking from its sleep
                // screen, then rose to 55 on the 12 W held for it on 2026-10-31, and took two minutes
                // climbing from there to the 30 W the match needed.
                return BackToTop(now);
            }
        }
        else
        {
            _movedSince = null;
        }

        if (middle < target * Below)
        {
            var ceiling = Ceiling(now);

            // A held limit is not let go on a timer, which would hand it back to raises judged on three
            // noisy seconds. One step up, judged like the steps down, decides.
            if (_heldNoGain && now >= _noGainUntil)
            {
                return StepUp(now, ceiling);
            }

            if (Watts >= ceiling)
            {
                if (HeatCapped(now, ceiling))
                {
                    _atTopSince = null;
                    State = AutoTdpState.TooHot;
                    return null;
                }

                State = now < _noGainUntil ? AutoTdpState.NoGain : AutoTdpState.AtMaximum;
                return StepDown(now, middle);
            }

            _atTopSince = null;

            // Already right below the temperature limit: let the fans catch up rather than pushing into a cut.
            if (temperature is { } warm && warm >= _settings.TemperatureLimit - WarmMargin)
            {
                State = AutoTdpState.Holding;
                return null;
            }

            var shortBy = (target - middle) / target;
            var step = shortBy > 0.25 ? 3 : shortBy > 0.12 ? 2 : 1;
            var raised = Math.Min(Watts + step, ceiling);

            // What the game needs for now, so not stepped below until the hold is over. Short of frames
            // soon after a step down means that step went too far, so the hold doubles each time and keeps
            // that longer memory across further climbs until lowering succeeds cleanly.
            if (now - _lastLowered < RecentlyLowered)
            {
                _floorHold = _floorHold * 2 > LongestFloorHold ? LongestFloorHold : _floorHold * 2;
                _lastLowered = DateTime.MinValue;
                _bouncedFloor = Math.Max(_bouncedFloor, raised);
            }
            else if (_bouncedFloor > 0)
            {
                _bouncedFloor = Math.Max(_bouncedFloor, raised);
            }

            _floor = raised;
            _floorUntil = now + _floorHold;

            State = AutoTdpState.Raising;
            _cleanLowers = 0;
            _judging = (Step.Raise, Watts, middle);
            return Change(now, raised, SettleAfterRaise);
        }

        // At the target, so whatever was held from the top no longer matters.
        ClearNoGain();
        if (middle >= target * Comfortable && low >= target * SteadyLow)
        {
            var floor = now < _floorUntil ? Math.Max(_floor, _settings.MinWatts) : _settings.MinWatts;
            if (Watts <= floor || !SustainedSpare(target))
            {
                State = AutoTdpState.Holding;
                return null;
            }

            _cleanLowers++;
            var nearBouncedEdge = _bouncedFloor > 0 && Watts <= _bouncedFloor + 2;
            var spare = (LongMiddle() - target) / target;
            var step = spare > 0.60 ? 3 : (spare > 0.25 || (_cleanLowers >= 3 && !nearBouncedEdge)) ? 2 : 1;
            if (_cleanLowers >= 3 && Watts < _bouncedFloor - 2)
            {
                _floorHold = FirstFloorHold;
                _bouncedFloor = 0;
            }

            State = AutoTdpState.Lowering;
            _lastLowered = now;
            return Change(now, Math.Max(Watts - step, floor), SettleAfterLower);
        }

        State = AutoTdpState.Holding;
        return null;
    }

    /// <summary>Lowers the limit at the temperature limit, and lets it back up slowly once cooler.</summary>
    private int? CoolDown(DateTime now, double? temperature, bool gameplay)
    {
        if (temperature is not { } degrees)
        {
            return null;
        }

        if (degrees >= _settings.TemperatureLimit)
        {
            // Loading-screen shader spikes at 0 fps still cut power right away to cool the chip, without
            // counting toward the 10-minute gameplay heat ceiling.
            if (!_hot && gameplay)
            {
                RememberHeat(now);
            }

            _hot = true;
        }
        else if (degrees <= _settings.TemperatureLimit - CoolBy)
        {
            _hot = false;
        }

        if (_hot)
        {
            State = AutoTdpState.TooHot;
            _judging = null;

            // Only at or over the limit does it cut. Between the limit and a few degrees under it, the cut
            // so far is holding the temperature, so it holds too rather than sliding on down to the minimum.
            if (degrees >= _settings.TemperatureLimit && now >= _nextChange && Watts > _settings.MinWatts)
            {
                _cleanLowers = 0;
                var overshoot = degrees - _settings.TemperatureLimit;
                var cut = overshoot >= 8 ? HeatStep * 2 : overshoot >= 4 ? HeatStep + 1 : HeatStep;
                var cooler = Math.Max(Watts - cut, _settings.MinWatts);
                _heatCeiling = cooler;
                _nextCoolRaise = now + CoolRaiseEvery;
                _readings.Clear();
                return Change(now, cooler, SettleAfterHeat);
            }

            return null;
        }

        // Cooled: the ceiling rises a watt at a time, so it does not run straight back into the limit.
        if (_heatCeiling is { } ceiling && now >= _nextCoolRaise)
        {
            _heatCeiling = ceiling + 1 >= _settings.MaxWatts ? null : ceiling + 1;
            _nextCoolRaise = now + CoolRaiseEvery;
        }

        return null;
    }

    /// <summary>
    /// The temperature limit has just been reached. A second time within <see cref="HeatMemory"/> means the
    /// slow climb back after cooling leads straight into it again, as it did 15 times in two hours of
    /// Fortnite on the Ally on 2026-10-21. So the limit is kept a watt under where it was reached, until
    /// <see cref="HeatMemory"/> passes with no more heat. Reached again under that, it goes a watt lower.
    /// </summary>
    private void RememberHeat(DateTime now)
    {
        if (now - _lastHeatHit <= HeatMemory)
        {
            _rememberedHeat = Math.Max(Watts - 1, _settings.MinWatts);
            _rememberedUntil = now + HeatMemory;
        }

        _lastHeatHit = now;
    }

    /// <summary>Weighs the last change now it has had time to work. Returns a limit when a change is taken back.</summary>
    private int? Judge(DateTime now, double fps)
    {
        if (_judging is not { } last)
        {
            return null;
        }

        _judging = null;
        if (last.Kind == Step.Down)
        {
            var kept = _settings.TargetFps == AutoTdpProtocol.NoTargetFps
                ? fps >= (_topFps ?? last.FpsBefore) * NoTargetLoss
                : fps >= last.FpsBefore * StepDownLoss;
            if (kept)
            {
                // Nothing lost: held here, and the next step down comes as soon as this one has settled.
                _noGainHold = NoGainHold;
                Hold(now, Watts, fps);
                _steppingDown = true;
                _stepDownWait = FirstStepDownWait;
                State = AutoTdpState.NoGain;
                return null;
            }

            // It cost frames: back up, and wait longer before trying again.
            _steppingDown = false;
            _atTopSince = now;
            _stepDownWait = _stepDownWait * 2 > LongestStepDownWait ? LongestStepDownWait : _stepDownWait * 2;
            if (now < _noGainUntil)
            {
                _noGainCap = last.From;
            }

            return Change(now, last.From, SettleAfterRaise);
        }

        if (last.Kind == Step.Up)
        {
            // Most of the seconds have to rise, not only the average: an idle menu's average wanders 15% by
            // noise alone now and then, and a pass handed it to raises that then climbed to the top.
            var plannedStep = Math.Max(SmallestStepDown, last.From / StepDownShare);
            var actualStep = Watts - last.From;
            var requiredGain = actualStep > 0 && actualStep < plannedStep
                ? 1.0 + Math.Max(0.02, (StepUpGain - 1.0) * actualStep / plannedStep)
                : StepUpGain;
            if (fps >= last.FpsBefore * requiredGain && LowQuarter() > _stepUpBeforeHigh)
            {
                // The power helps again: back to the usual raises and steps down.
                ClearNoGain();
                return null;
            }

            // Still nothing for it: back down, and held there longer each time.
            _noGainHold = _noGainHold * 2 > LongestNoGainHold ? LongestNoGainHold : _noGainHold * 2;
            Hold(now, last.From, last.FpsBefore);
            State = AutoTdpState.NoGain;
            return Change(now, last.From, SettleAfterLower);
        }

        if (last.Kind == Step.Raise)
        {
            if (fps >= last.FpsBefore * RequiredRaiseGain(last.From, Watts))
            {
                _wasted = 0;
                return null;
            }

            if (_wasted++ == 0)
            {
                _wastedFrom = last.From;
                _wastedFromFps = last.FpsBefore;
            }

            if (_wasted < WastedRaises)
            {
                return null;
            }

            if (Watts > _wastedFrom && _wastedFromFps > 0 && fps >= _wastedFromFps * RequiredRaiseGain(_wastedFrom, Watts))
            {
                _wasted = 0;
                return null;
            }

            // More power did nothing: back to where the raises started, and stay there a while.
            _wasted = 0;
            Hold(now, _wastedFrom, fps);
            State = AutoTdpState.NoGain;
            return _wastedFrom < Watts ? Change(now, _wastedFrom, SettleAfterLower) : null;
        }

        return null;
    }

    /// <summary>Whether a limit is held because power bought nothing.</summary>
    private bool IsHeld(DateTime now) => _heldNoGain || now < _noGainUntil;

    /// <summary>
    /// Lets a held limit go and goes straight to the highest limit allowed now. The game has changed and
    /// needs the power: Fortnite wakes from its 30 fps sleep into a match that ran at 8 fps on the 7 W held
    /// for the sleep, and climbing back three watts at a time, or waiting out the hold, left it chugging for
    /// up to a minute and a half on the Ally on 2026-10-30. Quick up, slow down: the usual steps down find
    /// the limit the match needs from there.
    /// </summary>
    private void ClearNoGain()
    {
        _noGainUntil = DateTime.MinValue;
        _noGainHold = NoGainHold;
        _heldNoGain = false;
        _steppingDown = false;
        _movedSince = null;
        _atTopSince = null;
        _wasted = 0;
        _stepDownWait = FirstStepDownWait;
        _topFps = null;
    }

    private static double RequiredRaiseGain(int fromWatts, int toWatts)
    {
        if (fromWatts <= 0 || toWatts <= fromWatts)
        {
            return Gain;
        }

        var powerRatio = (double)(toWatts - fromWatts) / fromWatts;
        return 1.0 + Math.Clamp(powerRatio * 0.35, 0.01, Gain - 1.0);
    }

    private void RecordSettled()
    {
        if (Watts is < AutoTdpProtocol.LowestWatts or > AutoTdpProtocol.HighestWatts)
        {
            return;
        }

        if (State is AutoTdpState.Holding or AutoTdpState.AtMaximum)
        {
            _gameplayWatts[Watts]++;
            _gameplaySeconds++;
        }
        else if (State == AutoTdpState.NoGain)
        {
            _noGainWatts[Watts]++;
            _noGainSeconds++;
        }
    }

    private static int MedianWatts(int[] primary, int[]? secondary, int total)
    {
        var midpoint = (total + 1) / 2;
        var seen = 0;
        for (var w = AutoTdpProtocol.LowestWatts; w <= AutoTdpProtocol.HighestWatts; w++)
        {
            seen += primary[w] + (secondary is null ? 0 : secondary[w]);
            if (seen >= midpoint)
            {
                return w;
            }
        }

        return AutoTdpProtocol.LowestWatts;
    }

    private int? BackToTop(DateTime now)
    {
        ClearNoGain();
        _cleanLowers = 0;
        _judging = null;
        State = AutoTdpState.Raising;
        return Change(now, Ceiling(now), SettleAfterRaise);
    }

    /// <summary>
    /// Keeps the limit at or under this for <see cref="_noGainHold"/>, or until the frame rate moves. When
    /// the hold runs out, a step up decides whether the power helps again.
    /// </summary>
    private void Hold(DateTime now, int watts, double fps)
    {
        _noGainCap = watts;
        _noGainUntil = now + _noGainHold;
        _noGainFps = fps;
        _heldNoGain = true;
    }

    /// <summary>
    /// Short of the target at the highest limit it may use: after a while there, tries a step down to see
    /// whether the power is buying anything. Returns the lower limit when it tries one.
    /// </summary>
    private int? StepDown(DateTime now, double fps)
    {
        if (Watts <= _settings.MinWatts)
        {
            return null;
        }

        _atTopSince ??= now;
        if (!_steppingDown && now - _atTopSince < _stepDownWait)
        {
            return null;
        }

        // Judged against the same longer window, taken before the step.
        var before = _longReadings.Count >= StepDownWindow ? LongMiddle() : fps;
        if (Watts >= _settings.MaxWatts || _topFps is null)
        {
            _topFps = before;
        }

        _judging = (Step.Down, Watts, before);
        return Change(now, Watts - Math.Max(SmallestStepDown, Watts / StepDownShare), SettleAfterLower);
    }

    /// <summary>When a limit stepped down to from the top runs out: one step up, to see whether the power helps again.</summary>
    private int? StepUp(DateTime now, int ceiling)
    {
        if (Watts >= ceiling)
        {
            _heldNoGain = false;
            return null;
        }

        State = AutoTdpState.NoGain;
        var full = _longReadings.Count >= StepDownWindow;
        _judging = (Step.Up, Watts, full ? LongMiddle() : DecidedFps ?? 0);
        _stepUpBeforeHigh = full ? HighQuarter() : 0;
        var target = Math.Min(Watts + Math.Max(SmallestStepDown, Watts / StepDownShare), ceiling);
        return Change(now, target, SettleAfterLower);
    }

    /// <summary>The longer window's reading a quarter of the way up: three quarters of its seconds are at or above it.</summary>
    private double LowQuarter()
    {
        var sorted = _longReadings.Order().ToArray();
        return sorted[sorted.Length / 4];
    }

    /// <summary>The longer window's reading a quarter of the way down: three quarters of its seconds are at or under it.</summary>
    private double HighQuarter()
    {
        var sorted = _longReadings.Order().ToArray();
        return sorted[^(sorted.Length / 4 + 1)];
    }

    /// <summary>
    /// The longer window's frame rate: the average once its two highest and two lowest seconds are dropped.
    /// Steadier than the middle reading when every second wanders, as at an idle menu, and a hitch or a
    /// spike still cannot pull it.
    /// </summary>
    private double LongMiddle()
    {
        var sorted = _longReadings.Order().ToArray();
        var trim = sorted.Length >= StepDownWindow ? 2 : 0;
        return sorted[trim..^trim].Average();
    }

    /// <summary>
    /// Whether the game has had frames to spare for long enough to give up a watt: a full 10 seconds since
    /// the last change, its trimmed average at the target and three quarters of its seconds at it too, so
    /// a game that sits just under the target cannot pass on a few lucky seconds and a spike. Raises
    /// go on three seconds, as a game short of frames stutters; a step down waits, as a few seconds over the
    /// target is usually a light moment (the sky, a menu) and not spare power. On the Ally on 2026-10-21,
    /// Fortnite at 60 fps was stepped down on three seconds 56 times in two hours, at a median of 69 fps,
    /// and most were raised again within half a minute.
    /// </summary>
    private bool FrametimesSteady(double target)
    {
        if (_lowReadings.Count == 0)
        {
            return true;
        }

        var sorted = _lowReadings.Order().ToArray();
        return sorted[sorted.Length / 2] >= target * StutterFloor;
    }

    private bool SustainedSpare(double target) =>
        _longReadings.Count >= StepDownWindow &&
        LongMiddle() >= target * Comfortable &&
        LowQuarter() >= target * Comfortable &&
        FrametimesSteady(target);

    /// <summary>
    /// Whether three quarters of the longer window's seconds are 20% above, or 20% below, the frame rate
    /// the limit was held at.
    /// </summary>
    private bool HeldMovedAway() =>
        LowQuarter() > _noGainFps * (1 + HeldMoved) || HighQuarter() < _noGainFps * (1 - HeldMoved);

    private enum Step
    {
        Raise,

        /// <summary>A step down from the top, to see whether the power was buying anything.</summary>
        Down,

        /// <summary>A step back up once a limit stepped down to has been held, to see whether the power helps again.</summary>
        Up
    }

    /// <summary>
    /// Updates the upper power limit in place (e.g. when plugging in or unplugging the charger),
    /// preserving learned wattage history, heat memory, and floor state. Returns the new wattage
    /// when the current limit had to be clamped down, otherwise null.
    /// </summary>
    public int? SetMaxWatts(DateTime now, int maxWatts)
    {
        maxWatts = Math.Max(maxWatts, _settings.MinWatts);
        if (maxWatts == _settings.MaxWatts)
        {
            return null;
        }

        _settings = _settings with { MaxWatts = maxWatts };
        if (_floor > maxWatts)
        {
            _floor = maxWatts;
        }

        if (_bouncedFloor > maxWatts)
        {
            _bouncedFloor = maxWatts;
        }

        if (_heatCeiling is { } heat && heat >= maxWatts)
        {
            _heatCeiling = null;
        }

        if (Watts > maxWatts)
        {
            _judging = null;
            return Change(now, maxWatts, SettleAfterLower);
        }

        return null;
    }

    private bool HeatCapped(DateTime now, int ceiling) =>
        ceiling < _settings.MaxWatts
        && (now >= _noGainUntil || ceiling < _noGainCap)
        && ((_heatCeiling is { } heat && heat <= ceiling)
            || (_rememberedHeat is { } remembered && now < _rememberedUntil && remembered <= ceiling));

    private int Ceiling(DateTime now)
    {
        var ceiling = _settings.MaxWatts;
        if (now < _noGainUntil)
        {
            ceiling = Math.Min(ceiling, _noGainCap);
        }

        if (_heatCeiling is { } heat)
        {
            ceiling = Math.Min(ceiling, heat);
        }

        if (_rememberedHeat is { } remembered && now < _rememberedUntil)
        {
            ceiling = Math.Min(ceiling, remembered);
        }

        return ceiling;
    }

    private int? Change(DateTime now, int watts, TimeSpan settle)
    {
        watts = Math.Clamp(watts, _settings.MinWatts, _settings.MaxWatts);
        _nextChange = now + settle;
        _readings.Clear();
        _longReadings.Clear();
        _lowReadings.Clear();
        if (watts == Watts)
        {
            return null;
        }

        Watts = watts;
        return watts;
    }
}
