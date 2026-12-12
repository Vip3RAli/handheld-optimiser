using HandheldOptimiser.Models;
using HandheldOptimiser.Services;
using HandheldOptimiser.TweakDefinitions;
using HandheldOptimiser.ViewModels;
using Microsoft.Win32;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>
/// Known-good Windows default rollback values across the entire tweak catalog, fallback behaviour in
/// <see cref="TweakEngine"/>, and confirmation prompting in <see cref="TweakItemViewModel"/>.
/// </summary>
public sealed class DefaultRollbackTests
{
    private readonly FakeRegistry _registry = new();
    private readonly FakeJournal _journal = new();
    private readonly TweakEngine _engine;

    public DefaultRollbackTests()
    {
        var log = TestLog.Instance;
        var runner = new PowerShellRunner(log);
        var restorePoints = new RestorePointService(log, runner, new RegistryHelper(log));
        _engine = new TweakEngine(log, _registry, runner, restorePoints, _journal, HandheldDevice.RogAlly);
    }

    private sealed class FakeShell : IShell
    {
        public bool IsBusy { get; private set; }
        public bool NextConfirmResult { get; set; } = true;
        public List<(string Title, string Message, string ConfirmText)> Confirmations { get; } = [];
        public int RebootNotifications { get; private set; }

        public async Task<bool> RunExclusiveAsync(string statusText, Func<IProgress<string>, CancellationToken, Task> work)
        {
            IsBusy = true;
            try
            {
                await work(new Progress<string>(), CancellationToken.None);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public Task RunScanAsync(string what, Func<CancellationToken, Task> scan) => scan(CancellationToken.None);

        public Task<bool> ConfirmAsync(string title, string message, string confirmText)
        {
            Confirmations.Add((title, message, confirmText));
            return Task.FromResult(NextConfirmResult);
        }

        public void NotifyRebootRequired() => RebootNotifications++;
    }

    [Fact]
    public void Every_tweak_in_the_catalog_declares_a_default_rollback()
    {
        Assert.NotEmpty(TweakCatalog.All);

        foreach (var tweak in TweakCatalog.All)
        {
            Assert.True(tweak.HasDefaultRollback, $"{tweak.Id} ({tweak.Name}) is missing a default rollback.");
        }
    }

    [Fact]
    public void Every_registry_spec_default_is_owned_by_its_tweak_and_passes_safety_guard()
    {
        foreach (var tweak in TweakCatalog.All)
        {
            foreach (var spec in tweak.RegistryValues)
            {
                Assert.NotNull(spec.DefaultValue);
                var snapshot = spec.DefaultValue!.ToSnapshot(spec);

                Assert.True(tweak.OwnsRegistryValue(snapshot), $"{tweak.Id} does not own {spec.DisplayPath}");
                Assert.False(
                    SafetyGuard.IsRegistryPathProtected(snapshot.Root, snapshot.SubKey, snapshot.ValueName, out var reason),
                    $"{tweak.Id} default snapshot for {spec.DisplayPath} is blocked: {reason}");

                if (snapshot.ValueExisted)
                {
                    var deserialised = RegistryHelper.DeserialiseValue(snapshot.OriginalValue!, snapshot.OriginalKind);
                    Assert.NotNull(deserialised);
                }
            }
        }
    }

    [Fact]
    public async Task Every_pure_registry_tweak_can_revert_to_default_when_journal_is_empty()
    {
        var pureRegistryTweaks = TweakCatalog.All
            .Where(t => t.ScriptApply is null && t.ScriptRevert is null && t.ScriptDetect is null)
            .ToList();

        Assert.NotEmpty(pureRegistryTweaks);

        foreach (var tweak in pureRegistryTweaks)
        {
            var registry = new FakeRegistry();
            var journal = new FakeJournal();
            var log = TestLog.Instance;
            var runner = new PowerShellRunner(log);
            var engine = new TweakEngine(log, registry, runner, new RestorePointService(log, runner, new RegistryHelper(log)), journal, HandheldDevice.RogAlly);

            var apply = await engine.ApplyAsync([tweak], tweak.Name, createRestorePoint: false);
            Assert.Equal(0, apply.Failures);
            Assert.Equal(TweakState.Applied, await engine.DetectAsync(tweak));

            // Simulate missing undo data (e.g. applied externally or journal cleared).
            journal.Remove(tweak.Id);

            var blocked = await engine.RevertAsync(tweak);
            Assert.Equal(ResultStatus.Blocked, blocked.Status);

            var reverted = await engine.RevertAsync(tweak, useDefaultIfMissing: true);
            Assert.Equal(ResultStatus.Success, reverted.Status);
            Assert.NotEqual(TweakState.Applied, await engine.DetectAsync(tweak));
            Assert.Null(journal.Find(tweak.Id));
        }
    }

    [Fact]
    public async Task Recorded_journal_entry_takes_precedence_over_default_rollback()
    {
        var tweak = CpuKernelTweaks.PrioritySeparation;
        var spec = tweak.RegistryValues.Single();
        _registry.Set(spec.Root, spec.SubKey, spec.ValueName, 0x18);

        await _engine.ApplyAsync([tweak], tweak.Name, createRestorePoint: false);
        Assert.NotNull(_journal.Find(tweak.Id));

        var result = await _engine.RevertAsync(tweak, useDefaultIfMissing: true);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.Equal(0x18, _registry.ReadValue(spec.Root, spec.SubKey, spec.ValueName));
        Assert.Null(_journal.Find(tweak.Id));
    }

    [Fact]
    public async Task Default_rollback_does_not_create_a_journal_entry()
    {
        var tweak = CpuKernelTweaks.PrioritySeparation;
        var spec = tweak.RegistryValues.Single();
        _registry.Set(spec.Root, spec.SubKey, spec.ValueName, spec.DesiredValue);

        var result = await _engine.RevertAsync(tweak, useDefaultIfMissing: true);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.Equal(2, _registry.ReadValue(spec.Root, spec.SubKey, spec.ValueName));
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public async Task Memory_compression_default_rollback_populates_enabled_state()
    {
        var entry = await CpuKernelTweaks.MemoryCompression.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);

        Assert.NotNull(entry);
        Assert.Equal("Enabled", entry!.CapturedState["mmagent.compression"]);
    }

    [Fact]
    public async Task DirectX_global_switches_revert_to_default_while_preserving_unrelated_settings()
    {
        const string key = @"Software\Microsoft\DirectX\UserGpuPreferences";
        const string valueName = "DirectXUserGlobalSettings";

        _registry.Set(RegistryRoot.CurrentUser, key, valueName, "AutoHDREnable=1;SwapEffectUpgradeEnable=1;VRROptimizeEnable=1;");

        var windowedResult = await _engine.RevertAsync(GraphicsTweaks.WindowedGames, useDefaultIfMissing: true);
        Assert.Equal(ResultStatus.Success, windowedResult.Status);
        var afterWindowed = _registry.ReadValue(RegistryRoot.CurrentUser, key, valueName) as string;
        Assert.Contains("AutoHDREnable=1", afterWindowed);
        Assert.Contains("SwapEffectUpgradeEnable=0", afterWindowed);
        Assert.Contains("VRROptimizeEnable=1", afterWindowed);

        var vrrResult = await _engine.RevertAsync(GraphicsTweaks.VariableRefreshRate, useDefaultIfMissing: true);
        Assert.Equal(ResultStatus.Success, vrrResult.Status);
        var afterVrr = _registry.ReadValue(RegistryRoot.CurrentUser, key, valueName) as string;
        Assert.Contains("AutoHDREnable=1", afterVrr);
        Assert.Contains("VRROptimizeEnable=0", afterVrr);
    }

    [Fact]
    public async Task Page_file_tweak_reverts_to_automatic_pagefile_default()
    {
        var tweak = StorageTweaks.CreatePageFileTweak(() => (50L * 1024 * 1024 * 1024, 0), "C:");
        _registry.Set(
            RegistryRoot.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
            "PagingFiles",
            new[] { @"C:\pagefile.sys 16384 32768" });

        var result = await _engine.RevertAsync(tweak, useDefaultIfMissing: true);

        Assert.Equal(ResultStatus.Success, result.Status);
        var restored = _registry.ReadValue(
            RegistryRoot.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
            "PagingFiles") as string[];
        Assert.NotNull(restored);
        Assert.Equal([@"?:\pagefile.sys"], restored!);
    }

    [Fact]
    public async Task Nagle_tweak_reverts_to_default_by_removing_values_on_active_adapters()
    {
        var guid = Guid.NewGuid().ToString("B").ToUpperInvariant();
        var key = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid}";
        _registry.Set(RegistryRoot.LocalMachine, key, "TcpAckFrequency", 1);
        _registry.Set(RegistryRoot.LocalMachine, key, "TCPNoDelay", 1);

        var tweak = NetworkTweaks.CreateNagleTweak(() => [guid]);

        var result = await _engine.RevertAsync(tweak, useDefaultIfMissing: true);

        Assert.Equal(ResultStatus.Success, result.Status);
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key, "TcpAckFrequency"));
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key, "TCPNoDelay"));
    }

    [Fact]
    public async Task Service_tweaks_default_rollback_only_includes_installed_services()
    {
        _registry.Set(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Spooler", "Start", 4);
        _registry.Set(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\WSearch", "Start", 4);

        var printEntry = await ServiceTweaks.PrintAndFax.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.NotNull(printEntry);
        Assert.Equal("2", printEntry!.CapturedState["service.Spooler.start"]);
        Assert.Equal("Running", printEntry.CapturedState["service.Spooler.status"]);
        Assert.False(printEntry.CapturedState.ContainsKey("service.Fax.start"));

        var searchEntry = await ServiceTweaks.SearchIndexer.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.NotNull(searchEntry);
        Assert.Equal("2", searchEntry!.CapturedState["service.WSearch.start"]);
        Assert.Equal("1", searchEntry.CapturedState["service.WSearch.delayed"]);
        Assert.Equal("Running", searchEntry.CapturedState["service.WSearch.status"]);
    }

    [Fact]
    public async Task Windows_ai_default_rollback_includes_service_only_when_present()
    {
        var withoutService = await DebloatTweaks.WindowsAi.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.NotNull(withoutService);
        Assert.Equal(6, withoutService!.RegistrySnapshots.Count);
        Assert.False(withoutService.CapturedState.ContainsKey("aiservice.start"));

        _registry.Set(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\WSAIFabricSvc", "Start", 3);
        var withService = await DebloatTweaks.WindowsAi.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.NotNull(withService);
        Assert.Equal("2", withService!.CapturedState["aiservice.start"]);
        Assert.Equal("0", withService.CapturedState["aiservice.delayed"]);
    }

    [Fact]
    public void Power_plan_helper_populates_default_ac_and_dc_commands()
    {
        var entry = new TweakJournalEntry { TweakId = "cpu.apu_epp", TweakName = "EPP" };
        var plans = new List<PowerPlanHelper.PlanValue>
        {
            new("381b4222-f694-41f0-9685-ff5bb260df2e", 65, 75)
        };

        PowerPlanHelper.PopulateDefaultPlans(plans, entry, defaultAc: 50, defaultDc: 50);
        var commands = PowerPlanHelper.BuildRevertCommands(entry);

        Assert.Contains("Set-Value '/setacvalueindex' '381b4222-f694-41f0-9685-ff5bb260df2e' 50", commands);
        Assert.Contains("Set-Value '/setdcvalueindex' '381b4222-f694-41f0-9685-ff5bb260df2e' 50", commands);
    }

    [Fact]
    public void Power_plan_helper_reads_plans_natively_and_marks_detect_as_quick()
    {
        var tweak = PowerPlanHelper.CreateTweak(
            "test.plan", "Test", "Desc", TweakCategory.Games, RiskLevel.Safe, null, false,
            "54533251-82be-4824-96c1-47b60b740d00", "be337238-0d82-4146-a960-4f3749d470c7",
            0, 0, 0, 0);

        Assert.True(tweak.ScriptDetectIsQuick);
        var plans = PowerPlanHelper.ReadPlansNative("54533251-82be-4824-96c1-47b60b740d00", "be337238-0d82-4146-a960-4f3749d470c7");
        Assert.NotEmpty(plans);
    }

    [Fact]
    public async Task Armoury_crate_default_rollback_populates_stock_service_and_widget_defaults()
    {
        _registry.Set(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\AsusAppService", "Start", 4);
        _registry.Set(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\asusm", "Start", 4);
        _registry.Set(RegistryRoot.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "ROG Screen Manager", "C:\\Program Files\\ASUS\\ScreenManager.exe");

        var entry = await ArmouryCrateTweaks.ReplaceArmouryCrate.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.NotNull(entry);

        Assert.Equal("2", entry!.CapturedState["service.AsusAppService.start"]);
        Assert.Equal("3", entry.CapturedState["service.asusm.start"]);
        Assert.Equal("absent", entry.CapturedState[ArmouryCrateTweaks.ScreenManagerJournalKey]);
        Assert.Equal(ArmouryCrateTweaks.CommandCenterFamily, entry.CapturedState[ArmouryCrateTweaks.OemWidgetJournalKey]);

        var script = ArmouryCrateTweaks.BuildRevertScript(entry.CapturedState);
        Assert.Contains("Set-Start 'AsusAppService' 'auto'", script);
        Assert.Contains("Set-Start 'asusm' 'demand'", script);
        Assert.Contains($"SetValue('{ArmouryCrateTweaks.OemWidgetValue}', '{ArmouryCrateTweaks.CommandCenterFamily}'", script);
    }

    [Fact]
    public async Task Script_and_hybrid_tweaks_populate_expected_default_rollback_entries()
    {
        var vmp = await GamingTweaks.VirtualisationPlatform.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("Enabled", vmp!.CapturedState["feature.VirtualMachinePlatform"]);
        Assert.Equal("Auto", vmp.CapturedState["bcd.hypervisorlaunchtype"]);

        var telemetry = await DebloatTweaks.Telemetry.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal(8, telemetry!.RegistrySnapshots.Count);
        Assert.Equal(8, telemetry.CapturedState.Count);

        var widgets = await DebloatTweaks.Widgets.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Single(widgets!.RegistrySnapshots);

        var edge = await DebloatTweaks.UninstallEdge.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("1", edge!.CapturedState["edge.uninstalled"]);
        Assert.Single(edge.RegistrySnapshots);

        var reserved = await StorageTweaks.ReservedStorage.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("Enabled", reserved!.CapturedState["reserved.state"]);

        var encryption = await StorageTweaks.DeviceEncryption.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("Enabled", encryption!.CapturedState["bitlocker.state"]);

        var visual = await InterfaceTweaks.VisualEffects.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("1", visual!.CapturedState["spi.clientareaanimation"]);
        Assert.Equal(4, visual.RegistrySnapshots.Count);

        var mouse = await UsabilityTweaks.MouseAcceleration.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("1,6,10", mouse!.CapturedState["spi.mouse"]);
        Assert.Equal(3, mouse.RegistrySnapshots.Count);

        var homeApp = await FullScreenTweaks.UseAsHomeApp.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Equal("1", homeApp!.CapturedState["package.registered"]);
        Assert.Single(homeApp.RegistrySnapshots);

        var batteryCare = await SleepTweaks.BatteryCare.BuildDefaultRollbackJournalAsync(_engine.Context, CancellationToken.None);
        Assert.Single(batteryCare!.RegistrySnapshots);
    }

    [Fact]
    public async Task ToggleAsync_asks_confirmation_before_restoring_default_when_undo_data_is_missing()
    {
        var tweak = CpuKernelTweaks.PrioritySeparation;
        var spec = tweak.RegistryValues.Single();
        _registry.Set(spec.Root, spec.SubKey, spec.ValueName, spec.DesiredValue);

        var store = new TweakStateStore([tweak], _engine.DetectAsync);
        await store.CheckAllAsync();

        var shell = new FakeShell { NextConfirmResult = false };
        var vm = new TweakItemViewModel(tweak, _engine, store, shell);
        Assert.True(vm.IsOn);

        // User cancels the fallback confirmation: value stays as-is and switch snaps back on.
        vm.IsOn = false;
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Single(shell.Confirmations);
        Assert.Equal("Restore Windows default", shell.Confirmations[0].Title);
        Assert.Equal(spec.DesiredValue, _registry.ReadValue(spec.Root, spec.SubKey, spec.ValueName));
        Assert.True(vm.IsOn);

        // User confirms: default value (2) is restored and switch updates to off.
        shell.NextConfirmResult = true;
        vm.IsOn = false;
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Equal(2, shell.Confirmations.Count);
        Assert.Equal(2, _registry.ReadValue(spec.Root, spec.SubKey, spec.ValueName));
        Assert.False(vm.IsOn);
    }

    [Fact]
    public async Task ToggleAsync_skips_default_confirmation_when_undo_data_is_recorded()
    {
        var tweak = CpuKernelTweaks.PrioritySeparation;
        var spec = tweak.RegistryValues.Single();
        _registry.Set(spec.Root, spec.SubKey, spec.ValueName, 0x18);
        await _engine.ApplyAsync([tweak], tweak.Name, createRestorePoint: false);

        var store = new TweakStateStore([tweak], _engine.DetectAsync);
        await store.CheckAllAsync();

        var shell = new FakeShell();
        var vm = new TweakItemViewModel(tweak, _engine, store, shell);
        Assert.True(vm.IsOn);

        vm.IsOn = false;
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Empty(shell.Confirmations);
        Assert.Equal(0x18, _registry.ReadValue(spec.Root, spec.SubKey, spec.ValueName));
        Assert.False(vm.IsOn);
    }
}
