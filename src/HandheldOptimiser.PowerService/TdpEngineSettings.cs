using Microsoft.Win32;

namespace HandheldOptimiser.PowerService;

/// <summary>
/// TDP Engine's own saved settings, in HKLM beside its crash note: Auto or Manual, the power limit and fans
/// last chosen in Manual, so Manual comes back as the player left it, the frame rate last held in Auto, and the player's own CPU boost while an
/// Auto session holds it, so a crash still gives it back. Read once as the service starts; a value that
/// cannot be read counts as missing, and Auto is the mode when none is saved.
/// </summary>
internal sealed class TdpEngineSettings
{
    private const string Key = @"SOFTWARE\HandheldOptimiser\TdpEngine";
    private const string ModeValue = "Mode";
    private const string ManualPowerLimitValue = "ManualPowerLimit";
    private const string ManualFansValue = "ManualFans";
    private const string AutoTargetFpsValue = "AutoTargetFps";
    private const string AcBoostBurstsValue = "AcBoostBursts";
    private const string DesktopFansValue = "DesktopFans";
    private const string PlayerBoostPluggedInValue = "PlayerBoostPluggedIn";
    private const string PlayerBoostOnBatteryValue = "PlayerBoostOnBattery";

    public TdpEngineSettings()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            Auto = AutoMode.IsAuto(key?.GetValue(ModeValue) as string);
            ManualPowerLimit = key?.GetValue(ManualPowerLimitValue) is int watts ? watts : 0;
            ManualFans = key?.GetValue(ManualFansValue) is string { Length: > 0 } fans ? fans : null;
            AutoTargetFps = key?.GetValue(AutoTargetFpsValue) is int target ? target : 0;
            AcBoostBursts = key?.GetValue(AcBoostBurstsValue) is 1;
            DesktopFans = key?.GetValue(DesktopFansValue) is string { Length: > 0 } desktopFans
                && AutoTdpProtocol.FanModes.Contains(desktopFans) ? desktopFans : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Write($"Could not read TDP Engine's mode, so it runs in Auto: {ex.Message}");
        }
    }

    /// <summary>Whether TDP Engine picks the power limit and fans itself. CPU boost is the player's either way.</summary>
    public bool Auto { get; private set; } = true;

    /// <summary>The power limit last chosen in Manual, or 0 for Auto.</summary>
    public int ManualPowerLimit { get; private set; }

    /// <summary>The fans last chosen in Manual, or null for the Ally's own.</summary>
    public string? ManualFans { get; private set; }

    /// <summary>
    /// The frame rate an Auto session last held, 0 for none, for a session TDP Engine starts by itself for a
    /// game launched outside the library.
    /// </summary>
    public int AutoTargetFps { get; private set; }

    /// <summary>Whether to allow short-term sPPT/fPPT boost bursts on AC power instead of flat wattage.</summary>
    public bool AcBoostBursts { get; private set; }

    /// <summary>Fan curve applied in Auto mode outside games and full screen, or null for the Ally's own.</summary>
    public string? DesktopFans { get; private set; }

    /// <summary>Saves the frame rate an Auto session holds, when it changed.</summary>
    public void SaveAutoTarget(int targetFps)
    {
        if (targetFps == AutoTargetFps)
        {
            return;
        }

        AutoTargetFps = targetFps;
        Write(key => key.SetValue(AutoTargetFpsValue, targetFps, RegistryValueKind.DWord));
    }

    /// <summary>The mode's name for a status.</summary>
    public string ModeName => Auto ? AutoTdpProtocol.AutoModeName : AutoTdpProtocol.ManualMode;

    /// <summary>The status with Auto or Manual, and the last manual choices.</summary>
    public AutoTdpStatus AddTo(AutoTdpStatus status) =>
        status with
        {
            Mode = ModeName,
            ManualPowerLimit = ManualPowerLimit,
            ManualFans = ManualFans,
            AcBoostBursts = AcBoostBursts,
            DesktopFans = DesktopFans
        };

    public void SetMode(bool auto)
    {
        Auto = auto;
        Write(key => key.SetValue(ModeValue, ModeName));
    }

    public void SetAcBoostBursts(bool allow)
    {
        if (allow == AcBoostBursts)
        {
            return;
        }

        AcBoostBursts = allow;
        Write(key => key.SetValue(AcBoostBurstsValue, allow ? 1 : 0, RegistryValueKind.DWord));
    }

    public void SaveDesktopFans(string? fans)
    {
        var normalized = AutoTdpProtocol.FanModes.Contains(fans) ? fans : null;
        if (normalized == DesktopFans)
        {
            return;
        }

        DesktopFans = normalized;
        Write(key => key.SetValue(DesktopFansValue, normalized ?? string.Empty));
    }

    /// <summary>Saves the power limit and fans chosen in Manual, when they changed.</summary>
    public void SaveManual(int powerLimit, string? fans)
    {
        if (powerLimit == ManualPowerLimit && fans == ManualFans)
        {
            return;
        }

        ManualPowerLimit = powerLimit;
        ManualFans = fans;
        Write(key =>
        {
            key.SetValue(ManualPowerLimitValue, powerLimit, RegistryValueKind.DWord);
            key.SetValue(ManualFansValue, fans ?? string.Empty);
        });
    }

    /// <summary>The player's own boost modes, saved while an Auto session holds them, or null when none are saved.</summary>
    public static BoostModes? SavedPlayerBoost()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            return key?.GetValue(PlayerBoostPluggedInValue) is int pluggedIn && key.GetValue(PlayerBoostOnBatteryValue) is int onBattery
                ? new BoostModes((uint)pluggedIn, (uint)onBattery)
                : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the player's own boost modes, plugged in and on battery, while an Auto session holds them, so
    /// exactly those come back; with null, clears them.
    /// </summary>
    public static void SavePlayerBoost(BoostModes? modes) => Write(key =>
    {
        if (modes is { } saved)
        {
            key.SetValue(PlayerBoostPluggedInValue, (int)saved.PluggedIn, RegistryValueKind.DWord);
            key.SetValue(PlayerBoostOnBatteryValue, (int)saved.OnBattery, RegistryValueKind.DWord);
        }
        else
        {
            key.DeleteValue(PlayerBoostPluggedInValue, throwOnMissingValue: false);
            key.DeleteValue(PlayerBoostOnBatteryValue, throwOnMissingValue: false);
        }
    });

    private static void Write(Action<RegistryKey> write)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(Key);
            write(key);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Write($"Could not save TDP Engine's settings: {ex.Message}");
        }
    }
}
