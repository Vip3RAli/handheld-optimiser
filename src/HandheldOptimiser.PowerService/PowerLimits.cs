namespace HandheldOptimiser.PowerService;

/// <summary>Sustained (SPL), 2-minute slow (sPPT), and 10-second fast (fPPT) package power limits in watts.</summary>
internal readonly record struct PowerEnvelope(int Sustained, int Slow, int Fast);

/// <summary>
/// What the Game Bar widget's power limit means. With a frame-rate target it is the most TDP Engine may
/// use; with none it is a limit held as it is, like Armoury Crate's Manual mode. 0 is Auto: TDP Engine's
/// usual range, or Armoury Crate's own limit.
/// </summary>
internal static class PowerLimits
{
    public const int AcSlowBoostCeiling = 43;
    public const int AcFastBoostCeiling = 53;
    public const int AcBoostCutBelowLimit = 3;
    public const int AcBoostResumeBelowLimit = 7;

    /// <summary>The range with the power limit as its top, kept between the bottom and the highest allowed.</summary>
    public static AutoTdpSettings WithTop(AutoTdpSettings settings, int powerLimit) =>
        powerLimit > 0
            ? settings with { MaxWatts = Math.Clamp(powerLimit, settings.MinWatts, AutoTdpProtocol.HighestWatts) }
            : settings;

    /// <summary>The limit to hold as it is, or null when there is a target or the limit is Auto.</summary>
    public static int? Fixed(int targetFps, int powerLimit) =>
        targetFps == 0 && powerLimit > 0
            ? Math.Clamp(powerLimit, AutoTdpProtocol.LowestWatts, AutoTdpProtocol.HighestWatts)
            : null;

    /// <summary>
    /// AC boost bursts (sPPT/fPPT above SPL) are allowed in fixed-wattage mode and while Auto TDP is
    /// waiting on a loading screen or shader compile, but kept flat during active closed-loop control
    /// so temporary boosts do not trick the controller into lowering SPL too far.
    /// </summary>
    public static bool AllowAcBoost(bool acBoostEnabled, AutoTdpState? controllerState) =>
        acBoostEnabled && controllerState is null or AutoTdpState.Waiting;

    /// <summary>
    /// Updates whether AC boost bursts are thermally suppressed, cutting off at 3 degrees under the limit
    /// and staying off until the processor cools to 7 degrees under it so bursts do not chatter across one degree.
    /// </summary>
    public static bool NextThermalCut(bool currentlyCut, int? temperature, int temperatureLimit) =>
        temperature is not { } temp ? currentlyCut
        : currentlyCut ? temp > temperatureLimit - AcBoostResumeBelowLimit
        : temp >= temperatureLimit - AcBoostCutBelowLimit;

    /// <summary>
    /// Computes the power envelope currently desired given AC boost state, power source, and thermal margin.
    /// </summary>
    public static PowerEnvelope DesiredEnvelope(int watts, bool acBoostEnabled, AutoTdpState? controllerState,
        bool onBattery, int? temperature, int temperatureLimit, bool thermallyCut = false) =>
        Envelope(watts, AllowAcBoost(acBoostEnabled, controllerState), onBattery, temperature, temperatureLimit, thermallyCut);

    /// <summary>
    /// Returns the active slow burst wattage while AC boost bursts are firing, so the fan controller ramps
    /// for 28 to 43 W bursts even when the sustained SPL floor is lower.
    /// </summary>
    public static int? EffectiveFanWatts(int? watts, PowerEnvelope? envelope) =>
        watts is { } baseWatts && envelope is { } active && active.Slow > baseWatts
            ? active.Slow
            : watts;

    /// <summary>
    /// Computes SPL/sPPT/fPPT limits. Flat by default, on battery, or near the temperature limit; when
    /// plugged in with <paramref name="allowAcBoost"/> and thermal headroom, grants ASUS-style short bursts
    /// up to 43 W slow / 53 W fast for faster shader compilation and level loads.
    /// </summary>
    public static PowerEnvelope Envelope(int watts, bool allowAcBoost, bool onBattery, int? temperature, int temperatureLimit,
        bool thermallyCut = false)
    {
        if (!allowAcBoost || onBattery || NextThermalCut(thermallyCut, temperature, temperatureLimit))
        {
            return new PowerEnvelope(watts, watts, watts);
        }

        var slow = Math.Clamp(watts + 13, watts, AcSlowBoostCeiling);
        var fast = Math.Clamp(watts + 23, slow, AcFastBoostCeiling);
        return new PowerEnvelope(watts, slow, fast);
    }
}
