using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed partial class GameActionsMenu
{
    // ----- Its profile -----

    private static string ProfileSummaryTag(Game game)
    {
        var hasBattery = GameProfiles.For(game, ProfileSlot.Battery).HasAny;
        var hasPlugged = GameProfiles.For(game, ProfileSlot.PluggedIn).HasAny;
        if (hasBattery && hasPlugged)
        {
            return "Battery & Plugged in";
        }

        if (hasBattery)
        {
            return "Battery";
        }

        if (hasPlugged)
        {
            return "Plugged in";
        }

        return GameProfiles.For(game).HasAny ? "Set" : "Not set";
    }

    private void OpenProfile()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _profileSlot = ProfileSlot.Default;
        _profile = GameProfiles.For(tile.Game, _profileSlot);
        _profileRates = RefreshRates.Read()?.Available ?? [];
        _profileSizes = Resolutions.Read()?.Available ?? [];

        RefreshProfile();
        _menu.Show(_view.ProfileItems, null, "Applied when the game starts, undone when it closes");
    }

    private void RefreshProfile()
    {
        var view = _view;
        view.ProfileSlotSetting.Tag = _profileSlot switch
        {
            ProfileSlot.Battery => "On battery",
            ProfileSlot.PluggedIn => "Plugged in / docked",
            _ => "Always (default)"
        };

        var powerModes = PowerModes.Available;
        view.ProfilePowerSetting.IsEnabled = powerModes || _profile.PowerMode is not null;
        view.ProfilePowerSetting.Tag = _profile.PowerMode is { } mode ? PowerModes.Name(mode)
            : powerModes ? Unchanged
            : "Not available";

        view.ProfileResolutionSetting.IsEnabled = _profileSizes.Count > 1 || _profile.Resolution is not null;
        view.ProfileResolutionSetting.Tag = _profile.Resolution is { } size ? size.ToString()
            : _profileSizes.Count > 1 ? Unchanged
            : "Not available";

        view.ProfileRefreshSetting.IsEnabled = _profileRates.Count > 1 || _profile.RefreshRate is not null;
        view.ProfileRefreshSetting.Tag = _profile.RefreshRate is { } hertz ? $"{hertz} Hz"
            : _profileRates.Count > 1 ? Unchanged
            : "Not available";

        view.ProfileBrightnessSetting.Tag = _profile.Brightness is { } level ? $"{level}%" : Unchanged;

        view.ProfileAppsSetting.Tag = _profile.CloseApps switch
        {
            true => "Closed",
            false => "Left running",
            null => Unchanged
        };

        view.ProfileAutoTdpSetting.Tag = _profile.AutoTdpFps switch
        {
            null => UseDefault,
            0 => "Off",
            var fps => $"{fps} fps"
        };

        view.ProfileWattsSetting.Tag = _profile.MaxWatts is { } watts ? $"{watts} W" : UseDefault;
        view.ProfileFanSetting.Tag = _profile.FanCurve is { } fans ? AutoTdp.FanName(fans) : UseDefault;
        view.ProfileBoostSetting.Tag = _profile.CpuBoostMode is { } boost ? AutoTdp.CpuBoostName(boost) : Unchanged;
        view.ProfileAcBoostSetting.Tag = _profile.AcBoostBursts switch
        {
            true => "On",
            false => "Off",
            null => Unchanged
        };
        view.ProfileFreeSyncSetting.Tag = OnOffUnchanged(_profile.FreeSync);
        view.ProfileVariBrightSetting.Tag = OnOffUnchanged(_profile.VariBright);
        view.ProfileRsrSetting.Tag = OnOffUnchanged(_profile.Rsr);
        view.ProfileAfmfSetting.Tag = OnOffUnchanged(_profile.Afmf);
        view.ProfileAntiLagSetting.Tag = OnOffUnchanged(_profile.AntiLag);
        view.ProfileChillSetting.Tag = _profile.Chill switch
        {
            false => "Off",
            true => _profile.ChillFps is { } chillFps ? $"{chillFps} fps" : "On",
            null => Unchanged
        };
        view.ProfileControlsSetting.Tag = _profile.ControllerMode is { } controls
            ? AutoTdp.ControllerModeName(controls)
            : Unchanged;
    }

    private static string OnOffUnchanged(bool? value) => value switch
    {
        true => "On",
        false => "Off",
        null => Unchanged
    };

    /// <summary>Left and right on a profile row. Each row's choices start with Don't change.</summary>
    private bool StepProfile(Button row, int step)
    {
        var view = _view;
        if (ReferenceEquals(row, view.ProfileSlotSetting))
        {
            if (_menu.Tile is not { } currentTile)
            {
                return false;
            }

            ProfileSlot[] slots = [ProfileSlot.Default, ProfileSlot.Battery, ProfileSlot.PluggedIn];
            var index = Math.Max(0, Array.IndexOf(slots, _profileSlot));
            _profileSlot = slots[(index + step + slots.Length) % slots.Length];
            _profile = GameProfiles.For(currentTile.Game, _profileSlot);
            RefreshProfile();
            return true;
        }

        GameProfile profile;
        if (ReferenceEquals(row, view.ProfilePowerSetting))
        {
            profile = _profile with { PowerMode = SettingSteps.StepChoice(_profile.PowerMode, Enum.GetValues<PowerMode>(), step) };
        }
        else if (ReferenceEquals(row, view.ProfileResolutionSetting))
        {
            // As with refresh rates, a size saved on another screen stays one of the choices.
            var sizes = _profileSizes.ToList();
            if (_profile.Resolution is { } chosen && !sizes.Contains(chosen))
            {
                sizes.Add(chosen);
            }

            profile = _profile with { Resolution = SettingSteps.StepChoice(_profile.Resolution, sizes, step) };
        }
        else if (ReferenceEquals(row, view.ProfileRefreshSetting))
        {
            // A rate saved while another screen was in use stays one of the choices.
            var rates = _profileRates.ToList();
            if (_profile.RefreshRate is { } chosen && !rates.Contains(chosen))
            {
                rates.Add(chosen);
                rates.Sort();
            }

            profile = _profile with { RefreshRate = SettingSteps.StepChoice(_profile.RefreshRate, rates, step) };
        }
        else if (ReferenceEquals(row, view.ProfileBrightnessSetting))
        {
            profile = _profile with { Brightness = SettingSteps.StepChoice(_profile.Brightness, ProfileBrightnessLevels, step) };
        }
        else if (ReferenceEquals(row, view.ProfileAppsSetting))
        {
            profile = _profile with { CloseApps = SettingSteps.StepChoice(_profile.CloseApps, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAutoTdpSetting))
        {
            profile = _profile with { AutoTdpFps = SettingSteps.StepChoice(_profile.AutoTdpFps, [0, .. AutoTdp.FrameRates], step) };
        }
        else if (ReferenceEquals(row, view.ProfileWattsSetting))
        {
            profile = _profile with { MaxWatts = SettingSteps.StepChoice(_profile.MaxWatts, AutoTdp.MostWatts, step) };
        }
        else if (ReferenceEquals(row, view.ProfileFanSetting))
        {
            string?[] options = [null, .. AutoTdp.FanChoices];
            var index = Math.Max(0, Array.IndexOf(options, _profile.FanCurve));
            profile = _profile with { FanCurve = options[(index + step + options.Length) % options.Length] };
        }
        else if (ReferenceEquals(row, view.ProfileBoostSetting))
        {
            string?[] options = [null, .. AutoTdp.CpuBoostModes];
            var index = Math.Max(0, Array.IndexOf(options, _profile.CpuBoostMode));
            profile = _profile with { CpuBoostMode = options[(index + step + options.Length) % options.Length] };
        }
        else if (ReferenceEquals(row, view.ProfileAcBoostSetting))
        {
            profile = _profile with { AcBoostBursts = SettingSteps.StepChoice(_profile.AcBoostBursts, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileFreeSyncSetting))
        {
            profile = _profile with { FreeSync = SettingSteps.StepChoice(_profile.FreeSync, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileVariBrightSetting))
        {
            profile = _profile with { VariBright = SettingSteps.StepChoice(_profile.VariBright, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileRsrSetting))
        {
            profile = _profile with { Rsr = SettingSteps.StepChoice(_profile.Rsr, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAfmfSetting))
        {
            profile = _profile with { Afmf = SettingSteps.StepChoice(_profile.Afmf, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileAntiLagSetting))
        {
            profile = _profile with { AntiLag = SettingSteps.StepChoice(_profile.AntiLag, [true, false], step) };
        }
        else if (ReferenceEquals(row, view.ProfileChillSetting))
        {
            int? current = _profile.Chill == false ? 0 : _profile.ChillFps;
            var next = SettingSteps.StepChoice(current, [0, .. AutoTdp.FrameRates], step);
            profile = next switch
            {
                null => _profile with { Chill = null, ChillFps = null },
                0 => _profile with { Chill = false, ChillFps = null },
                var fps => _profile with { Chill = true, ChillFps = fps }
            };
        }
        else if (ReferenceEquals(row, view.ProfileControlsSetting))
        {
            string?[] options = [null, .. AutoTdp.ControllerModes];
            var index = Math.Max(0, Array.IndexOf(options, _profile.ControllerMode));
            profile = _profile with { ControllerMode = options[(index + step + options.Length) % options.Length] };
        }
        else
        {
            return false;
        }

        if (_menu.Tile is { } tile && GameProfiles.Save(tile.Game, profile, _profileSlot))
        {
            _profile = profile;
        }
        else
        {
            _notices.Show("The game profile could not be saved.");
        }

        RefreshProfile();
        return true;
    }

    // ----- Its optimised settings -----

    private void OpenRecommended()
    {
        if (_menu.Tile is not { } tile || GameSettingsDb.Current.For(tile.Game) is not { } recommendation)
        {
            return;
        }

        var view = _view;
        _recommendation = recommendation;
        view.RecommendedNote.Text = recommendation.Note ?? string.Empty;
        view.RecommendedNote.Visibility = string.IsNullOrWhiteSpace(recommendation.Note) ? Visibility.Collapsed : Visibility.Visible;

        view.RecommendedApplyItem.IsEnabled = recommendation.Device is not null;
        view.RecommendedDevice.Text = recommendation.DescribeDevice();
        RefreshRecommendedApply(tile);

        view.RecommendedList.ItemsSource = recommendation.Settings
            .Select(s => new GameSetting(s.Name, s.Value ?? string.Empty))
            .ToList();

        view.RecommendedSource.Text = recommendation.FromGuide && recommendation.Source is { Name.Length: > 0 } named
            ? $"Source: {named.Name}"
            : "A first try, not from a guide";

        _menu.Show(view.RecommendedItems, null, $"Optimised for {recommendation.Target}");
    }

    /// <summary>The device half for this screen: sizes and rates it does not offer are left out.</summary>
    private static GameProfile ApplyForThisScreen(GameRecommendation recommendation, GameProfile profile) =>
        recommendation.ApplyTo(profile,
            Resolutions.Read()?.Available is { Count: > 0 } sizes ? sizes : null,
            RefreshRates.Read()?.Available is { Count: > 0 } rates ? rates : null);

    /// <summary>Whether the game's profile already has the recommended device settings.</summary>
    private void RefreshRecommendedApply(GameTile tile)
    {
        if (_recommendation is not { } recommendation)
        {
            return;
        }

        var profile = GameProfiles.For(tile.Game);
        _view.RecommendedApplyItem.Tag = recommendation.Device is null ? "Not available"
            : ApplyForThisScreen(recommendation, profile) == profile ? "Applied"
            : null;
    }

    private void ApplyRecommended()
    {
        if (_menu.Tile is not { } tile || _recommendation is not { } recommendation)
        {
            return;
        }

        var profile = ApplyForThisScreen(recommendation, GameProfiles.For(tile.Game));
        if (!GameProfiles.Save(tile.Game, profile))
        {
            _notices.Show("The game profile could not be saved.");
            return;
        }

        Program.Log($"Saved the optimised device settings to {tile.Game.Key}'s profile");
        _notices.Show($"Optimised settings saved to {tile.Game.Title}'s profile.");
        RefreshRecommendedApply(tile);
    }

    // ----- Preset export and import -----

    private void ExportPreset()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var path = GameProfiles.ExportPreset(tile.Game, _profile);
        _notices.Show(path is null
            ? "Set at least one profile option before exporting a preset."
            : $"Preset exported to {Path.GetFileName(path)}.");
    }

    private void ImportPreset()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Import preset",
            "Enter a preset string (such as power=performance;res=1920x1080;hz=60;fps=60) or the full path to a .preset.json file.",
            GameProfiles.Format(_profile), text =>
            {
                if (GameProfiles.ImportPreset(text) is not { } imported)
                {
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show("Could not read a valid game preset from that text.");
                    return;
                }

                if (GameProfiles.Save(tile.Game, imported))
                {
                    _profile = imported;
                    RefreshProfile();
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show($"Imported preset for {tile.Title}.");
                }
                else
                {
                    _menu.ShowItems(_view.ProfileImportItem);
                    _notices.Show("The imported game profile could not be saved.");
                }
            });
    }

    // ----- Tags and collections -----

    private void OpenTags(Button? focus = null, string? focusTag = null)
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var matched = RefreshTagsRows(tile, focusTag);
        _menu.Show(_view.TagsItems, null, "Group games into filter tabs along the top bar", matched ?? focus);
    }

    private Button? RefreshTagsRows(GameTile tile, string? focusTag)
    {
        _menu.ClearRows(_view.TagsItems);
        var current = GameTags.For(tile.Game);
        tile.Tags = current;

        var allChoices = GameTags.BuiltInTags
            .Concat(GameTags.All().Values.SelectMany(tags => tags))
            .Concat(current)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Button? focusMatch = null;
        foreach (var tag in allChoices)
        {
            var tagName = tag;
            var has = current.Any(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase));
            var row = _menu.AddRow(_view.TagsItems, _view.AddCustomTagItem, tagName, SettingSteps.OnOff(has), () =>
            {
                if (GameTags.Toggle(tile.Game, tagName))
                {
                    tile.Tags = GameTags.For(tile.Game);
                    _host.ShowTiles();
                    OpenTags(focusTag: tagName);
                }
            });

            if (focusTag is not null && string.Equals(tagName, focusTag, StringComparison.OrdinalIgnoreCase))
            {
                focusMatch = row;
            }
        }

        return focusMatch;
    }

    private void EditCustomTag()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Add custom tag",
            "Name a collection tag for this game (such as Couch Co-op, RPG or Indie). It appears as a filter tab while Store filter is on.",
            string.Empty, text =>
            {
                if (text.Length > 0 && GameTags.Add(tile.Game, text))
                {
                    tile.Tags = GameTags.For(tile.Game);
                    _host.ShowTiles();
                }

                OpenTags(_view.AddCustomTagItem);
            });
    }

}
