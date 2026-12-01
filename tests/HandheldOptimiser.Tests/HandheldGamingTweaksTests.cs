using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HandheldOptimiser.HomeLauncher.Library;
using HandheldOptimiser.Models;
using HandheldOptimiser.PowerService;
using HandheldOptimiser.Services;
using HandheldOptimiser.TweakDefinitions;
using Microsoft.Win32;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class HandheldGamingTweaksTests : IDisposable
{
    private readonly FakeRegistry _registry = new();
    private readonly FakeJournal _journal = new();
    private readonly TweakEngine _engine;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ho-gaming-tweaks-" + Guid.NewGuid().ToString("N"));

    public HandheldGamingTweaksTests()
    {
        Directory.CreateDirectory(_tempDir);
        var log = TestLog.Instance;
        var runner = new PowerShellRunner(log);
        var restorePoints = new RestorePointService(log, runner, new RegistryHelper(log));
        _engine = new TweakEngine(log, _registry, runner, restorePoints, _journal, HandheldDevice.RogAlly);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task VariableRefreshRate_applies_detects_and_reverts_while_preserving_sibling_entries()
    {
        const string key = @"Software\Microsoft\DirectX\UserGpuPreferences";
        const string value = "DirectXUserGlobalSettings";
        _registry.Set(RegistryRoot.CurrentUser, key, value, "SwapEffectUpgradeEnable=1;AutoHDREnable=1;");

        var tweak = GraphicsTweaks.VariableRefreshRate;
        Assert.Equal("graphics.vrr", tweak.Id);
        Assert.Equal(TweakCategory.Games, tweak.Category);
        Assert.True(tweak.IncludeInOneClick);
        Assert.False(SafetyGuard.IsRegistryPathProtected(tweak.ScriptRegistryValues.Single(), out _));

        if (Environment.OSVersion.Version.Build < 22557)
        {
            return;
        }

        Assert.Equal(TweakState.NotApplied, await _engine.DetectAsync(tweak));

        var summary = await _engine.ApplyAsync([tweak], "vrr", createRestorePoint: false);
        Assert.Equal(0, summary.Failures);
        Assert.Equal(TweakState.Applied, await _engine.DetectAsync(tweak));

        var afterApply = _registry.ReadValue(RegistryRoot.CurrentUser, key, value) as string;
        Assert.Contains("SwapEffectUpgradeEnable=1;", afterApply);
        Assert.Contains("AutoHDREnable=1;", afterApply);
        Assert.Contains("VRROptimizeEnable=1;", afterApply);

        var reverted = await _engine.RevertAsync(tweak);
        Assert.False(reverted.IsFailure);
        Assert.Equal(TweakState.NotApplied, await _engine.DetectAsync(tweak));

        var afterRevert = _registry.ReadValue(RegistryRoot.CurrentUser, key, value) as string;
        Assert.Contains("SwapEffectUpgradeEnable=1;", afterRevert);
        Assert.Contains("AutoHDREnable=1;", afterRevert);
        Assert.DoesNotContain("VRROptimizeEnable=", afterRevert);
    }

    [Fact]
    public void PowerPlan_tweaks_for_usb_nvme_and_wifi_have_expected_metadata()
    {
        var usb = _engine.FindById("cpu.ac_usb_suspend");
        Assert.NotNull(usb);
        Assert.Equal(TweakCategory.System, usb!.Category);
        Assert.True(usb.IncludeInOneClick);
        Assert.NotNull(usb.ScriptDetect);
        Assert.NotNull(usb.ScriptApply);
        Assert.NotNull(usb.ScriptRevert);

        var nvme = _engine.FindById("cpu.ac_nvme_power");
        Assert.NotNull(nvme);
        Assert.Equal(TweakCategory.System, nvme!.Category);
        Assert.True(nvme.IncludeInOneClick);
        Assert.NotNull(nvme.ScriptDetect);
        Assert.NotNull(nvme.ScriptApply);
        Assert.NotNull(nvme.ScriptRevert);

        var wifi = _engine.FindById("network.wifi_powersaving");
        Assert.NotNull(wifi);
        Assert.Equal(TweakCategory.Network, wifi!.Category);
        Assert.False(wifi.IncludeInOneClick);
        Assert.False(string.IsNullOrWhiteSpace(wifi.Warning));
        Assert.NotNull(wifi.ScriptDetect);
        Assert.NotNull(wifi.ScriptApply);
        Assert.NotNull(wifi.ScriptRevert);
    }

    [Fact]
    public async Task Nagle_tweak_detects_applies_and_reverts_without_touching_unowned_keys()
    {
        const string guid1 = "{11111111-2222-3333-4444-555555555555}";
        const string guid2 = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
        var key1 = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid1}";
        var key2 = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid2}";

        _registry.Set(RegistryRoot.LocalMachine, key1, "TcpAckFrequency", 2);
        // guid1 TCPNoDelay is absent; guid2 both absent.

        var tweak = NetworkTweaks.CreateNagleTweak(() => [guid1, guid2]);
        var ctx = _engine.Context;

        Assert.Equal(TweakState.NotApplied, await tweak.DetectAsync(ctx, CancellationToken.None));

        var journal = tweak.NewJournalEntry();
        var applyResult = await tweak.ApplyAsync(ctx, journal, beforeScript: null, CancellationToken.None);
        Assert.Equal(ResultStatus.Success, applyResult.Status);
        Assert.Equal(TweakState.Applied, await tweak.DetectAsync(ctx, CancellationToken.None));

        Assert.Equal(1, _registry.ReadValue(RegistryRoot.LocalMachine, key1, "TcpAckFrequency"));
        Assert.Equal(1, _registry.ReadValue(RegistryRoot.LocalMachine, key1, "TCPNoDelay"));
        Assert.Equal(1, _registry.ReadValue(RegistryRoot.LocalMachine, key2, "TcpAckFrequency"));
        Assert.Equal(1, _registry.ReadValue(RegistryRoot.LocalMachine, key2, "TCPNoDelay"));

        // Inject an invalid key into CapturedState to ensure revert ignores anything outside its allowlist.
        journal.CapturedState["nagle.{11111111-2222-3333-4444-555555555555}.EvilValue"] = "99";
        journal.CapturedState["nagle.not-a-guid.TcpAckFrequency"] = "0";

        var revertResult = await tweak.RevertAsync(ctx, journal, CancellationToken.None);
        Assert.Equal(ResultStatus.Success, revertResult.Status);
        Assert.Equal(2, _registry.ReadValue(RegistryRoot.LocalMachine, key1, "TcpAckFrequency"));
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key1, "TCPNoDelay"));
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key2, "TcpAckFrequency"));
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key2, "TCPNoDelay"));
        Assert.Null(_registry.ReadValue(RegistryRoot.LocalMachine, key1, "EvilValue"));
    }

    [Fact]
    public async Task Nagle_tweak_returns_unknown_when_no_interfaces_found()
    {
        var tweak = NetworkTweaks.CreateNagleTweak(() => []);
        Assert.Equal(TweakState.Unknown, await tweak.DetectAsync(_engine.Context, CancellationToken.None));
    }

    [Fact]
    public void StorageHealth_PageFileCheck_flags_disabled_and_undersized_pagefiles_on_16gb_handhelds()
    {
        const long gb = 1024L * 1024 * 1024;

        var unknown = StorageHealth.PageFileCheck(null, null, null, null);
        Assert.Equal(HealthStatus.Unknown, unknown.Status);

        var disabled = StorageHealth.PageFileCheck(10 * gb, autoManaged: false, allocatedMb: 0, maxMb: 0);
        Assert.Equal(HealthStatus.Warning, disabled.Status);
        Assert.Equal("Off", disabled.Summary);

        var smallAuto = StorageHealth.PageFileCheck(10 * gb, autoManaged: true, allocatedMb: 4096, maxMb: 0);
        Assert.Equal(HealthStatus.Warning, smallAuto.Status);

        var smallFixed = StorageHealth.PageFileCheck(12 * gb, autoManaged: false, allocatedMb: 8192, maxMb: 8192);
        Assert.Equal(HealthStatus.Warning, smallFixed.Status);

        var healthy16Gb = StorageHealth.PageFileCheck(10 * gb, autoManaged: true, allocatedMb: 12288, maxMb: 0);
        Assert.Equal(HealthStatus.Good, healthy16Gb.Status);

        var healthy24Gb = StorageHealth.PageFileCheck(20 * gb, autoManaged: true, allocatedMb: 4096, maxMb: 0);
        Assert.Equal(HealthStatus.Good, healthy24Gb.Status);
    }

    [Fact]
    public async Task PageFileSizing_tweak_checks_space_applies_and_reverts_cleanly()
    {
        const string key = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
        const long gb = 1024L * 1024 * 1024;
        _registry.Set(RegistryRoot.LocalMachine, key, "PagingFiles", new[] { @"?:\\pagefile.sys".Replace(@"\\", @"\") });

        var lowSpace = StorageTweaks.CreatePageFileTweak(() => (10 * gb, 4 * gb), "C:");
        Assert.False(lowSpace.IncludeInOneClick);
        Assert.True(lowSpace.RequiresReboot);
        Assert.False(SafetyGuard.IsRegistryPathProtected(lowSpace.ScriptRegistryValues.Single(), out _));

        var lowResult = await lowSpace.ApplyAsync(_engine.Context, lowSpace.NewJournalEntry(), beforeScript: null, CancellationToken.None);
        Assert.True(lowResult.IsFailure);

        var roomy = StorageTweaks.CreatePageFileTweak(() => (30 * gb, 4 * gb), "C:");
        Assert.Equal(TweakState.NotApplied, await roomy.DetectAsync(_engine.Context, CancellationToken.None));

        var journal = roomy.NewJournalEntry();
        var okResult = await roomy.ApplyAsync(_engine.Context, journal, beforeScript: null, CancellationToken.None);
        Assert.Equal(ResultStatus.Success, okResult.Status);
        Assert.Equal(TweakState.Applied, await roomy.DetectAsync(_engine.Context, CancellationToken.None));

        var updated = Assert.IsType<string[]>(_registry.ReadValue(RegistryRoot.LocalMachine, key, "PagingFiles"));
        Assert.Equal([@"C:\pagefile.sys 16384 32768"], updated);

        var reverted = await roomy.RevertAsync(_engine.Context, journal, CancellationToken.None);
        Assert.Equal(ResultStatus.Success, reverted.Status);
        var restored = Assert.IsType<string[]>(_registry.ReadValue(RegistryRoot.LocalMachine, key, "PagingFiles"));
        Assert.Equal([@"?:\\pagefile.sys".Replace(@"\\", @"\")], restored);
    }

    [Fact]
    public void Intel_shader_caches_are_allowed_in_SafetyGuard_PowerActions_and_Cleanup()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");

        Assert.True(SafetyGuard.IsDeletionAllowed(Path.Combine(local, "Intel", "ShaderCache", "test.bin"), out _));
        Assert.True(SafetyGuard.IsDeletionAllowed(Path.Combine(local, "Intel", "DxCache", "test.bin"), out _));
        Assert.True(SafetyGuard.IsDeletionAllowed(Path.Combine(local, "Intel", "DxcCache", "test.bin"), out _));
        Assert.True(SafetyGuard.IsDeletionAllowed(Path.Combine(local, "Intel", "VkCache", "test.bin"), out _));
        Assert.True(SafetyGuard.IsDeletionAllowed(Path.Combine(localLow, "Intel", "ShaderCache", "test.bin"), out _));
        Assert.False(SafetyGuard.IsDeletionAllowed(Path.Combine(local, "Intel"), out _));

        Assert.Contains("Intel", PowerActions.ClearShaderCaches.Description);
        Assert.Contains(Path.Combine(local, "Intel", "DxCache"), Cleanup.ShaderFolders);
        Assert.Contains(Path.Combine(localLow, "Intel", "ShaderCache"), Cleanup.ShaderFolders);
    }

    [Fact]
    public void VariBright_round_trips_in_RadeonState_and_AutoTdpProtocol()
    {
        var line = new RadeonState { FreeSync = true, VariBright = false }.Format();
        Assert.Equal("freesync=1 vari-bright=0", line);

        var parsed = RadeonState.Parse(line);
        Assert.NotNull(parsed);
        Assert.True(parsed!.FreeSync);
        Assert.False(parsed.VariBright);
        Assert.True(RadeonState.IsChange(RadeonState.VariBrightName, true, null));
        Assert.False(RadeonState.IsChange(RadeonState.VariBrightName, null, 50));

        var status = new AutoTdpStatus(Running: true, VariBright: true);
        var roundTripped = AutoTdpProtocol.Read<AutoTdpStatus>(AutoTdpProtocol.Write(status));
        Assert.NotNull(roundTripped);
        Assert.True(roundTripped!.VariBright);

        var purgeReq = AutoTdpProtocol.Read<AutoTdpRequest>(
            AutoTdpProtocol.Write(new AutoTdpRequest(AutoTdpProtocol.PurgeStandbyMemory)));
        Assert.Equal(AutoTdpProtocol.PurgeStandbyMemory, purgeReq?.Command);
    }

    [Fact]
    public void StandbyMemory_CanPurge_enforces_cooldown()
    {
        var start = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(StandbyMemory.CanPurge(start, DateTime.MinValue, StandbyMemory.Cooldown));
        Assert.False(StandbyMemory.CanPurge(start.AddSeconds(5), start, StandbyMemory.Cooldown));
        Assert.True(StandbyMemory.CanPurge(start.AddSeconds(10), start, StandbyMemory.Cooldown));
    }

    [Fact]
    public void GameProfiles_round_trips_Radeon_settings_and_resolves_battery_vs_plugged_slots()
    {
        var shared = new GameProfile(
            PowerMode: PowerMode.Performance,
            RefreshRate: 120,
            Brightness: 60,
            Rsr: true,
            Afmf: false,
            AntiLag: false,
            Chill: true,
            ChillFps: 60,
            VariBright: false);

        var parsed = GameProfiles.Parse(GameProfiles.Format(shared));
        Assert.Equal(shared, parsed);

        var desc = parsed.Describe();
        Assert.Contains("Vari-Bright off", desc);
        Assert.Contains("RSR on", desc);
        Assert.Contains("AFMF off", desc);
        Assert.Contains("Anti-Lag off", desc);
        Assert.Contains("Chill 60 fps", desc);

        var battery = new GameProfile(PowerMode.Efficiency, null, 40, AutoTdpFps: 40);
        var plugged = new GameProfile(PowerMode.Performance, null, 90, AutoTdpFps: 120);

        var onBattery = GameProfiles.ResolveForLaunch(shared, battery, plugged, onBattery: true, isDocked: false);
        Assert.Equal(PowerMode.Efficiency, onBattery.PowerMode);
        Assert.Equal(40, onBattery.Brightness);
        Assert.Equal(40, onBattery.AutoTdpFps);
        Assert.Equal(120, onBattery.RefreshRate);
        Assert.True(onBattery.Rsr);

        var onPlugged = GameProfiles.ResolveForLaunch(shared, battery, plugged, onBattery: false, isDocked: false);
        Assert.Equal(PowerMode.Performance, onPlugged.PowerMode);
        Assert.Equal(90, onPlugged.Brightness);
        Assert.Equal(120, onPlugged.AutoTdpFps);

        var onDockedBattery = GameProfiles.ResolveForLaunch(shared, battery, plugged, onBattery: true, isDocked: true);
        Assert.Equal(PowerMode.Performance, onDockedBattery.PowerMode);

        Assert.Equal("steam:10", GameProfiles.SlotKey("steam:10", ProfileSlot.Default));
        Assert.Equal("steam:10@battery", GameProfiles.SlotKey("steam:10", ProfileSlot.Battery));
        Assert.Equal("steam:10@plugged", GameProfiles.SlotKey("steam:10", ProfileSlot.PluggedIn));
    }

    [Fact]
    public void EffectiveChillTarget_respects_explicit_profile_overrides_before_AutoTdp_pairing()
    {
        Assert.Equal((true, 45), GameSessionController.EffectiveChillTarget(GameProfile.None, autoTdpFps: 45, autoTdpChillCap: true));
        Assert.Equal((null, null), GameSessionController.EffectiveChillTarget(GameProfile.None, autoTdpFps: 45, autoTdpChillCap: false));
        Assert.Equal((null, null), GameSessionController.EffectiveChillTarget(GameProfile.None, autoTdpFps: 0, autoTdpChillCap: true));

        var chillOff = GameProfile.None with { Chill = false };
        Assert.Equal((false, null), GameSessionController.EffectiveChillTarget(chillOff, autoTdpFps: 60, autoTdpChillCap: true));

        var antiLagOn = GameProfile.None with { AntiLag = true };
        Assert.Equal((null, null), GameSessionController.EffectiveChillTarget(antiLagOn, autoTdpFps: 60, autoTdpChillCap: true));

        var explicitCap = GameProfile.None with { Chill = true, ChillFps = 72 };
        Assert.Equal((true, 72), GameSessionController.EffectiveChillTarget(explicitCap, autoTdpFps: 60, autoTdpChillCap: true));
    }

    [Fact]
    public void GameProcessPriority_skips_anticheat_and_broad_folders_and_raises_normal_only()
    {
        var gameDir = Path.Combine(_tempDir, "MyGame");
        Directory.CreateDirectory(gameDir);

        Assert.True(GameProcessPriority.ShouldBoost(gameDir, antiCheat: null));
        Assert.False(GameProcessPriority.ShouldBoost(gameDir, antiCheat: "Easy Anti-Cheat"));
        Assert.False(GameProcessPriority.ShouldBoost(null, antiCheat: null));
        Assert.False(GameProcessPriority.ShouldBoost(Environment.GetFolderPath(Environment.SpecialFolder.Windows), antiCheat: null));

        Assert.True(GameProcessPriority.ShouldRaisePriority(GameProcessPriority.NormalPriorityClass));
        Assert.True(GameProcessPriority.ShouldRaisePriority(GameProcessPriority.BelowNormalPriorityClass));
        Assert.True(GameProcessPriority.ShouldRaisePriority(GameProcessPriority.IdlePriorityClass));
        Assert.False(GameProcessPriority.ShouldRaisePriority(GameProcessPriority.AboveNormalPriorityClass));
        Assert.False(GameProcessPriority.ShouldRaisePriority(0x00000080)); // HIGH_PRIORITY_CLASS
        Assert.False(GameProcessPriority.ShouldRaisePriority(0x00000100)); // REALTIME_PRIORITY_CLASS
    }

    [Fact]
    public void MenuView_exposes_all_new_handheld_gaming_rows_with_icons_and_descriptions()
    {
        var xaml = File.ReadAllText(Path.Combine(LibraryPath(), "MenuView.xaml"));
        string[] expectedButtons =
        [
            "ProfileSlotSetting",
            "ProfileVariBrightSetting",
            "ProfileRsrSetting",
            "ProfileAfmfSetting",
            "ProfileAntiLagSetting",
            "ProfileChillSetting",
            "VariBrightSetting",
            "AutoTdpChillSetting",
            "PurgeStandbyMemorySetting",
            "BoostGamePrioritySetting"
        ];

        foreach (var name in expectedButtons)
        {
            var match = Regex.Match(xaml, $"<Button x:Name=\"{name}\" Style=\"\\{{StaticResource MenuButton\\}}\"(?<attributes>[^>]*)>");
            Assert.True(match.Success, $"Missing MenuButton {name}");
            var attrs = match.Groups["attributes"].Value;
            Assert.Matches("local:MenuRow\\.Icon=\"&#x[0-9A-F]{4};\"", attrs);
            Assert.Matches("local:MenuRow\\.About=\"[^\"]+\"", attrs);
        }
    }

    private static string LibraryPath([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "HandheldOptimiser.HomeLauncher", "Library"));
}
