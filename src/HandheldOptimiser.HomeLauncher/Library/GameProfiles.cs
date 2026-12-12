using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using HandheldOptimiser.PowerService;
using Microsoft.Win32;

namespace HandheldOptimiser.HomeLauncher.Library;

internal enum ProfileSlot
{
    Default,
    Battery,
    PluggedIn
}

/// <summary>
/// The settings a game is played with, switched to when it starts from the library. A null part leaves
/// that setting as it is.
/// </summary>
/// <param name="CloseApps">Whether to close the background programs for this game, whatever the library's
/// own setting. Null follows that setting.</param>
/// <param name="Resolution">The screen size to play at, such as 1280 x 720 to stretch the battery.</param>
/// <param name="AutoTdpFps">The frame rate TDP Engine holds this game at, whatever the library's own setting:
/// 0 for off. Null follows that setting.</param>
/// <param name="FanCurve">The fan curve for this game, one of <see cref="AutoTdp.FanChoices"/>, whatever the
/// library's own setting. Null follows that setting.</param>
/// <param name="CpuBoostMode">The CPU boost mode for this game, one of <see cref="AutoTdp.CpuBoostModes"/>.</param>
/// <param name="AcBoostBursts">Whether short AC boost bursts (sPPT/fPPT) are allowed while playing on AC.</param>
/// <param name="FreeSync">Whether AMD FreeSync VRR is enabled for this game.</param>
/// <param name="MaxWatts">Optional maximum TDP ceiling (7 to 30 W) for TDP Engine during this game.</param>
/// <param name="ControllerMode">Optional Ally controller mode (<see cref="AutoTdp.ControllerModes"/>) held during this game.</param>
/// <param name="Rsr">Whether Radeon Super Resolution is enabled for this game.</param>
/// <param name="Afmf">Whether AMD Fluid Motion Frames is enabled for this game.</param>
/// <param name="AntiLag">Whether Radeon Anti-Lag is enabled for this game.</param>
/// <param name="Chill">Whether Radeon Chill is enabled for this game.</param>
/// <param name="ChillFps">Optional Radeon Chill FPS cap applied when <paramref name="Chill"/> is enabled.</param>
/// <param name="VariBright">Whether AMD Vari-Bright is enabled for this game.</param>
internal sealed record GameProfile(PowerMode? PowerMode, int? RefreshRate, int? Brightness, bool? CloseApps = null,
    Resolution? Resolution = null, int? AutoTdpFps = null, string? FanCurve = null, string? CpuBoostMode = null,
    bool? AcBoostBursts = null, bool? FreeSync = null, int? MaxWatts = null, string? ControllerMode = null,
    bool? Rsr = null, bool? Afmf = null, bool? AntiLag = null, bool? Chill = null, int? ChillFps = null,
    bool? VariBright = null)
{
    public static readonly GameProfile None = new(null, null, null);

    /// <summary>Whether it changes any of the device or service settings applied and restored around the game.</summary>
    public bool IsEmpty => PowerMode is null && RefreshRate is null && Brightness is null && Resolution is null
        && CpuBoostMode is null && AcBoostBursts is null && FreeSync is null && ControllerMode is null
        && Rsr is null && Afmf is null && AntiLag is null && Chill is null && ChillFps is null
        && VariBright is null;

    /// <summary>Whether this profile configures any per-game override, including TDP Engine or close-apps behaviour.</summary>
    public bool HasAny => !IsEmpty || CloseApps is not null || AutoTdpFps is not null || FanCurve is not null || MaxWatts is not null;

    /// <summary>Combines this profile over <paramref name="fallback"/>, taking non-null fields from this profile first.</summary>
    public GameProfile MergeOver(GameProfile fallback) => new(
        PowerMode: PowerMode ?? fallback.PowerMode,
        RefreshRate: RefreshRate ?? fallback.RefreshRate,
        Brightness: Brightness ?? fallback.Brightness,
        CloseApps: CloseApps ?? fallback.CloseApps,
        Resolution: Resolution ?? fallback.Resolution,
        AutoTdpFps: AutoTdpFps ?? fallback.AutoTdpFps,
        FanCurve: FanCurve ?? fallback.FanCurve,
        CpuBoostMode: CpuBoostMode ?? fallback.CpuBoostMode,
        AcBoostBursts: AcBoostBursts ?? fallback.AcBoostBursts,
        FreeSync: FreeSync ?? fallback.FreeSync,
        MaxWatts: MaxWatts ?? fallback.MaxWatts,
        ControllerMode: ControllerMode ?? fallback.ControllerMode,
        Rsr: Rsr ?? fallback.Rsr,
        Afmf: Afmf ?? fallback.Afmf,
        AntiLag: AntiLag ?? fallback.AntiLag,
        Chill: Chill ?? fallback.Chill,
        ChillFps: ChillFps ?? fallback.ChillFps,
        VariBright: VariBright ?? fallback.VariBright);

    /// <summary>A one-line summary for the quick actions menu.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (PowerMode is { } mode)
        {
            parts.Add(PowerModes.Name(mode));
        }

        if (Resolution is { } size)
        {
            parts.Add(size.ToString());
        }

        if (RefreshRate is { } hertz)
        {
            parts.Add($"{hertz} Hz");
        }

        if (Brightness is { } brightness)
        {
            parts.Add($"{brightness}% brightness");
        }

        if (CloseApps is { } close)
        {
            parts.Add(close ? "closes background programs" : "leaves background programs running");
        }

        if (AutoTdpFps is { } fps)
        {
            parts.Add(fps > 0 ? $"TDP Engine at {fps} fps" : "TDP Engine off");
        }

        if (MaxWatts is { } watts)
        {
            parts.Add($"{watts} W max");
        }

        if (FanCurve is { } fans)
        {
            parts.Add($"{AutoTdp.FanName(fans)} fans");
        }

        if (CpuBoostMode is { } boost)
        {
            parts.Add($"CPU boost {AutoTdp.CpuBoostName(boost).ToLowerInvariant()}");
        }

        if (AcBoostBursts is { } acBoost)
        {
            parts.Add(acBoost ? "AC boost on" : "AC boost off");
        }

        if (FreeSync is { } freeSync)
        {
            parts.Add(freeSync ? "FreeSync on" : "FreeSync off");
        }

        if (VariBright is { } variBright)
        {
            parts.Add(variBright ? "Vari-Bright on" : "Vari-Bright off");
        }

        if (Rsr is { } rsr)
        {
            parts.Add(rsr ? "RSR on" : "RSR off");
        }

        if (Afmf is { } afmf)
        {
            parts.Add(afmf ? "AFMF on" : "AFMF off");
        }

        if (AntiLag is { } antiLag)
        {
            parts.Add(antiLag ? "Anti-Lag on" : "Anti-Lag off");
        }

        if (Chill is { } chill)
        {
            parts.Add(chill ? (ChillFps is { } c ? $"Chill {c} fps" : "Chill on") : "Chill off");
        }

        if (ControllerMode is { } controls)
        {
            parts.Add($"{AutoTdp.ControllerModeName(controls).ToLowerInvariant()} controls");
        }

        return parts.Count == 0 ? "Not set. Plays with your current settings" : string.Join(", ", parts);
    }
}

/// <summary>Each game's profile, one value per game key, as "power=performance;res=1280x720;hz=60;brightness=50;fps=60;fan=quiet".</summary>
internal static class GameProfiles
{
    private const string ProfilesKey = Program.SettingsKey + @"\Profiles";
    private static readonly ConcurrentDictionary<string, GameProfile> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearCache() => Cache.Clear();

    public static string SlotKey(string gameKey, ProfileSlot slot) => slot switch
    {
        ProfileSlot.Battery => $"{gameKey}@battery",
        ProfileSlot.PluggedIn => $"{gameKey}@plugged",
        _ => gameKey
    };

    public static GameProfile For(Game game, ProfileSlot slot = ProfileSlot.Default) =>
        Cache.GetOrAdd(SlotKey(game.Key, slot), ReadFromRegistry);

    public static bool HasAnySlot(Game game) =>
        For(game, ProfileSlot.Default).HasAny
        || For(game, ProfileSlot.Battery).HasAny
        || For(game, ProfileSlot.PluggedIn).HasAny;

    public static GameProfile ResolveForLaunch(
        GameProfile shared, GameProfile battery, GameProfile pluggedIn, bool onBattery, bool isDocked)
    {
        var specific = onBattery && !isDocked ? battery : pluggedIn;
        return specific.MergeOver(shared);
    }

    public static GameProfile ForLaunch(Game game, bool onBattery, bool isDocked) =>
        ResolveForLaunch(
            For(game, ProfileSlot.Default),
            For(game, ProfileSlot.Battery),
            For(game, ProfileSlot.PluggedIn),
            onBattery,
            isDocked);

    private static GameProfile ReadFromRegistry(string gameKey)
    {
        string? text;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ProfilesKey);
            text = key?.GetValue(gameKey) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return GameProfile.None;
        }

        return string.IsNullOrWhiteSpace(text) ? GameProfile.None : Parse(text);
    }

    /// <summary>A profile from its stored text. Parts that cannot be read are left as Don't change.</summary>
    public static GameProfile Parse(string text)
    {
        PowerMode? mode = null;
        Resolution? resolution = null;
        int? hertz = null;
        int? brightness = null;
        bool? closeApps = null;
        int? autoTdp = null;
        string? fans = null;
        string? boost = null;
        bool? acBoost = null;
        bool? freeSync = null;
        int? maxWatts = null;
        string? controls = null;
        bool? rsr = null;
        bool? afmf = null;
        bool? antiLag = null;
        bool? chill = null;
        int? chillFps = null;
        bool? variBright = null;

        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (name, value) = part.Split('=', 2, StringSplitOptions.TrimEntries) is [var n, var v] ? (n, v) : (part, "");
            switch (name.ToLowerInvariant())
            {
                case "power" when Enum.TryParse<PowerMode>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed):
                    mode = parsed;
                    break;
                case "res" when Resolution.Parse(value) is { } parsed:
                    resolution = parsed;
                    break;
                case "hz" when int.TryParse(value, out var parsed) && parsed > 1:
                    hertz = parsed;
                    break;
                case "brightness" when int.TryParse(value, out var parsed) && parsed is >= 0 and <= 100:
                    brightness = parsed;
                    break;
                case "closeapps" when value is "on" or "off":
                    closeApps = value == "on";
                    break;
                case "fps" when value == "off":
                    autoTdp = 0;
                    break;
                case "fps" when int.TryParse(value, out var parsed) && AutoTdp.FrameRates.Contains(parsed):
                    autoTdp = parsed;
                    break;
                case "fan" when AutoTdp.FanChoices.Contains(value):
                    fans = value;
                    break;
                case "boost":
                {
                    var normalized = value.ToLowerInvariant();
                    if (AutoTdp.CpuBoostModes.Contains(normalized))
                    {
                        boost = normalized;
                    }
                    break;
                }
                case "acboost" when value is "on" or "off":
                    acBoost = value == "on";
                    break;
                case "freesync" when value is "on" or "off":
                    freeSync = value == "on";
                    break;
                case "rsr" when value is "on" or "off":
                    rsr = value == "on";
                    break;
                case "afmf" when value is "on" or "off":
                    afmf = value == "on";
                    break;
                case "antilag" when value is "on" or "off":
                    antiLag = value == "on";
                    break;
                case "chill" when value is "on" or "off":
                    chill = value == "on";
                    break;
                case "chillfps" when int.TryParse(value, out var parsed) && parsed is >= 30 and <= 300:
                    chillFps = parsed;
                    chill ??= true;
                    break;
                case "varibright" when value is "on" or "off":
                    variBright = value == "on";
                    break;
                case "watts" when int.TryParse(value, out var parsed)
                    && parsed is >= AutoTdpProtocol.LowestWatts and <= AutoTdpProtocol.HighestWatts:
                    maxWatts = parsed;
                    break;
                case "controls":
                {
                    var normalized = value.ToLowerInvariant();
                    if (AutoTdp.ControllerModes.Contains(normalized))
                    {
                        controls = normalized;
                    }
                    break;
                }
            }
        }

        if (chill is false)
        {
            chillFps = null;
        }

        return new GameProfile(mode, hertz, brightness, closeApps, resolution, autoTdp, fans,
            boost, acBoost, freeSync, maxWatts, controls, rsr, afmf, antiLag, chill, chillFps, variBright);
    }

    /// <summary>A profile as stored text, empty when it changes nothing.</summary>
    public static string Format(GameProfile profile)
    {
        var parts = new List<string>();
        if (profile.PowerMode is { } mode)
        {
            parts.Add($"power={mode.ToString().ToLowerInvariant()}");
        }

        if (profile.Resolution is { } size)
        {
            parts.Add($"res={size.Key}");
        }

        if (profile.RefreshRate is { } hertz)
        {
            parts.Add($"hz={hertz}");
        }

        if (profile.Brightness is { } brightness)
        {
            parts.Add($"brightness={brightness}");
        }

        if (profile.CloseApps is { } close)
        {
            parts.Add($"closeapps={(close ? "on" : "off")}");
        }

        if (profile.AutoTdpFps is { } fps)
        {
            parts.Add(fps > 0 ? $"fps={fps}" : "fps=off");
        }

        if (profile.FanCurve is { } fans)
        {
            parts.Add($"fan={fans}");
        }

        if (profile.CpuBoostMode is { } boost)
        {
            parts.Add($"boost={boost}");
        }

        if (profile.AcBoostBursts is { } acBoost)
        {
            parts.Add($"acboost={(acBoost ? "on" : "off")}");
        }

        if (profile.FreeSync is { } freeSync)
        {
            parts.Add($"freesync={(freeSync ? "on" : "off")}");
        }

        if (profile.VariBright is { } variBright)
        {
            parts.Add($"varibright={(variBright ? "on" : "off")}");
        }

        if (profile.Rsr is { } rsr)
        {
            parts.Add($"rsr={(rsr ? "on" : "off")}");
        }

        if (profile.Afmf is { } afmf)
        {
            parts.Add($"afmf={(afmf ? "on" : "off")}");
        }

        if (profile.AntiLag is { } antiLag)
        {
            parts.Add($"antilag={(antiLag ? "on" : "off")}");
        }

        if (profile.Chill is { } chill)
        {
            parts.Add($"chill={(chill ? "on" : "off")}");
            if (chill && profile.ChillFps is { } chillFps)
            {
                parts.Add($"chillfps={chillFps}");
            }
        }

        if (profile.MaxWatts is { } watts)
        {
            parts.Add($"watts={watts}");
        }

        if (profile.ControllerMode is { } controls)
        {
            parts.Add($"controls={controls}");
        }

        return string.Join(';', parts);
    }

    /// <returns>False when the profile could not be stored.</returns>
    public static bool Save(Game game, GameProfile profile, ProfileSlot slot = ProfileSlot.Default)
    {
        var keyName = SlotKey(game.Key, slot);
        var text = Format(profile);
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ProfilesKey);
            if (text.Length == 0)
            {
                key.DeleteValue(keyName, throwOnMissingValue: false);
                Cache[keyName] = GameProfile.None;
            }
            else
            {
                key.SetValue(keyName, text, RegistryValueKind.String);
                Cache[keyName] = profile;
            }

            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Program.Log($"Could not save the profile for {keyName}: {ex.Message}");
            return false;
        }
    }

    public static string DefaultPresetsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "HandheldOptimiser", "Presets");

    private static readonly JsonSerializerOptions PresetJsonOptions = new() { WriteIndented = true };
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>Exports a game's profile to a shareable JSON preset file and returns the saved path.</summary>
    public static string? ExportPreset(Game game, GameProfile profile, string? folder = null)
    {
        var formatted = Format(profile);
        if (formatted.Length == 0)
        {
            return null;
        }

        var dir = folder ?? DefaultPresetsFolder;
        try
        {
            Directory.CreateDirectory(dir);
            var safeTitle = string.Concat(game.Title.Where(c => !InvalidFileNameChars.Contains(c))).Trim();
            if (safeTitle.Length == 0)
            {
                safeTitle = "game";
            }

            var filePath = Path.Combine(dir, $"{safeTitle}.preset.json");
            var payload = new
            {
                title = game.Title,
                key = game.Key,
                profile = formatted
            };
            var json = JsonSerializer.Serialize(payload, PresetJsonOptions);
            File.WriteAllText(filePath, json);
            return filePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log($"Could not export preset for {game.Key}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Parses a preset from either a JSON preset file or a compact profile string
    /// (<c>power=performance;res=1920x1080;hz=60</c>).
    /// </summary>
    public static GameProfile? ImportPreset(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (File.Exists(trimmed))
        {
            try
            {
                trimmed = File.ReadAllText(trimmed).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("profile", out var p) && p.GetString() is { Length: > 0 } profileStr)
                {
                    var parsed = Parse(profileStr);
                    return Format(parsed).Length > 0 ? parsed : null;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        var direct = Parse(trimmed);
        return Format(direct).Length > 0 ? direct : null;
    }
}
