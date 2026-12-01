using Microsoft.Win32;
using HandheldOptimiser.Models;

namespace HandheldOptimiser.TweakDefinitions;

/// <summary>
/// How Windows schedules the GPU and prioritises the foreground game.
/// </summary>
public static class GraphicsTweaks
{
    public static IReadOnlyList<Tweak> All =>
    [
        GameMode,
        WindowedGames,
        VariableRefreshRate,
        HardwareScheduling
    ];

    private const string GpuPreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string GlobalSettingsValue = "DirectXUserGlobalSettings";
    private const string WindowedSetting = "SwapEffectUpgradeEnable";
    private const string VrrSetting = "VRROptimizeEnable";

    /// <summary>Optimizations for windowed games arrived in Windows 11 build 22557; older builds ignore the setting.</summary>
    private const int FirstWindowedGamesBuild = 22557;

    private static bool HasWindowedGamesSetting => Environment.OSVersion.Version.Build >= FirstWindowedGamesBuild;

    private static RegistryValueSpec GlobalSettings(string value) =>
        new(RegistryRoot.CurrentUser, GpuPreferencesKey, GlobalSettingsValue, value, RegistryValueKind.String);

    private static IEnumerable<string> SettingEntries(string? raw) =>
        (raw ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsSetting(string entry, string name) =>
        entry.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase);

    private static string? ReadSetting(string? raw, string name) =>
        SettingEntries(raw).FirstOrDefault(e => IsSetting(e, name))?[(name.Length + 1)..];

    /// <summary>The same settings string with one entry set, or taken out when <paramref name="value"/> is null.</summary>
    private static string WithSetting(string? raw, string name, string? value)
    {
        var entries = SettingEntries(raw).Where(e => !IsSetting(e, name)).ToList();
        if (value is not null)
        {
            entries.Add($"{name}={value}");
        }

        return entries.Count == 0 ? string.Empty : string.Join(';', entries) + ";";
    }

    public static Tweak WindowedGames => CreateDirectXGlobalSwitchTweak(
        id: "graphics.windowedgames",
        name: "Optimise windowed and borderless games",
        description:
            "Gives DirectX 10 and 11 games in a window or borderless the same low latency as exclusive " +
            "full screen, plus Auto HDR and variable refresh rate. Applies the next time a game starts.",
        settingName: WindowedSetting,
        journalPrefix: "windowed",
        failUnsupportedMessage: "Optimisations for windowed games need Windows 11 22H2 or later.",
        failWriteMessage: "Could not switch on optimisations for windowed games. The console has the detail.",
        okMessage: "Optimisations for windowed games are on.",
        failRevertMessage: "Could not put the windowed games setting back. The console has the detail.",
        okRevertMessage: "Optimisations for windowed games are back as they were.");

    public static Tweak VariableRefreshRate => CreateDirectXGlobalSwitchTweak(
        id: "graphics.vrr",
        name: "Turn on Variable Refresh Rate for windowed games",
        description:
            "Extends FreeSync and Variable Refresh Rate to DirectX 11 and windowed or borderless games " +
            "that do not request it themselves. Applies the next time a game starts.",
        settingName: VrrSetting,
        journalPrefix: "vrr",
        failUnsupportedMessage: "Variable Refresh Rate for windowed games needs Windows 11 22H2 or later.",
        failWriteMessage: "Could not switch on Variable Refresh Rate for windowed games. The console has the detail.",
        okMessage: "Variable Refresh Rate for windowed games is on.",
        failRevertMessage: "Could not put the Variable Refresh Rate setting back. The console has the detail.",
        okRevertMessage: "Variable Refresh Rate for windowed games is back as it was.");

    /// <summary>
    /// Windows keeps DirectX user global toggles as "Name=Value;" entries in a single string shared with
    /// Auto HDR and preferred GPU choices, so apply and revert change only one entry and leave the rest
    /// of the string as they find it.
    /// </summary>
    private static Tweak CreateDirectXGlobalSwitchTweak(
        string id,
        string name,
        string description,
        string settingName,
        string journalPrefix,
        string failUnsupportedMessage,
        string failWriteMessage,
        string okMessage,
        string failRevertMessage,
        string okRevertMessage,
        bool includeInOneClick = true,
        RiskLevel risk = RiskLevel.Safe,
        string? warning = null)
    {
        var previousKey = $"{journalPrefix}.previous";
        var existedKey = $"{journalPrefix}.valueexisted";

        return new()
        {
            Id = id,
            Name = name,
            Description = description,
            Category = TweakCategory.Games,
            Risk = risk,
            Warning = warning,
            IncludeInOneClick = includeInOneClick,
            ScriptRegistryValues = [GlobalSettings($"{settingName}=1;")],

            ScriptDetectIsQuick = true,
            ScriptDetect = (ctx, ct) =>
            {
                if (!HasWindowedGamesSetting)
                {
                    return Task.FromResult(TweakState.Unknown);
                }

                var raw = ctx.Registry.ReadValue(RegistryRoot.CurrentUser, GpuPreferencesKey, GlobalSettingsValue) as string;
                return Task.FromResult(ReadSetting(raw, settingName) == "1" ? TweakState.Applied : TweakState.NotApplied);
            },

            ScriptApply = (ctx, journal, ct) =>
            {
                if (!HasWindowedGamesSetting)
                {
                    return Task.FromResult(TweakResult.Fail(id, failUnsupportedMessage));
                }

                var raw = ctx.Registry.ReadValue(RegistryRoot.CurrentUser, GpuPreferencesKey, GlobalSettingsValue) as string;
                var previous = ReadSetting(raw, settingName);
                if (previous == "1")
                {
                    return Task.FromResult(TweakResult.NoChange(id));
                }

                journal.CapturedState[previousKey] = previous ?? string.Empty;
                if (raw is not null)
                {
                    journal.CapturedState[existedKey] = "1";
                }

                return Task.FromResult(ctx.Registry.WriteValue(GlobalSettings(WithSetting(raw, settingName, "1"))) is null
                    ? TweakResult.Fail(id, failWriteMessage)
                    : TweakResult.Ok(id, okMessage));
            },

            ScriptRevert = (ctx, journal, ct) =>
            {
                if (!journal.CapturedState.TryGetValue(previousKey, out var previous))
                {
                    return Task.FromResult(TweakResult.NoChange(id));
                }

                // Only "0" is ever put back; anything else in the undo data means the entry was not there.
                var raw = ctx.Registry.ReadValue(RegistryRoot.CurrentUser, GpuPreferencesKey, GlobalSettingsValue) as string;
                var restored = WithSetting(raw, settingName, previous == "0" ? "0" : null);

                // Nothing left and no value to begin with: take the value away again rather than leave it empty.
                var ok = restored.Length == 0 && !journal.CapturedState.ContainsKey(existedKey)
                    ? ctx.Registry.RestoreSnapshot(new RegistryValueSnapshot
                    {
                        Root = RegistryRoot.CurrentUser,
                        SubKey = GpuPreferencesKey,
                        ValueName = GlobalSettingsValue,
                        KeyExisted = true,
                        ValueExisted = false
                    })
                    : ctx.Registry.WriteValue(GlobalSettings(restored)) is not null;

                return Task.FromResult(ok
                    ? TweakResult.Ok(id, okRevertMessage)
                    : TweakResult.Fail(id, failRevertMessage));
            },

            PopulateDefaultRollback = (_, journal, _) =>
            {
                journal.CapturedState[previousKey] = "0";
                journal.CapturedState[existedKey] = "1";
                return Task.CompletedTask;
            }
        };
    }

    /// <summary>
    /// AutoGameModeEnabled is the Settings switch itself; AllowAutoGameMode is the older companion value.
    /// Both are set so the result is the same whichever one a given build reads.
    /// </summary>
    public static Tweak GameMode => new()
    {
        Id = "graphics.gamemode",
        Name = "Force Game Mode on",
        Description =
            "Keeps Game Mode on, so Windows prioritises the game and holds back driver installs and " +
            "restart prompts while you play.",
        Category = TweakCategory.Games,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1, RegistryValueKind.DWord, RegistryDefault.Of(0)),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, RegistryValueKind.DWord, RegistryDefault.Of(0))
        ]
    };

    public static Tweak HardwareScheduling => new()
    {
        Id = "graphics.hags",
        Name = "Turn on hardware-accelerated GPU scheduling",
        Description =
            "Lets the GPU manage its own memory and work queue. Can lower input latency, and some " +
            "games need it for frame generation.",
        Category = TweakCategory.Games,
        Risk = RiskLevel.Moderate,
        RequiresReboot = true,
        IncludeInOneClick = false,
        Warning =
            "If a game stutters after the restart, undo this tweak.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, RegistryValueKind.DWord, RegistryDefault.Of(1))
        ]
    };
}
