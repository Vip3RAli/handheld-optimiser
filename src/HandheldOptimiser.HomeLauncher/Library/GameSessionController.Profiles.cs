using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed partial class GameSessionController
{
    // ===== Per-game profiles =====

    /// <summary>
    /// Resolves the Radeon Chill override for launch: explicit per-game Chill=off or AntiLag=on wins;
    /// otherwise an explicit Chill FPS cap, explicit Chill=on, or Auto TDP's Chill pairing applies.
    /// </summary>
    public static (bool? Chill, int? ChillFps) EffectiveChillTarget(
        GameProfile profile, int autoTdpFps, bool autoTdpChillCap)
    {
        if (profile.Chill is false || profile.AntiLag is true)
        {
            return (profile.Chill, null);
        }

        if (profile.ChillFps is { } explicitFps)
        {
            return (true, explicitFps);
        }

        if (profile.Chill is true)
        {
            return (true, null);
        }

        if (autoTdpChillCap && autoTdpFps > 0)
        {
            return (true, autoTdpFps);
        }

        return (null, null);
    }

    /// <summary>The settings from before a profiled game started. Only what its profile changed is set.</summary>
    private sealed record SavedSettings(Game Game, DateTime StartedAt, PowerMode? PowerMode, int? RefreshRate, int? Brightness,
        Resolution? Resolution = null, string? CpuBoostMode = null, bool? AcBoostBursts = null, bool? FreeSync = null,
        bool ControllerModeHeld = false, bool? Rsr = null, bool? Afmf = null, bool? AntiLag = null,
        bool? Chill = null, int? ChillMin = null, int? ChillMax = null, bool? VariBright = null);

    private SavedSettings? _saved;

    /// <summary>
    /// Refresh rate to apply for a game launch: handheld/shared rates are skipped when docked on an external
    /// display unless the player explicitly configured a rate in the plugged-in profile slot.
    /// </summary>
    internal static int? EffectiveRefreshRate(GameProfile launchProfile, GameProfile pluggedProfile, bool isDocked) =>
        isDocked ? pluggedProfile.RefreshRate : launchProfile.RefreshRate;

    /// <summary>Switches to a game's profile as it starts, keeping what it replaces.</summary>
    private void ApplyProfile(Game game, GameProfile profile, bool? effectiveChill = null, int? effectiveChillFps = null, bool isDocked = false)
    {
        PowerMode? savedMode = null;
        if (profile.PowerMode is { } mode && PowerModes.Read() is { } currentMode && currentMode != mode)
        {
            if (PowerModes.Set(mode))
            {
                savedMode = currentMode;
            }
            else
            {
                Program.Log($"Could not switch to the power mode in {game.Key}'s profile");
            }
        }

        Resolution? savedResolution = null;
        int? savedRefresh = null;
        var targetRefresh = EffectiveRefreshRate(profile, GameProfiles.For(game, ProfileSlot.PluggedIn), isDocked);
        var currentResolution = profile.Resolution is not null ? Resolutions.Read()?.Current : null;
        // A new size can come with a different refresh rate, so the rate is kept to put back as well.
        var currentRefresh = targetRefresh is not null || currentResolution is not null ? RefreshRates.Read()?.Current : null;

        // Change size and refresh rate in one temporary mode switch whenever both change so there is one flicker,
        // and never write temporary per-game modes to the registry in case the game or device loses power.
        var refreshApplied = false;
        if (profile.Resolution is { } size && currentResolution is not null && currentResolution != size)
        {
            int? requestedRefresh = targetRefresh is { } hz && currentRefresh != hz ? hz : null;
            if (Resolutions.Set(size, requestedRefresh, persist: false) is { } sizeError)
            {
                Program.Log($"Could not switch to the resolution in {game.Key}'s profile: {sizeError}");
            }
            else
            {
                savedResolution = currentResolution;
                savedRefresh = currentRefresh;
                refreshApplied = requestedRefresh is not null;
            }
        }

        if (!refreshApplied && targetRefresh is { } hertz && currentRefresh is not null && currentRefresh != hertz)
        {
            if (RefreshRates.Set(hertz, persist: false) is { } error)
            {
                Program.Log($"Could not switch to the refresh rate in {game.Key}'s profile: {error}");
            }
            else
            {
                savedRefresh ??= currentRefresh;
            }
        }

        _saved = new SavedSettings(game, DateTime.UtcNow, savedMode, savedRefresh, null, savedResolution);

        if (profile.Brightness is { } level)
        {
            _ = ApplyProfileBrightnessAsync(game, level);
        }

        if (profile.CpuBoostMode is not null || profile.AcBoostBursts is not null
            || profile.FreeSync is not null || profile.ControllerMode is not null
            || profile.Rsr is not null || profile.Afmf is not null
            || profile.AntiLag is not null || profile.VariBright is not null
            || effectiveChill is not null || effectiveChillFps is not null)
        {
            _ = ApplyProfilePowerServiceAsync(game, profile, effectiveChill, effectiveChillFps);
        }

        Program.Log($"Switched to {game.Key}'s profile");
    }

    private async Task ApplyProfileBrightnessAsync(Game game, int level)
    {
        // WMI is slow, so the reading and the change both happen off the UI thread.
        var before = await Task.Run(() => Brightness.Read() is { } now && now != level && Brightness.Set(level) ? now : (int?)null);
        if (before is null)
        {
            return;
        }

        if (_saved is { } saved && saved.Game == game)
        {
            _saved = saved with { Brightness = before };
        }
        else
        {
            // The game closed or another started while WMI ran: put the brightness back right away.
            _ = Task.Run(() => Brightness.Set(before.Value));
        }
    }

    private async Task ApplyProfilePowerServiceAsync(Game game, GameProfile profile, bool? effectiveChill, int? effectiveChillFps)
    {
        // What is read here is what is put back after the game, so the Radeon settings are read now rather than
        // taken from what TDP Engine last knew.
        var changesRadeon = profile.FreeSync is not null || profile.VariBright is not null || profile.Rsr is not null
            || profile.Afmf is not null || profile.AntiLag is not null || effectiveChill is not null;
        if (await AutoTdp.StatusAsync(changesRadeon) is not { } before)
        {
            return;
        }

        string? savedBoost = null;
        if (profile.CpuBoostMode is { } boost && !string.Equals(before.CpuBoostMode, boost, StringComparison.OrdinalIgnoreCase))
        {
            if (await AutoTdp.SetCpuBoostModeAsync(boost) is { Error: null })
            {
                savedBoost = before.CpuBoostMode ?? AutoTdpProtocol.BoostOff;
            }
        }

        bool? savedAcBoost = null;
        if (profile.AcBoostBursts is { } acBoost && before.AcBoostBursts != acBoost)
        {
            if (await AutoTdp.SetAcBoostBurstsAsync(acBoost) is { Error: null })
            {
                savedAcBoost = before.AcBoostBursts;
            }
        }

        bool? savedFreeSync = null;
        if (profile.FreeSync is { } freeSync && before.FreeSync is { } currentFreeSync && currentFreeSync != freeSync)
        {
            if (await AutoTdp.SetFreeSyncAsync(freeSync) is { Error: null })
            {
                savedFreeSync = currentFreeSync;
            }
        }

        bool? savedVariBright = null;
        if (profile.VariBright is { } variBright && before.VariBright is { } currentVariBright && currentVariBright != variBright)
        {
            if (await AutoTdp.SetVariBrightAsync(variBright) is { Error: null })
            {
                savedVariBright = currentVariBright;
            }
        }

        bool? savedRsr = null;
        if (profile.Rsr is { } rsr && before.Rsr is { } currentRsr && currentRsr != rsr)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.RsrName, rsr) is { Error: null })
            {
                savedRsr = currentRsr;
            }
        }

        bool? savedAfmf = null;
        if (profile.Afmf is { } afmf && before.Afmf is { } currentAfmf && currentAfmf != afmf)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.AfmfName, afmf) is { Error: null })
            {
                savedAfmf = currentAfmf;
            }
        }

        bool? savedAntiLag = null;
        bool? savedChill = null;
        int? savedChillMin = null;
        int? savedChillMax = null;

        if (profile.AntiLag is { } antiLag && before.AntiLag is { } currentAntiLag && currentAntiLag != antiLag)
        {
            if (await AutoTdp.SetRadeonAsync(RadeonState.AntiLagName, antiLag) is { Error: null })
            {
                savedAntiLag = currentAntiLag;
                if (antiLag && before.Chill is true)
                {
                    savedChill = true;
                    savedChillMin = before.ChillMin;
                    savedChillMax = before.ChillMax;
                }
            }
        }

        if (effectiveChill is { } chill)
        {
            if (before.Chill is { } currentChill && currentChill != chill)
            {
                if (await AutoTdp.SetRadeonAsync(RadeonState.ChillName, chill) is { Error: null })
                {
                    savedChill ??= currentChill;
                    if (chill && before.AntiLag is true)
                    {
                        savedAntiLag ??= true;
                    }
                }
            }

            if (chill && effectiveChillFps is { } chillFps)
            {
                var changedMin = before.ChillMin is { } curMin && curMin != chillFps;
                var changedMax = before.ChillMax is { } curMax && curMax != chillFps;
                if (changedMin)
                {
                    _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMinName, chillFps);
                    savedChillMin ??= before.ChillMin;
                }

                if (changedMax)
                {
                    _ = await AutoTdp.SetRadeonValueAsync(RadeonState.ChillMaxName, chillFps);
                    savedChillMax ??= before.ChillMax;
                }
            }
        }

        var heldControls = false;
        if (profile.ControllerMode is { } controls && before.Replacing && before.ControllerConnected
            && !string.Equals(before.ControllerMode, controls, StringComparison.OrdinalIgnoreCase))
        {
            if (await AutoTdp.SetControllerModeAsync(controls, temporary: true) is { Error: null })
            {
                heldControls = true;
            }
        }

        if (savedBoost is null && savedAcBoost is null && savedFreeSync is null && !heldControls
            && savedRsr is null && savedAfmf is null && savedAntiLag is null
            && savedChill is null && savedChillMin is null && savedChillMax is null && savedVariBright is null)
        {
            return;
        }

        if (_saved is { } saved && saved.Game == game)
        {
            _saved = saved with
            {
                CpuBoostMode = savedBoost,
                AcBoostBursts = savedAcBoost,
                FreeSync = savedFreeSync,
                ControllerModeHeld = heldControls,
                Rsr = savedRsr,
                Afmf = savedAfmf,
                AntiLag = savedAntiLag,
                Chill = savedChill,
                ChillMin = savedChillMin,
                ChillMax = savedChillMax,
                VariBright = savedVariBright
            };
        }
        else
        {
            await RestorePowerServiceAsync(new SavedSettings(game, DateTime.UtcNow, null, null, null, null,
                savedBoost, savedAcBoost, savedFreeSync, heldControls, savedRsr, savedAfmf, savedAntiLag,
                savedChill, savedChillMin, savedChillMax, savedVariBright));
        }
    }

    /// <summary>Puts back the settings a profiled game replaced, if any.</summary>
    private void RestoreProfileSettings(bool wait = false)
    {
        if (_saved is not { } saved)
        {
            return;
        }

        _saved = null;

        if (saved.PowerMode is { } mode)
        {
            PowerModes.Set(mode);
        }

        var refreshRestored = false;
        if (saved.Resolution is { } size)
        {
            if (Resolutions.Set(size, saved.RefreshRate, persist: false) is { } sizeError)
            {
                Program.Log($"Could not put the resolution back: {sizeError}");
            }
            else
            {
                refreshRestored = saved.RefreshRate is not null;
            }
        }

        if (!refreshRestored && saved.RefreshRate is { } hertz && RefreshRates.Set(hertz, persist: false) is { } error)
        {
            Program.Log($"Could not put the refresh rate back: {error}");
        }

        Task? brightnessRestore = null;
        if (saved.Brightness is { } level)
        {
            brightnessRestore = Task.Run(() => Brightness.Set(level));
        }

        Task? serviceRestore = null;
        if (saved.CpuBoostMode is not null || saved.AcBoostBursts is not null
            || saved.FreeSync is not null || saved.ControllerModeHeld
            || saved.Rsr is not null || saved.Afmf is not null
            || saved.AntiLag is not null || saved.Chill is not null
            || saved.ChillMin is not null || saved.ChillMax is not null
            || saved.VariBright is not null)
        {
            serviceRestore = RestorePowerServiceAsync(saved);
        }

        if (wait)
        {
            try
            {
                var pending = new[] { brightnessRestore, serviceRestore }.Where(t => t is not null).Cast<Task>().ToArray();
                if (pending.Length > 0)
                {
                    Task.WaitAll(pending, TimeSpan.FromSeconds(3));
                }
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
            }
        }

        Program.Log($"Put back the settings {saved.Game.Key}'s profile replaced");
    }

    internal static IReadOnlyList<(string Feature, bool? SwitchValue, int? NumericValue)> BuildRadeonRestorePlan(
        bool? rsr, bool? afmf, bool? antiLag, bool? chill, int? chillMin, int? chillMax)
    {
        var steps = new List<(string Feature, bool? SwitchValue, int? NumericValue)>();
        if (rsr is { } rsrVal)
        {
            steps.Add((RadeonState.RsrName, rsrVal, null));
        }

        if (afmf is { } afmfVal)
        {
            steps.Add((RadeonState.AfmfName, afmfVal, null));
        }

        // Anti-Lag and Chill are mutually exclusive in the driver, so turn off the active one first,
        // then turn the other back on, and only then write Chill's min/max FPS (ADLX rejects SetFPS while Chill is off).
        if (chill is false)
        {
            steps.Add((RadeonState.ChillName, false, null));
        }

        if (antiLag is false)
        {
            steps.Add((RadeonState.AntiLagName, false, null));
        }

        if (chill is true)
        {
            steps.Add((RadeonState.ChillName, true, null));
        }

        if (antiLag is true)
        {
            steps.Add((RadeonState.AntiLagName, true, null));
        }

        if (chillMin is { } min)
        {
            steps.Add((RadeonState.ChillMinName, null, min));
        }

        if (chillMax is { } max)
        {
            steps.Add((RadeonState.ChillMaxName, null, max));
        }

        return steps;
    }

    private static async Task RestorePowerServiceAsync(SavedSettings saved)
    {
        if (saved.CpuBoostMode is { } boost)
        {
            _ = await AutoTdp.SetCpuBoostModeAsync(boost);
        }

        if (saved.AcBoostBursts is { } acBoost)
        {
            _ = await AutoTdp.SetAcBoostBurstsAsync(acBoost);
        }

        if (saved.FreeSync is { } freeSync)
        {
            _ = await AutoTdp.SetFreeSyncAsync(freeSync);
        }

        if (saved.VariBright is { } variBright)
        {
            _ = await AutoTdp.SetVariBrightAsync(variBright);
        }

        foreach (var (feature, switchValue, numericValue) in BuildRadeonRestorePlan(
            saved.Rsr, saved.Afmf, saved.AntiLag, saved.Chill, saved.ChillMin, saved.ChillMax))
        {
            if (switchValue is { } on)
            {
                _ = await AutoTdp.SetRadeonAsync(feature, on);
            }
            else if (numericValue is { } number)
            {
                _ = await AutoTdp.SetRadeonValueAsync(feature, number);
            }
        }

        if (saved.ControllerModeHeld)
        {
            _ = await AutoTdp.ReleaseControllerModeAsync();
        }
    }

}
