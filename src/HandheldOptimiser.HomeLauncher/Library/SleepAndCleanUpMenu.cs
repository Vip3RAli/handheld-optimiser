using System.IO;
using System.Windows.Controls;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Sleep and clean-up's two groups. Play and sleep: background programs closed around games, the stores'
/// own apps, TDP Engine, Quick Resume and going back to the game after sleep. Clean up: temporary files,
/// shader caches, the Recycle Bin and the startup apps, so none of it needs the desktop. The startup apps
/// open from both groups and go back to the one they came from.
/// </summary>
internal sealed class SleepAndCleanUpMenu
{
    private readonly MenuView _view;
    private readonly MenuPresenter _menu;
    private readonly NoticePresenter _notices;
    private readonly ILibraryHost _host;

    // Where the startup apps list goes back to.
    private Button? _startupFrom;

    // Bumped each time a list is filled in the background, so a slow, older fill does not land in a newer list.
    private int _listing;

    private (long Temp, long Shaders, long? Recycle)? _measured;
    private readonly HashSet<Button> _cleaning = [];
    private AutoTdpStatus? _powerStatus;
    private bool _powerChecking;
    private int _powerRequestId;

    public SleepAndCleanUpMenu(MenuView view, MenuPresenter menu, NoticePresenter notices, ILibraryHost host)
    {
        _view = view;
        _menu = menu;
        _notices = notices;
        _host = host;

        // Play and sleep.
        view.WhilePlayingGroup.Click += (_, _) => OpenWhilePlaying();
        view.BackgroundAppsGroup.Click += (_, _) => OpenPlayGroup(view.BackgroundAppsItems);
        view.PowerCoolingGroup.Click += (_, _) => OpenPlayGroup(view.PowerCoolingItems);
        view.StoreAppsGroup.Click += (_, _) => OpenPlayGroup(view.StoreAppsItems);
        foreach (var back in new[] { view.BackgroundAppsBackItem, view.PowerCoolingBackItem, view.StoreAppsBackItem })
        {
            back.Click += (_, _) => menu.Back();
        }
        view.GameModeSetting.Click += (_, _) => Toggle(() => LibrarySettings.GameMode = !LibrarySettings.GameMode);
        view.WindowsGameModeSetting.Click += (_, _) => Toggle(() => LibrarySettings.WindowsGameMode = SettingSteps.Step(LibrarySettings.WindowsGameMode, 1));
        view.StopAmdRecordingSetting.Click += (_, _) => Toggle(() => LibrarySettings.StopAmdRecording = !LibrarySettings.StopAmdRecording);
        view.PurgeStandbyMemorySetting.Click += (_, _) => Toggle(() => LibrarySettings.PurgeStandbyMemory = !LibrarySettings.PurgeStandbyMemory);
        view.BoostGamePrioritySetting.Click += (_, _) => Toggle(() => LibrarySettings.BoostGamePriority = !LibrarySettings.BoostGamePriority);
        view.AppsToCloseGroup.Click += (_, _) => OpenAppsToClose();
        view.ReopenSetting.Click += (_, _) => Toggle(() => LibrarySettings.ReopenApps = !LibrarySettings.ReopenApps);
        view.AutoTdpSetting.Click += (_, _) => StepAutoTdp(1);
        view.AutoTdpTemperatureSetting.Click += (_, _) => StepAutoTdpTemperature(1);
        view.AutoTdpWattsSetting.Click += (_, _) => StepAutoTdpWatts(1);
        view.AutoTdpChillSetting.Click += (_, _) => Toggle(() => LibrarySettings.AutoTdpChillCap = !LibrarySettings.AutoTdpChillCap);
        view.FanCurveSetting.Click += (_, _) => StepFanCurve(1);
        view.CpuBoostSetting.Click += (_, _) => StepCpuBoost(1);
        view.AcBoostSetting.Click += (_, _) => StepAcBoost();
        view.FreeSyncSetting.Click += (_, _) => StepFreeSync();
        view.VariBrightSetting.Click += (_, _) => StepVariBright();
        view.StoreClosingSetting.Click += (_, _) => StepStoreClosing(1);
        view.StoreStartupItem.Click += (_, _) => OpenStartup(view.StoreStartupItem);
        view.QuickResumeSetting.Click += (_, _) => ToggleQuickResume();
        view.ResumeSetting.Click += (_, _) => Toggle(() => LibrarySettings.ResumeAfterSleep = !LibrarySettings.ResumeAfterSleep);
        view.SaveGuardSetting.Click += (_, _) => Toggle(() => LibrarySettings.SaveGuard = !LibrarySettings.SaveGuard);
        view.WhilePlayingSettingsBackItem.Click += (_, _) => menu.Back();
        view.AddRunningAppItem.Click += (_, _) => OpenRunningApps();
        view.AppsToCloseBackItem.Click += (_, _) => menu.Back();
        view.RunningAppsBackItem.Click += (_, _) => menu.Back();

        // Clean up.
        view.MaintenanceGroup.Click += (_, _) => OpenMaintenance();
        view.TempItem.Click += (_, _) => ConfirmClean(view.TempItem, "Temporary files", Cleanup.ClearTemp);
        view.ShaderItem.Click += (_, _) => ConfirmClean(view.ShaderItem, "Shader caches", () => Cleanup.Clear(Cleanup.ShaderFolders));
        view.RecycleItem.Click += (_, _) => ConfirmClean(view.RecycleItem, "Recycle Bin", () => Cleanup.EmptyRecycleBin()
            ? new CleanResult(1, _measured?.Recycle ?? 0, 0)
            : new CleanResult(0, 0, 0));
        view.StartupGroup.Click += (_, _) => OpenStartup(view.StartupGroup);
        view.MaintenanceSettingsBackItem.Click += (_, _) => menu.Back();
        view.StartupBackItem.Click += (_, _) => menu.Back();

        // Moving off an armed row disarms it, so the second press is always a deliberate one.
        foreach (var row in new[] { view.TempItem, view.ShaderItem, view.RecycleItem })
        {
            row.LostKeyboardFocus += (_, _) =>
            {
                if (ReferenceEquals(_menu.Armed, row))
                {
                    _menu.Armed = null;
                    RefreshMaintenance();
                }
            };
        }

        // Lists inside a group go back to that group.
        menu.SetBack(view.AppsToCloseItems, () =>
        {
            OpenPlayGroup(view.BackgroundAppsItems, view.AppsToCloseGroup);
            return true;
        });
        menu.SetBack(view.RunningAppsItems, () =>
        {
            OpenAppsToClose(view.AddRunningAppItem);
            return true;
        });
        menu.SetBack(view.StartupItems, () =>
        {
            if (ReferenceEquals(_startupFrom, view.StoreStartupItem))
            {
                OpenPlayGroup(view.StoreAppsItems, view.StoreStartupItem);
            }
            else
            {
                OpenMaintenance(view.StartupGroup);
            }

            return true;
        });

        menu.AddStepper(Step);
    }

    // ----- Play and sleep -----

    private void OpenWhilePlaying(Button? focus = null) => OpenPlayGroup(_view.WhilePlayingItems, focus);

    /// <summary>
    /// One of While Playing's lists. What was one list of thirteen rows is four short ones since 2026-11-15;
    /// the rows are refreshed together, as they were.
    /// </summary>
    private void OpenPlayGroup(StackPanel list, Button? focus = null)
    {
        var isPowerCooling = ReferenceEquals(list, _view.PowerCoolingItems);
        if (isPowerCooling && _powerStatus is null)
        {
            _powerChecking = true;
        }

        RefreshWhilePlaying();
        var title = ReferenceEquals(list, _view.BackgroundAppsItems) ? "Background Programs"
            : isPowerCooling ? "Power & Cooling"
            : ReferenceEquals(list, _view.StoreAppsItems) ? "Store Apps"
            : "Resume & Saves";
        _menu.Show(list, title, SettingsMenu.SleepTweaks, focus);

        if (isPowerCooling)
        {
            _ = RefreshPowerServiceAsync();
        }
    }

    private void Toggle(Action change)
    {
        change();
        RefreshWhilePlaying();
    }

    private void RefreshWhilePlaying()
    {
        var view = _view;
        view.QuickResumeSetting.Tag = SettingSteps.OnOff(LibrarySettings.QuickResume);
        view.ResumeSetting.Tag = SettingSteps.OnOff(LibrarySettings.ResumeAfterSleep);
        view.SaveGuardSetting.Tag = SettingSteps.OnOff(LibrarySettings.SaveGuard);

        view.GameModeSetting.Tag = SettingSteps.OnOff(LibrarySettings.GameMode);
        view.WindowsGameModeSetting.Tag = LibrarySettings.WindowsGameMode switch
        {
            WindowsGameMode.Always => "Always",
            WindowsGameMode.XboxMode => "In Xbox mode",
            _ => "Off"
        };
        view.StopAmdRecordingSetting.Tag = SettingSteps.OnOff(LibrarySettings.StopAmdRecording);
        view.PurgeStandbyMemorySetting.Tag = SettingSteps.OnOff(LibrarySettings.PurgeStandbyMemory);
        view.BoostGamePrioritySetting.Tag = SettingSteps.OnOff(LibrarySettings.BoostGamePriority);
        view.AppsToCloseGroup.Tag = BackgroundApps.Choices().Count(c => c.Close) is var chosen and > 0 ? chosen.ToString() : "None";

        view.ReopenSetting.Tag = SettingSteps.OnOff(LibrarySettings.ReopenApps);

        view.StoreClosingSetting.Tag = LibrarySettings.StoreClosing switch
        {
            StoreClosing.OpenedByGame => "If the game opened it",
            StoreClosing.Always => "Always",
            _ => "Off"
        };

        view.AutoTdpSetting.Tag = LibrarySettings.AutoTdpFps is var fps and > 0 ? $"{fps} fps" : "Off";
        view.AutoTdpTemperatureSetting.Tag = $"{LibrarySettings.AutoTdpTemperature} °C";
        view.AutoTdpWattsSetting.Tag = $"{LibrarySettings.AutoTdpMaxWatts} W";
        view.AutoTdpChillSetting.Tag = SettingSteps.OnOff(LibrarySettings.AutoTdpChillCap);
        view.FanCurveSetting.Tag = AutoTdp.FanName(LibrarySettings.FanCurve);
        RefreshPowerServiceRows();
    }

    private void RefreshPowerServiceRows()
    {
        var view = _view;
        if (_powerStatus is not { } status)
        {
            var fallback = _powerChecking ? "Checking..." : "Service off";
            view.CpuBoostSetting.IsEnabled = false;
            view.AcBoostSetting.IsEnabled = false;
            view.FreeSyncSetting.IsEnabled = false;
            view.VariBrightSetting.IsEnabled = false;
            view.CpuBoostSetting.Tag = fallback;
            view.AcBoostSetting.Tag = fallback;
            view.FreeSyncSetting.Tag = fallback;
            view.VariBrightSetting.Tag = fallback;
            return;
        }

        view.CpuBoostSetting.IsEnabled = true;
        view.CpuBoostSetting.Tag = AutoTdp.CpuBoostName(status.CpuBoostMode);

        view.AcBoostSetting.IsEnabled = true;
        view.AcBoostSetting.Tag = SettingSteps.OnOff(status.AcBoostBursts);

        view.FreeSyncSetting.IsEnabled = status.FreeSync is not null;
        view.FreeSyncSetting.Tag = status.FreeSync is { } freeSync ? SettingSteps.OnOff(freeSync) : "Not available";

        view.VariBrightSetting.IsEnabled = status.VariBright is not null;
        view.VariBrightSetting.Tag = status.VariBright is { } variBright ? SettingSteps.OnOff(variBright) : "Not available";
    }

    private async Task RefreshPowerServiceAsync()
    {
        var requestId = ++_powerRequestId;
        var status = await AutoTdp.StatusAsync(withRadeon: true);
        if (requestId != _powerRequestId)
        {
            return;
        }

        _powerChecking = false;
        _powerStatus = status;
        if (ReferenceEquals(_menu.List, _view.PowerCoolingItems))
        {
            RefreshPowerServiceRows();
        }
    }

    private void StepCpuBoost(int step)
    {
        if (_powerStatus is not { } status)
        {
            return;
        }

        var modes = AutoTdp.CpuBoostModes;
        var current = Array.FindIndex(modes, m => string.Equals(m, status.CpuBoostMode, StringComparison.OrdinalIgnoreCase));
        var index = current < 0 ? 0 : current;
        var next = modes[(index + step + modes.Length) % modes.Length];
        _ = ApplyPowerServiceAsync(() => AutoTdp.SetCpuBoostModeAsync(next));
    }

    private void StepAcBoost()
    {
        if (_powerStatus is not { } status)
        {
            return;
        }

        _ = ApplyPowerServiceAsync(() => AutoTdp.SetAcBoostBurstsAsync(!status.AcBoostBursts));
    }

    private void StepFreeSync()
    {
        if (_powerStatus is not { FreeSync: { } current })
        {
            return;
        }

        _ = ApplyPowerServiceAsync(() => AutoTdp.SetFreeSyncAsync(!current));
    }

    private void StepVariBright()
    {
        if (_powerStatus is not { VariBright: { } current })
        {
            return;
        }

        _ = ApplyPowerServiceAsync(() => AutoTdp.SetVariBrightAsync(!current));
    }

    private async Task ApplyPowerServiceAsync(Func<Task<AutoTdpStatus?>> apply)
    {
        var requestId = ++_powerRequestId;
        var result = await apply();
        if (requestId != _powerRequestId)
        {
            return;
        }

        _powerChecking = false;
        _powerStatus = result ?? await AutoTdp.StatusAsync(withRadeon: true);
        if (ReferenceEquals(_menu.List, _view.PowerCoolingItems))
        {
            RefreshPowerServiceRows();
        }

        if (result?.Error is { } error)
        {
            _notices.Show(error);
        }
    }

    private void ToggleQuickResume()
    {
        LibrarySettings.QuickResume = !LibrarySettings.QuickResume;

        // Switched off with a game paused: it runs again, behind the library, as it would have.
        if (!LibrarySettings.QuickResume && _host.Session is { } session)
        {
            _host.ResumeGame(session);
        }

        RefreshWhilePlaying();
    }

    /// <summary>Off, then each frame rate. Takes effect from the next game started.</summary>
    private void StepAutoTdp(int step) =>
        Toggle(() => LibrarySettings.AutoTdpFps = SettingSteps.StepAmong(LibrarySettings.AutoTdpFps, [0, .. AutoTdp.FrameRates], step));

    private void StepAutoTdpTemperature(int step) =>
        Toggle(() => LibrarySettings.AutoTdpTemperature = SettingSteps.StepAmong(LibrarySettings.AutoTdpTemperature, AutoTdp.TemperatureLimits, step));

    private void StepAutoTdpWatts(int step) =>
        Toggle(() => LibrarySettings.AutoTdpMaxWatts = SettingSteps.StepAmong(LibrarySettings.AutoTdpMaxWatts, AutoTdp.MostWatts, step));

    /// <summary>The Ally's own, then each of TDP Engine's curves. Takes effect from the next game started.</summary>
    private void StepFanCurve(int step)
    {
        var choices = AutoTdp.FanChoices;
        var index = Math.Max(0, Array.IndexOf(choices, LibrarySettings.FanCurve));
        Toggle(() => LibrarySettings.FanCurve = choices[(index + step + choices.Length) % choices.Length]);
    }

    private void StepStoreClosing(int step) =>
        Toggle(() => LibrarySettings.StoreClosing = SettingSteps.Step(LibrarySettings.StoreClosing, step));

    /// <summary>Left and right on the rows of Play and sleep.</summary>
    private bool Step(Button row, int step)
    {
        var view = _view;
        if (ReferenceEquals(row, view.StoreClosingSetting))
        {
            StepStoreClosing(step);
        }
        else if (ReferenceEquals(row, view.WindowsGameModeSetting))
        {
            Toggle(() => LibrarySettings.WindowsGameMode = SettingSteps.Step(LibrarySettings.WindowsGameMode, step));
        }
        else if (ReferenceEquals(row, view.AutoTdpSetting))
        {
            StepAutoTdp(step);
        }
        else if (ReferenceEquals(row, view.AutoTdpTemperatureSetting))
        {
            StepAutoTdpTemperature(step);
        }
        else if (ReferenceEquals(row, view.AutoTdpWattsSetting))
        {
            StepAutoTdpWatts(step);
        }
        else if (ReferenceEquals(row, view.AutoTdpChillSetting))
        {
            Toggle(() => LibrarySettings.AutoTdpChillCap = !LibrarySettings.AutoTdpChillCap);
        }
        else if (ReferenceEquals(row, view.FanCurveSetting))
        {
            StepFanCurve(step);
        }
        else if (ReferenceEquals(row, view.CpuBoostSetting))
        {
            StepCpuBoost(step);
        }
        else if (ReferenceEquals(row, view.AcBoostSetting))
        {
            StepAcBoost();
        }
        else if (ReferenceEquals(row, view.FreeSyncSetting))
        {
            StepFreeSync();
        }
        else if (ReferenceEquals(row, view.VariBrightSetting))
        {
            StepVariBright();
        }
        else if (ReferenceEquals(row, view.GameModeSetting))
        {
            Toggle(() => LibrarySettings.GameMode = !LibrarySettings.GameMode);
        }
        else if (ReferenceEquals(row, view.StopAmdRecordingSetting))
        {
            Toggle(() => LibrarySettings.StopAmdRecording = !LibrarySettings.StopAmdRecording);
        }
        else if (ReferenceEquals(row, view.PurgeStandbyMemorySetting))
        {
            Toggle(() => LibrarySettings.PurgeStandbyMemory = !LibrarySettings.PurgeStandbyMemory);
        }
        else if (ReferenceEquals(row, view.BoostGamePrioritySetting))
        {
            Toggle(() => LibrarySettings.BoostGamePriority = !LibrarySettings.BoostGamePriority);
        }
        else if (ReferenceEquals(row, view.ReopenSetting))
        {
            Toggle(() => LibrarySettings.ReopenApps = !LibrarySettings.ReopenApps);
        }
        else if (ReferenceEquals(row, view.QuickResumeSetting))
        {
            ToggleQuickResume();
        }
        else if (ReferenceEquals(row, view.ResumeSetting))
        {
            Toggle(() => LibrarySettings.ResumeAfterSleep = !LibrarySettings.ResumeAfterSleep);
        }
        else if (ReferenceEquals(row, view.SaveGuardSetting))
        {
            Toggle(() => LibrarySettings.SaveGuard = !LibrarySettings.SaveGuard);
        }
        else
        {
            return false;
        }

        return true;
    }

    // ----- Programs to close -----

    private void OpenAppsToClose(Button? focus = null)
    {
        _menu.ClearRows(_view.AppsToCloseItems);
        foreach (var (app, close) in BackgroundApps.Choices())
        {
            Button? row = null;
            var on = close;
            row = _menu.AddRow(_view.AppsToCloseItems, _view.AddRunningAppItem, app.Name, AppDetail(on), () =>
            {
                if (BackgroundApps.SetClose(app, !on))
                {
                    on = !on;
                    row!.Tag = AppDetail(on);
                }
            });
        }

        _menu.Show(_view.AppsToCloseItems, "Close programs", "Only your own programs are listed. Windows is never touched", focus);
    }

    private static string AppDetail(bool close) => close ? "Closed" : "Left running";

    private void OpenRunningApps()
    {
        _menu.ClearRows(_view.RunningAppsItems);
        _menu.Show(_view.RunningAppsItems, "Add a running program", "Looking at what is running...");
        _ = ListRunningAppsAsync();
    }

    private async Task ListRunningAppsAsync()
    {
        var listing = ++_listing;
        var running = await Task.Run(BackgroundApps.Running);
        if (listing != _listing || !ReferenceEquals(_menu.List, _view.RunningAppsItems))
        {
            return;
        }

        _menu.Subtitle = running.Count == 0 ? "No other programs are running" : "These close when a game starts, from the next game on.";
        foreach (var (title, exe) in running)
        {
            _menu.AddRow(_view.RunningAppsItems, _view.RunningAppsBackItem, title, null, () =>
            {
                _notices.Show(BackgroundApps.AddCustom(exe, title) ? $"{title} will be closed while you play." : $"{title} could not be added.");
                OpenAppsToClose();
            });
        }

        _menu.ShowItems();
    }

    // ----- Clean up -----

    private void OpenMaintenance(Button? focus = null)
    {
        var view = _view;
        _menu.Armed = null;
        view.TempItem.Tag = view.ShaderItem.Tag = view.RecycleItem.Tag = "Measuring...";
        view.StartupGroup.Tag = null;
        _menu.Show(view.MaintenanceItems, "Clean up & Startup apps", StorageSummary(), focus);
        _ = MeasureAsync();
    }

    private async Task MeasureAsync()
    {
        var listing = ++_listing;
        var measured = await Task.Run(() => (Cleanup.TempSize(), Cleanup.SizeOf(Cleanup.ShaderFolders), Cleanup.RecycleBinSize()));
        var startup = await Task.Run(StartupApps.Read);
        if (listing != _listing || !ReferenceEquals(_menu.List, _view.MaintenanceItems))
        {
            return;
        }

        _measured = measured;
        var on = startup.Count(a => a.Enabled);
        _view.StartupGroup.Tag = $"{on} on";
        RefreshMaintenance();
    }

    private void RefreshMaintenance()
    {
        const string confirm = "Press again to confirm";
        if (_measured is not { } measured)
        {
            return;
        }

        var view = _view;
        view.TempItem.Tag = ReferenceEquals(_menu.Armed, view.TempItem) ? confirm
            : CleanResult.Size(measured.Temp);
        view.ShaderItem.Tag = ReferenceEquals(_menu.Armed, view.ShaderItem) ? confirm
            : CleanResult.Size(measured.Shaders);
        view.RecycleItem.Tag = ReferenceEquals(_menu.Armed, view.RecycleItem) ? confirm
            : measured.Recycle is { } bin ? CleanResult.Size(bin) : "Unknown";
    }

    /// <summary>Free space on each drive: "C: 120 GB free of 476 GB".</summary>
    private static string StorageSummary()
    {
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
                .Select(d => $"{d.Name.TrimEnd('\\')} {CleanResult.Size(d.AvailableFreeSpace)} free of {CleanResult.Size(d.TotalSize)}");
            return string.Join("   ", drives);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Settings";
        }
    }

    /// <summary>Arms a clean-up row on its first press and runs it on the second.</summary>
    private async void ConfirmClean(Button row, string name, Func<CleanResult> clean)
    {
        if (_cleaning.Contains(row))
        {
            return;
        }

        if (!ReferenceEquals(_menu.Armed, row))
        {
            _menu.Armed = row;
            RefreshMaintenance();
            return;
        }

        _menu.Armed = null;
        _cleaning.Add(row);
        row.Tag = "Clearing...";
        try
        {
            var result = await Task.Run(clean);
            Program.Log($"{name}: {result.Describe()}");
            _notices.Show($"{name}: {result.Describe()}.");

            if (ReferenceEquals(_menu.List, _view.MaintenanceItems))
            {
                _menu.Subtitle = StorageSummary();
                _ = MeasureAsync();
            }
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"{name} failed: {ex.Message}");
            _notices.Show($"{name} could not be completed.");
            row.Tag = null;
            if (ReferenceEquals(_menu.List, _view.MaintenanceItems))
            {
                RefreshMaintenance();
            }
        }
        finally
        {
            _cleaning.Remove(row);
        }
    }

    // ----- Startup apps -----

    private void OpenStartup(Button from)
    {
        _startupFrom = from;
        _menu.ClearRows(_view.StartupItems);
        var apps = StartupApps.Read();
        foreach (var app in apps)
        {
            var current = app;
            Button? row = null;
            row = _menu.AddRow(_view.StartupItems, _view.StartupBackItem, app.Name, SettingSteps.OnOff(app.Enabled), () =>
            {
                if (StartupApps.SetEnabled(current, !current.Enabled))
                {
                    current = current with { Enabled = !current.Enabled };
                    row!.Tag = SettingSteps.OnOff(current.Enabled);
                }
            });

            // Everyone's entries need administrator rights, which the main app has.
            row.IsEnabled = !app.ForAllUsers;
        }

        // The store apps are first in the list, so that is where the focus starts.
        _menu.Show(_view.StartupItems, "Startup apps",
            apps.Count == 0 ? "Nothing starts with Windows" : "Takes effect the next time you sign in");
    }
}
