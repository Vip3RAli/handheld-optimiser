using System.IO;
using Microsoft.Win32;
using HandheldOptimiser.Models;
using HandheldOptimiser.Services;

namespace HandheldOptimiser.TweakDefinitions;

/// <summary>
/// Telemetry, search, assistant and background-app tweaks. Nothing here touches Defender, the firewall,
/// Windows Update or any vendor software. See <see cref="Services.SafetyGuard"/>, which enforces that at
/// write time rather than trusting this file to stay well-behaved.
/// </summary>
public static class DebloatTweaks
{
    private const string ContentDelivery = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string SearchPolicy = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search";
    private const string CloudContent = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";
    private const string ExplorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string EdgePolicy = @"SOFTWARE\Policies\Microsoft\Edge";
    private const string SystemPolicy = @"SOFTWARE\Policies\Microsoft\Windows\System";
    private const string Notifications = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    private const string WindowsAiPolicy = @"Software\Policies\Microsoft\Windows\WindowsAI";

    public static IReadOnlyList<Tweak> All =>
    [
        Telemetry,
        WebSearch,
        CortanaAndCopilot,
        WindowsAi,
        ConsumerFeatures,
        ShellAds,
        Widgets,
        EdgeBackground,
        ActivityHistory,
        ErrorReporting,
        OneDrive,
        BackgroundApps,
        Spotlight,
        AmdTelemetry,
        UninstallEdge
    ];

    /// <summary>
    /// The scheduled tasks that feed the Compatibility Appraiser and CEIP pipelines, plus the two
    /// telemetry services. Windows Update is entirely independent of these.
    /// </summary>
    private static readonly string[] TelemetryTasks =
    [
        @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
        @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
        @"\Microsoft\Windows\Application Experience\StartupAppTask",
        @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
        @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
        @"\Microsoft\Windows\Customer Experience Improvement Program\KernelCeipTask",
        @"\Microsoft\Windows\Feedback\Siuf\DmClient",
        @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload"
    ];

    public static Tweak Telemetry => new()
    {
        Id = "debloat.telemetry",
        Name = "Turn off telemetry and data collection",
        Description =
            "Cuts telemetry to the minimum Windows allows and turns off the advertising ID. Windows " +
            "Update and Defender are unaffected.",
        Category = TweakCategory.Privacy,
        Risk = RiskLevel.Safe,
        RequiresReboot = true,
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, RegistryValueKind.DWord, RegistryDefault.Absent),

            // Service start types. 4 = disabled, and the snapshot captures the original so revert is exact.
            new(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4, RegistryValueKind.DWord, RegistryDefault.Of(2)),
            new(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\dmwappushservice", "Start", 4, RegistryValueKind.DWord, RegistryDefault.Of(3))
        ],
        ScriptDetect = async (ctx, ct) =>
        {
            var outcome = await ctx.Runner.RunScriptAsync(
                BuildTaskStateScript(),
                "Check telemetry scheduled task states",
                ct,
                echoScript: false);

            var states = outcome.OutputLines
                .Where(l => l.StartsWith("TASK=", StringComparison.Ordinal))
                .Select(l => l.Split('=', 3))
                .Where(p => p.Length == 3)
                .Select(p => p[2])
                .ToList();

            if (states.Count == 0)
            {
                return TweakState.Unknown;
            }

            var disabled = states.Count(s => s.Equals("Disabled", StringComparison.OrdinalIgnoreCase));

            return disabled == states.Count ? TweakState.Applied
                : disabled == 0 ? TweakState.NotApplied
                : TweakState.Partial;
        },
        ScriptApply = async (ctx, journal, ct) =>
        {
            var capture = await ctx.Runner.RunScriptAsync(
                BuildTaskStateScript(),
                "Capture telemetry task states before changing them",
                ct,
                echoScript: false);

            var captured = capture.OutputLines
                .Where(l => l.StartsWith("TASK=", StringComparison.Ordinal))
                .Select(l => l.Split('=', 3))
                .Where(p => p.Length == 3)
                .ToList();

            // Only tasks that are about to change are journalled; revert leaves the rest alone either way.
            var toDisable = captured
                .Where(p => !p[2].Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var parts in toDisable)
            {
                journal.CapturedState[$"task.{parts[1]}"] = parts[2];
            }

            // Every task was found and is already off. If none could be read at all, they are still
            // disabled below, as before, in case reading their states failed rather than them being absent.
            if (captured.Count > 0 && toDisable.Count == 0)
            {
                return TweakResult.NoChange("debloat.telemetry");
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                BuildTaskChangeScript(TelemetryTasks, disable: true),
                "Disable telemetry scheduled tasks",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.telemetry", "Telemetry tasks disabled.", rebootRequired: true)
                : TweakResult.Fail("debloat.telemetry", "One or more telemetry tasks could not be disabled. The console has the detail.");
        },
        ScriptRevert = async (ctx, journal, ct) =>
        {
            // A task captured as Running or Queued was enabled too; only Disabled ones stay off. Names come
            // from the task list rather than the journal's keys, because the journal is a file on disk and
            // these names are pasted into an elevated script.
            var toEnable = TelemetryTasks
                .Where(t => journal.CapturedState.TryGetValue($"task.{t}", out var state) &&
                            !state.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (toEnable.Length == 0)
            {
                ctx.Log.Info("No telemetry tasks were enabled before; nothing to re-enable.");
                return TweakResult.NoChange("debloat.telemetry");
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                BuildTaskChangeScript(toEnable, disable: false),
                "Re-enable telemetry scheduled tasks",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.telemetry", "Telemetry tasks restored.")
                : TweakResult.Fail("debloat.telemetry", "Some telemetry tasks could not be turned back on. The console has the detail.");
        },
        PopulateDefaultRollback = (_, journal, _) =>
        {
            foreach (var task in TelemetryTasks)
            {
                journal.CapturedState[$"task.{task}"] = "Ready";
            }

            return Task.CompletedTask;
        }
    };

    public static Tweak WebSearch => new()
    {
        Id = "debloat.websearch",
        Name = "Turn off web search in the Start menu",
        Description =
            "Start menu search returns local results only, so results appear straight away, even on " +
            "poor Wi-Fi.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "CortanaConsent", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, SearchPolicy, "DisableWebSearch", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, SearchPolicy, "ConnectedSearchUseWeb", 0, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    public static Tweak CortanaAndCopilot => new()
    {
        Id = "debloat.cortana_copilot",
        Name = "Turn off Cortana and Copilot",
        Description =
            "Turns off Cortana and Copilot and removes the Copilot taskbar button.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, SearchPolicy, "AllowCortana", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton", 0, RegistryValueKind.DWord, RegistryDefault.Of(1))
        ]
    };

    /// <summary>The service that runs Windows' on-device AI models. Only Copilot+ PCs have it.</summary>
    public const string AiService = "WSAIFabricSvc";

    private const string AiServiceKey = @"SYSTEM\CurrentControlSet\Services\" + AiService;
    private const string AiServiceStart = "aiservice.start";
    private const string AiServiceDelayed = "aiservice.delayed";

    /// <summary>
    /// Recall, Click to Do and the service behind them, by the policies Microsoft documents for them.
    /// The service is set to start on demand, not disabled, so anything that does ask for it still
    /// works. On a handheld without the hardware for these features there is no service, and the
    /// policies only keep the features from arriving.
    /// </summary>
    public static Tweak WindowsAi => new()
    {
        Id = "debloat.windows_ai",
        Name = "Turn off Recall and Windows AI",
        Description =
            "Turns off Recall, which saves pictures of your screen, and Click to Do, and stops the " +
            "Windows AI service starting by itself. Only Copilot+ handhelds have these.",
        Category = TweakCategory.Privacy,
        Risk = RiskLevel.Moderate,
        IncludeInOneClick = false,
        Warning =
            "If Recall is switched on, the pictures it has saved are deleted.",
        RegistryValues = WindowsAiPolicies,
        ScriptDetect = (ctx, _) =>
        {
            var set = WindowsAiPolicies.Count(ctx.Registry.ValueMatches);
            var policies = set == WindowsAiPolicies.Length ? TweakState.Applied
                : set == 0 ? TweakState.NotApplied
                : TweakState.Partial;

            return Task.FromResult(
                AiServiceState(ctx.Registry.ReadValue(RegistryRoot.LocalMachine, AiServiceKey, "Start"), policies));
        },
        ScriptApply = async (ctx, journal, ct) =>
        {
            // Only a service that starts by itself is changed. One that is absent, on demand already
            // or disabled by another tool is left exactly as it is.
            if (ctx.Registry.ReadValue(RegistryRoot.LocalMachine, AiServiceKey, "Start") is not 2)
            {
                return TweakResult.NoChange("debloat.windows_ai");
            }

            if (Services.SafetyGuard.IsServiceProtected(AiService, out var reason))
            {
                ctx.Log.Error($"BLOCKED service {AiService}: {reason}");
                return TweakResult.Blocked("debloat.windows_ai", reason!);
            }

            var delayed = ctx.Registry.ReadValue(RegistryRoot.LocalMachine, AiServiceKey, "DelayedAutostart");
            journal.CapturedState[AiServiceStart] = "2";
            journal.CapturedState[AiServiceDelayed] = delayed is 1 ? "1" : "0";

            var outcome = await ctx.Runner.RunProcessAsync(
                "sc.exe",
                ["config", AiService, "start=", "demand"],
                "Set the Windows AI service to start on demand",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.windows_ai", "The Windows AI service starts on demand now.")
                : TweakResult.Fail("debloat.windows_ai", "The Windows AI service could not be changed. The console has the detail.");
        },
        ScriptRevert = async (ctx, journal, ct) =>
        {
            if (!journal.CapturedState.TryGetValue(AiServiceStart, out var start) || start != "2")
            {
                return TweakResult.NoChange("debloat.windows_ai");
            }

            journal.CapturedState.TryGetValue(AiServiceDelayed, out var delayed);

            var outcome = await ctx.Runner.RunProcessAsync(
                "sc.exe",
                ["config", AiService, "start=", delayed == "1" ? "delayed-auto" : "auto"],
                "Let the Windows AI service start by itself again",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.windows_ai", "The Windows AI service starts by itself again.")
                : TweakResult.Fail("debloat.windows_ai", "The Windows AI service could not be restored. The console has the detail.");
        },
        PopulateDefaultRollback = (ctx, journal, _) =>
        {
            if (ctx.Registry.ReadValue(RegistryRoot.LocalMachine, AiServiceKey, "Start") is not null)
            {
                journal.CapturedState[AiServiceStart] = "2";
                journal.CapturedState[AiServiceDelayed] = "0";
            }

            return Task.CompletedTask;
        }
    };

    private static readonly RegistryValueSpec[] WindowsAiPolicies =
    [
        new(RegistryRoot.LocalMachine, WindowsAiPolicy, "AllowRecallEnablement", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
        new(RegistryRoot.LocalMachine, WindowsAiPolicy, "TurnOffSavingSnapshots", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
        new(RegistryRoot.LocalMachine, WindowsAiPolicy, "DisableAIDataAnalysis", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
        new(RegistryRoot.LocalMachine, WindowsAiPolicy, "DisableClickToDo", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
        new(RegistryRoot.CurrentUser, WindowsAiPolicy, "DisableAIDataAnalysis", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
        new(RegistryRoot.CurrentUser, WindowsAiPolicy, "DisableClickToDo", 1, RegistryValueKind.DWord, RegistryDefault.Absent)
    ];

    /// <summary>
    /// The service half of the Windows AI tweak, from the service's start type: 2 starts by itself and
    /// counts against the tweak. Anything else, no service at all included, leaves nothing to do, so
    /// the answer is whatever the policies say. Answering "applied" or "unknown" there would show the
    /// tweak as partly applied on every handheld that has no such service and has never been touched.
    /// </summary>
    public static TweakState AiServiceState(object? startType, TweakState policies) =>
        startType is 2 ? TweakState.NotApplied : policies;

    public static Tweak ConsumerFeatures => new()
    {
        Id = "debloat.consumer_features",
        Name = "Stop app suggestions and silent reinstalls",
        Description =
            "Stops Windows installing promoted apps, showing suggestions in Start and re-adding " +
            "bloatware you remove. Apply before removing bloatware.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.CurrentUser, ContentDelivery, "SilentInstalledAppsEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SystemPaneSuggestionsEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "PreInstalledAppsEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "OemPreInstalledAppsEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-338388Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-338389Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-353698Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "FeatureManagementEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.LocalMachine, CloudContent, "DisableWindowsConsumerFeatures", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, CloudContent, "DisableCloudOptimizedContent", 1, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    public static Tweak ShellAds => new()
    {
        Id = "debloat.shell_ads",
        Name = "Hide ads in Start, Settings and File Explorer",
        Description =
            "Turns off recommendations, account nags and tips in Start, Settings, File Explorer and the " +
            "lock screen, the \"finish setting up your device\" screen, and the pop-ups suggesting " +
            "backup, phone linking and Microsoft account features.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            // The pop-ups: suggested notifications, backup reminders, phone linking, account prompts
            // and tips. None is in a key that Windows guards against other programs.
            new(RegistryRoot.CurrentUser, Notifications + @"\Windows.SystemToast.Suggested", "Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, Notifications + @"\Windows.SystemToast.BackupReminder", "Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Mobility", "OptedIn", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\SystemSettings\AccountNotifications",
                "EnableAccountNotifications", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SoftLandingEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),

            new(RegistryRoot.CurrentUser, ExplorerAdvanced, "Start_IrisRecommendations", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ExplorerAdvanced, "Start_AccountNotifications", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ExplorerAdvanced, "ShowSyncProviderNotifications", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-338393Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-353694Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-353696Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-310093Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-338387Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "RotatingLockScreenOverlayEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement",
                "ScoobeSystemSettingEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1))
        ]
    };

    /// <summary>The Widgets board: the Windows Web Experience Pack, by package name, family and Store ID.</summary>
    public const string WidgetsPackage = "MicrosoftWindows.Client.WebExperience";
    private const string WidgetsFamily = "MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy";
    private const string WidgetsStoreId = "9MSSGKG348SP";

    private static readonly RegistryValueSpec WidgetsLegacyPolicy = new(
        RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0,
        RegistryValueKind.DWord, RegistryDefault.Absent);

    /// <summary>
    /// Removes the Widgets app for this user, because Windows leaves no setting to write. A driver
    /// blocks other programs from writing the taskbar's TaskbarDa value, and on current builds also
    /// the AllowNewsAndInterests policy this tweak used to set: on a ROG Ally an administrator could
    /// write any other value in that key and was refused that one.
    ///
    /// Only this user's registration goes. Windows usually keeps the app's files, so undoing it is a
    /// matter of registering them again, and the Store is only needed where they have gone.
    /// </summary>
    public static Tweak Widgets => new()
    {
        Id = "debloat.widgets",
        Name = "Turn off Widgets",
        Description =
            "Removes the Widgets board and its taskbar button, so it no longer runs in the background. " +
            "Undoing this puts it back, from the Microsoft Store if Windows has not kept a copy.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Safe,
        // Nothing is written here any more. The policy stays listed so that undo data from a version
        // that did write it, on a Windows that allowed it, can still be put back.
        ScriptRegistryValues = [WidgetsLegacyPolicy],
        ScriptDetect = async (ctx, ct) =>
        {
            // Nothing is printed when the question itself fails, so a broken package service reads as
            // unknown, not as Widgets already gone.
            var outcome = await ctx.Runner.RunScriptAsync(
                $$"""
                try {
                    if (Get-AppxPackage -Name '{{WidgetsPackage}}' -ErrorAction Stop) { Write-Output 'WIDGETS=Installed' }
                    else { Write-Output 'WIDGETS=Absent' }
                } catch { }
                """,
                "Check whether the Widgets app is installed",
                ct,
                echoScript: false);

            return WidgetsState(outcome.OutputLines);
        },
        ScriptApply = async (ctx, journal, ct) =>
        {
            if (Services.SafetyGuard.IsAppxProtected(WidgetsPackage, out var reason))
            {
                ctx.Log.Error($"BLOCKED removal of {WidgetsPackage}: {reason}");
                return TweakResult.Blocked("debloat.widgets", reason!);
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                $$"""
                $ErrorActionPreference = 'Continue'
                $failed = $false
                foreach ($p in Get-AppxPackage -Name '{{WidgetsPackage}}' -ErrorAction SilentlyContinue) {
                    Write-Output "Removing $($p.PackageFullName)"
                    try {
                        Remove-AppxPackage -Package $p.PackageFullName -ErrorAction Stop
                        Write-Output 'RESULT=REMOVED'
                    }
                    catch { Write-Output "  failed: $($_.Exception.Message)"; $failed = $true }
                }
                if ($failed) { exit 1 }
                """,
                "Remove the Widgets app",
                ct);

            if (!outcome.Succeeded)
            {
                return TweakResult.Fail("debloat.widgets", "The Widgets app could not be removed. The console has the detail.");
            }

            if (!outcome.OutputLines.Contains("RESULT=REMOVED"))
            {
                return TweakResult.NoChange("debloat.widgets");
            }

            // An entry with nothing in it is not kept, and a tweak with no entry cannot be reverted.
            journal.CapturedState["widgets.removed"] = WidgetsPackage;
            return TweakResult.Ok("debloat.widgets", "Widgets removed.");
        },
        ScriptRevert = async (ctx, journal, ct) =>
        {
            var register = await ctx.Runner.RunScriptAsync(
                $$"""
                $ErrorActionPreference = 'Continue'
                if (Get-AppxPackage -Name '{{WidgetsPackage}}' -ErrorAction SilentlyContinue) {
                    Write-Output 'RESULT=PRESENT'
                    exit 0
                }
                try {
                    Add-AppxPackage -RegisterByFamilyName -MainPackage '{{WidgetsFamily}}' -ErrorAction Stop
                    Write-Output 'RESULT=REGISTERED'
                } catch {
                    Write-Output "  Windows has not kept a copy: $($_.Exception.Message)"
                    Write-Output 'RESULT=MISSING'
                }
                """,
                "Put the Widgets app back",
                ct);

            if (register.OutputLines.Contains("RESULT=PRESENT"))
            {
                ctx.Log.Info("The Widgets app is installed; nothing to put back.");
                return TweakResult.NoChange("debloat.widgets");
            }

            if (register.OutputLines.Contains("RESULT=REGISTERED"))
            {
                return TweakResult.Ok("debloat.widgets", "Widgets restored.");
            }

            var store = await ctx.Runner.RunProcessAsync(
                "winget.exe",
                [
                    "install", "--id", WidgetsStoreId, "--exact", "--source", "msstore",
                    "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"
                ],
                "Install the Widgets app from the Microsoft Store",
                ct);

            return store.Succeeded
                ? TweakResult.Ok("debloat.widgets", "Widgets restored from the Microsoft Store.")
                : TweakResult.Fail(
                    "debloat.widgets",
                    "Widgets could not be put back. Install \"Windows Web Experience Pack\" from the Microsoft Store.");
        },
        PopulateDefaultRollback = (_, journal, _) =>
        {
            journal.RegistrySnapshots.Add(WidgetsLegacyPolicy.DefaultValue!.ToSnapshot(WidgetsLegacyPolicy));
            return Task.CompletedTask;
        }
    };

    /// <summary>
    /// The Widgets tweak's state, from the line its check prints: applied when the app is not installed
    /// for this user, and unknown when Windows gave no answer.
    /// </summary>
    public static TweakState WidgetsState(IEnumerable<string> outputLines) =>
        outputLines.FirstOrDefault(l => l.StartsWith("WIDGETS=", StringComparison.Ordinal)) switch
        {
            "WIDGETS=Absent" => TweakState.Applied,
            "WIDGETS=Installed" => TweakState.NotApplied,
            _ => TweakState.Unknown
        };

    public static Tweak EdgeBackground => new()
    {
        Id = "debloat.edge_background",
        Name = "Stop Edge running in the background",
        Description =
            "Stops Edge preloading at sign-in and staying open after you close it, freeing the memory it " +
            "holds.",
        Category = TweakCategory.BackgroundActivity,
        Risk = RiskLevel.Safe,
        Warning =
            "Edge opens slightly slower. Its settings page will say it is managed by your organisation, " +
            "which is just this tweak.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, EdgePolicy, "StartupBoostEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, EdgePolicy, "BackgroundModeEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    public static Tweak ActivityHistory => new()
    {
        Id = "debloat.activity_history",
        Name = "Turn off activity history and tailored experiences",
        Description =
            "Stops Windows recording which apps and files you open, and using diagnostic data to " +
            "personalise tips and offers.",
        Category = TweakCategory.Privacy,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, SystemPolicy, "EnableActivityFeed", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, SystemPolicy, "PublishUserActivities", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, SystemPolicy, "UploadUserActivities", 0, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy",
                "TailoredExperiencesWithDiagnosticDataEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, @"Software\Policies\Microsoft\Windows\CloudContent",
                "DisableTailoredExperiencesWithDiagnosticData", 1, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    public static Tweak ErrorReporting => new()
    {
        Id = "debloat.error_reporting",
        Name = "Turn off Windows Error Reporting",
        Description =
            "Stops Windows collecting and uploading crash reports, which avoids a burst of disk and " +
            "network work after a crash.",
        Category = TweakCategory.Privacy,
        Risk = RiskLevel.Safe,
        IncludeInOneClick = false,
        Warning =
            "Microsoft and game developers get no crash reports from this device, and the \"check for " +
            "solutions\" prompt no longer appears.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting",
                "Disabled", 1, RegistryValueKind.DWord, RegistryDefault.Absent),
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Microsoft\Windows\Windows Error Reporting",
                "Disabled", 1, RegistryValueKind.DWord, RegistryDefault.Of(0))
        ]
    };

    /// <summary>
    /// Blocked by policy rather than uninstalled: uninstalling cannot be reverted without downloading
    /// OneDrive again, while the policy comes off cleanly and OneDrive starts at the next sign-in.
    /// Revert does not start it from here, because this app runs elevated and OneDrive would then
    /// run as administrator.
    /// </summary>
    public static Tweak OneDrive => new()
    {
        Id = "debloat.onedrive",
        Name = "Turn off OneDrive",
        Description =
            "Stops OneDrive running and syncing, so it never interrupts a game. Game cloud saves use " +
            "Steam, Xbox and the other launchers, not OneDrive.",
        Category = TweakCategory.BackgroundActivity,
        Risk = RiskLevel.Moderate,
        IncludeInOneClick = false,
        Warning =
            "Cloud-only files cannot be opened until you undo this tweak. If Desktop or Documents are " +
            "backed up to OneDrive, set them to \"Always keep on this device\" first. After you undo it, " +
            "OneDrive starts at your next sign-in.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\OneDrive",
                "DisableFileSyncNGSC", 1, RegistryValueKind.DWord, RegistryDefault.Absent)
        ],
        ScriptApply = async (ctx, _, ct) =>
        {
            var outcome = await ctx.Runner.RunScriptAsync(
                """
                $p = Get-Process -Name OneDrive -ErrorAction SilentlyContinue
                if ($p) {
                    Write-Output 'Closing OneDrive'
                    $p | Stop-Process -Force -ErrorAction SilentlyContinue
                    Write-Output 'STOPPED'
                }
                """,
                "Close OneDrive",
                ct);

            return outcome.OutputLines.Contains("STOPPED")
                ? TweakResult.Ok("debloat.onedrive", "OneDrive closed.")
                : TweakResult.NoChange("debloat.onedrive");
        }
    };

    public static Tweak BackgroundApps => new()
    {
        Id = "debloat.background_apps",
        Name = "Turn off Store app background activity",
        Description =
            "Stops Store apps running in the background, freeing memory and CPU. Desktop programs, " +
            "Armoury Crate and services are unaffected.",
        Category = TweakCategory.BackgroundActivity,
        Risk = RiskLevel.Moderate,
        Warning =
            "Store apps stop sending notifications until you undo this tweak. Leave this off if you rely on them.",
        RegistryValues =
        [
            new(RegistryRoot.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications",
                "GlobalUserDisabled", 1, RegistryValueKind.DWord, RegistryDefault.Of(0)),
            new(RegistryRoot.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Search",
                "BackgroundAppGlobalToggle", 0, RegistryValueKind.DWord, RegistryDefault.Of(1))
        ]
    };

    /// <summary>
    /// Asks Task Scheduler directly, through its COM object, for each task's state. Get-ScheduledTask
    /// gives the same answer but takes about half a second a task: four seconds for this list on a ROG
    /// Ally against a third of a second this way, on a check the Dashboard and Clean up both run.
    /// The states are printed under the names Get-ScheduledTask uses, which is what undo data from
    /// earlier versions holds. A task that does not exist prints nothing, as before.
    /// </summary>
    private static string BuildTaskStateScript()
    {
        var list = string.Join(",\n    ", TelemetryTasks.Select(t => $"'{t}'"));

        return $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            $tasks = @(
                {{list}}
            )
            $names = @{ 0 = 'Unknown'; 1 = 'Disabled'; 2 = 'Queued'; 3 = 'Ready'; 4 = 'Running' }
            $scheduler = New-Object -ComObject Schedule.Service
            $scheduler.Connect()
            foreach ($full in $tasks) {
                try {
                    $t = $scheduler.GetFolder((Split-Path $full -Parent)).GetTask((Split-Path $full -Leaf))
                    Write-Output "TASK=$full=$($names[[int]$t.State])"
                } catch { }
            }
            """;
    }

    private static string BuildTaskChangeScript(IReadOnlyCollection<string> tasks, bool disable)
    {
        var list = string.Join(",\n    ", tasks.Select(t => $"'{t}'"));
        var verb = disable ? "Disable-ScheduledTask" : "Enable-ScheduledTask";
        var word = disable ? "Disabling" : "Enabling";

        return $$"""
            $ErrorActionPreference = 'Continue'
            $failed = $false
            $tasks = @(
                {{list}}
            )
            foreach ($full in $tasks) {
                $leaf = Split-Path $full -Leaf
                $parent = (Split-Path $full -Parent) + '\'
                $t = Get-ScheduledTask -TaskPath $parent -TaskName $leaf -ErrorAction SilentlyContinue
                if ($null -eq $t) {
                    Write-Output "Not present on this build, skipping: $full"
                    continue
                }
                Write-Output "{{word}} scheduled task: $full"
                try { {{verb}} -TaskPath $parent -TaskName $leaf -ErrorAction Stop | Out-Null }
                catch { Write-Output "  failed: $($_.Exception.Message)"; $failed = $true }
            }
            if ($failed) { exit 1 }
            """;
    }

    public static Tweak Spotlight => new()
    {
        Id = "debloat.spotlight",
        Name = "Turn off Windows Spotlight and lock screen suggestions",
        Description =
            "Stops Windows downloading dynamic wallpapers, rotating lock screen advertisements, and " +
            "promotional tips in the background.",
        Category = TweakCategory.BackgroundActivity,
        Risk = RiskLevel.Safe,
        RegistryValues =
        [
            new(RegistryRoot.CurrentUser, ContentDelivery, "RotatingLockScreenEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "RotatingLockScreenOverlayEnabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.CurrentUser, ContentDelivery, "SubscribedContent-338387Enabled", 0, RegistryValueKind.DWord, RegistryDefault.Of(1)),
            new(RegistryRoot.LocalMachine, CloudContent, "DisableWindowsSpotlightFeatures", 1, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    public static Tweak AmdTelemetry => new()
    {
        Id = "debloat.amd_telemetry",
        Name = "Turn off AMD User Experience telemetry",
        Description =
            "Stops the AMD User Experience Program (AUEP) background service and scheduled tasks from " +
            "collecting hardware telemetry on AMD handhelds.",
        Category = TweakCategory.Privacy,
        Risk = RiskLevel.Safe,
        RequiresReboot = false,
        ScriptDetect = async (ctx, ct) =>
        {
            // With none of it installed, nothing is collecting, which is what this tweak is for. Unknown
            // would also leave the switch unable to stay on, since it only shows on for Applied.
            var found = await FindAmdTelemetryAsync(ctx, ct);
            return found.All(f => f.Off) ? TweakState.Applied
                : found.Any(f => f.Off) ? TweakState.Partial
                : TweakState.NotApplied;
        },
        ScriptApply = async (ctx, journal, ct) =>
        {
            // Only what is on now is changed and journalled, each with how it was found, so undo puts
            // back exactly that and nothing it never touched.
            var found = await FindAmdTelemetryAsync(ctx, ct);
            if (found.Count == 0)
            {
                const string none = "AMD's User Experience Program is not installed on this device, so there is nothing to turn off.";
                ctx.Log.Info(none);
                return TweakResult.NoChange("debloat.amd_telemetry", none);
            }

            var toChange = found
                .Where(f => !f.Off && (f.Kind == "svc" ? IsAllowedAmdService(f.Name) : IsAllowedAmdTask(f.Name)))
                .ToList();
            if (toChange.Count == 0)
            {
                return TweakResult.NoChange("debloat.amd_telemetry");
            }

            foreach (var item in toChange)
            {
                var prefix = item.Kind == "svc" ? AmdServicePrefix : AmdTaskPrefix;
                journal.CapturedState[$"{prefix}{item.Name}"] = item.State;
            }

            var lines = toChange.Select(f => f.Kind == "svc"
                ? $"Set-Service -Name {PsQuote.Literal(f.Name)} -StartupType Disabled; Stop-Service -Name {PsQuote.Literal(f.Name)} -Force -ErrorAction SilentlyContinue"
                : $"Get-ScheduledTask | Where-Object {{ ($_.TaskPath + $_.TaskName) -eq {PsQuote.Literal(f.Name)} }} | Disable-ScheduledTask | Out-Null");

            var outcome = await ctx.Runner.RunScriptAsync(
                "$ErrorActionPreference = 'Stop'\n" + string.Join("\n", lines),
                "Turn off AMD User Experience telemetry",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.amd_telemetry", "AMD telemetry service and tasks turned off.")
                : TweakResult.Fail("debloat.amd_telemetry", "Could not turn off AMD telemetry. The console has the detail.");
        },
        ScriptRevert = async (ctx, journal, ct) =>
        {
            var lines = BuildAmdTelemetryRevertLines(journal.CapturedState);

            if (lines.Count == 0)
            {
                return TweakResult.NoChange("debloat.amd_telemetry");
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                "$ErrorActionPreference = 'Stop'\n" + string.Join("\n", lines),
                "Restore AMD User Experience telemetry",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.amd_telemetry", "AMD telemetry restored.")
                : TweakResult.Fail("debloat.amd_telemetry", "Could not restore AMD telemetry. The console has the detail.");
        },
        PopulateDefaultRollback = async (ctx, journal, ct) =>
        {
            var found = await FindAmdTelemetryAsync(ctx, ct);
            foreach (var item in found.Where(f => f.Off))
            {
                if (item.Kind == "svc" && IsAllowedAmdService(item.Name))
                {
                    journal.CapturedState[$"{AmdServicePrefix}{item.Name}"] = "Automatic";
                }
                else if (item.Kind == "task" && IsAllowedAmdTask(item.Name))
                {
                    journal.CapturedState[$"{AmdTaskPrefix}{item.Name}"] = "Ready";
                }
            }
        }
    };

    public const string AmdServicePrefix = "amd.svc.";
    public const string AmdTaskPrefix = "amd.task.";

    private static bool IsAllowedAmdService(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !PsQuote.HasControlCharacters(name)
        && name.Contains("AUEP", StringComparison.OrdinalIgnoreCase)
        && !SafetyGuard.IsServiceProtected(name, out _);

    private static bool IsAllowedAmdTask(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !PsQuote.HasControlCharacters(name)
        && name.Contains("AUEP", StringComparison.OrdinalIgnoreCase);

    public static List<string> BuildAmdTelemetryRevertLines(IReadOnlyDictionary<string, string> captured)
    {
        var lines = new List<string>();
        foreach (var (key, state) in captured)
        {
            if (key.StartsWith(AmdServicePrefix, StringComparison.Ordinal))
            {
                var serviceName = key[AmdServicePrefix.Length..];
                var startupType = state.ToLowerInvariant() switch
                {
                    "automatic" => "Automatic",
                    "manual" => "Manual",
                    "automaticdelayedstart" => "AutomaticDelayedStart",
                    _ => null
                };

                if (startupType is not null && IsAllowedAmdService(serviceName))
                {
                    lines.Add($"Set-Service -Name {PsQuote.Literal(serviceName)} -StartupType {PsQuote.Literal(startupType)}");
                }
            }
            else if (key.StartsWith(AmdTaskPrefix, StringComparison.Ordinal))
            {
                var taskName = key[AmdTaskPrefix.Length..];
                if (IsAllowedAmdTask(taskName))
                {
                    lines.Add($"Get-ScheduledTask | Where-Object {{ ($_.TaskPath + $_.TaskName) -eq {PsQuote.Literal(taskName)} }} | Enable-ScheduledTask | Out-Null");
                }
            }
        }

        return lines;
    }

    /// <summary>One AMD User Experience Program service or scheduled task, and how it is set now.</summary>
    private sealed record AmdTelemetryItem(string Kind, string Name, string State, bool Off);

    /// <summary>
    /// The AMD User Experience Program's services and scheduled tasks, found by the AUEP in their names.
    /// It comes with the full Adrenalin package, so a handheld with only AMD's base drivers has none,
    /// and the tweak then reads as applied, as there is nothing collecting.
    /// </summary>
    private static async Task<List<AmdTelemetryItem>> FindAmdTelemetryAsync(TweakContext ctx, CancellationToken ct)
    {
        var outcome = await ctx.Runner.RunScriptAsync(
            """
            $ErrorActionPreference = 'SilentlyContinue'
            Get-Service -Name '*AUEP*' | ForEach-Object { Write-Output "AUEP|svc|$($_.Name)|$($_.StartType)" }
            Get-ScheduledTask | Where-Object { $_.TaskName -like '*AUEP*' -or $_.TaskPath -like '*AUEP*' } |
                ForEach-Object { Write-Output "AUEP|task|$($_.TaskPath)$($_.TaskName)|$($_.State)" }
            """,
            "Find AMD User Experience telemetry",
            ct,
            echoScript: false);

        var found = new List<AmdTelemetryItem>();
        foreach (var line in outcome.OutputLines.Where(l => l.StartsWith("AUEP|", StringComparison.Ordinal)))
        {
            var parts = line.Split('|');
            if (parts.Length == 4 && parts[1] is "svc" or "task")
            {
                found.Add(new AmdTelemetryItem(parts[1], parts[2], parts[3], parts[3] == "Disabled"));
            }
        }

        return found;
    }

    private static readonly RegistryValueSpec EdgeUpdateBlockPolicy =
        new(RegistryRoot.LocalMachine, @"SOFTWARE\Microsoft\EdgeUpdate", "DoNotUpdateToEdgeWithChromium", 1, RegistryValueKind.DWord, RegistryDefault.Absent);

    public static Tweak UninstallEdge => new()
    {
        Id = "debloat.edge_uninstall",
        Name = "Uninstall Microsoft Edge (leaves WebView2 intact)",
        Description =
            "Uninstalls the Microsoft Edge browser to free disk space and stop background updater tasks. " +
            "Leaves the WebView2 runtime intact so the Xbox app, launchers, and web logins continue to work.",
        Category = TweakCategory.AdsAndAssistants,
        Risk = RiskLevel.Moderate,
        IncludeInOneClick = false,
        Warning =
            "Edge will be uninstalled. To browse the web, use another browser such as Chrome, Firefox, or " +
            "Brave. Undoing this tweak reinstalls Edge from Microsoft.",
        ScriptRegistryValues = [EdgeUpdateBlockPolicy],
        ScriptDetect = (ctx, _) =>
        {
            var p86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var p64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            var edgeInstalled = File.Exists(Path.Combine(p86, "Microsoft", "Edge", "Application", "msedge.exe"))
                || File.Exists(Path.Combine(p64, "Microsoft", "Edge", "Application", "msedge.exe"));

            return Task.FromResult(edgeInstalled ? TweakState.NotApplied : TweakState.Applied);
        },
        ScriptApply = async (ctx, journal, ct) =>
        {
            var p86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var p64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            var edgeExe = Path.Combine(p86, "Microsoft", "Edge", "Application", "msedge.exe");
            if (!File.Exists(edgeExe))
            {
                edgeExe = Path.Combine(p64, "Microsoft", "Edge", "Application", "msedge.exe");
            }

            if (!File.Exists(edgeExe))
            {
                return TweakResult.NoChange("debloat.edge_uninstall");
            }

            journal.CapturedState["edge.uninstalled"] = "1";

            var outcome = await ctx.Runner.RunScriptAsync(
                """
                $ErrorActionPreference = 'Continue'
                $paths = @(
                    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\*\Installer\setup.exe",
                    "$env:ProgramFiles\Microsoft\Edge\Application\*\Installer\setup.exe"
                )
                $installer = Resolve-Path $paths -ErrorAction SilentlyContinue | Select-Object -Last 1 -ExpandProperty Path
                if ($installer -and (Test-Path $installer)) {
                    $stubDir = "$env:SystemRoot\SystemApps\Microsoft.MicrosoftEdge_8wekyb3d8bbwe"
                    if (-not (Test-Path $stubDir)) { New-Item -Path $stubDir -ItemType Directory -Force | Out-Null }
                    New-Item -Path "$stubDir\MicrosoftEdge.exe" -ItemType File -Force | Out-Null
                    $p = Start-Process -FilePath $installer -ArgumentList '--uninstall', '--system-level', '--force-uninstall' -Wait -PassThru
                    if ($p.ExitCode -ne 0) {
                        Write-Output "Edge uninstaller exited with $($p.ExitCode)"
                        exit $p.ExitCode
                    }
                    Write-Output 'RESULT=UNINSTALLED'
                } else {
                    Write-Output 'RESULT=NOT_FOUND'
                    exit 1
                }
                """,
                "Uninstall Microsoft Edge browser",
                ct);

            if (!outcome.Succeeded)
            {
                return TweakResult.Fail("debloat.edge_uninstall", "Edge uninstaller did not complete cleanly. The console has the detail.");
            }

            if (ctx.Registry.WriteValue(EdgeUpdateBlockPolicy) is { } snap)
            {
                journal.RegistrySnapshots.Add(snap);
            }

            return TweakResult.Ok("debloat.edge_uninstall", "Microsoft Edge uninstalled. WebView2 was left intact.");
        },
        ScriptRevert = async (ctx, journal, ct) =>
        {
            if (!journal.CapturedState.TryGetValue("edge.uninstalled", out var was) || was != "1")
            {
                return TweakResult.NoChange("debloat.edge_uninstall");
            }

            await ctx.Runner.RunScriptAsync(
                """
                Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -Name 'DoNotUpdateToEdgeWithChromium' -ErrorAction SilentlyContinue
                $stub = "$env:SystemRoot\SystemApps\Microsoft.MicrosoftEdge_8wekyb3d8bbwe\MicrosoftEdge.exe"
                if ((Test-Path $stub) -and ((Get-Item $stub).Length -eq 0)) { Remove-Item -Path $stub -Force -ErrorAction SilentlyContinue }
                """,
                "Clear Microsoft Edge update block policy",
                ct);

            var outcome = await ctx.Runner.RunProcessAsync(
                "winget.exe",
                [
                    "install", "--id", "Microsoft.Edge", "--exact", "--source", "winget",
                    "--silent", "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity"
                ],
                "Reinstall Microsoft Edge browser",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok("debloat.edge_uninstall", "Microsoft Edge reinstalled.")
                : TweakResult.Fail("debloat.edge_uninstall", "Could not reinstall Edge via winget. You can install it manually from microsoft.com/edge.");
        },
        PopulateDefaultRollback = (_, journal, _) =>
        {
            journal.CapturedState["edge.uninstalled"] = "1";
            journal.RegistrySnapshots.Add(EdgeUpdateBlockPolicy.DefaultValue!.ToSnapshot(EdgeUpdateBlockPolicy));
            return Task.CompletedTask;
        }
    };
}
