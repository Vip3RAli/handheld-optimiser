using HandheldOptimiser.Models;
using HandheldOptimiser.Services;

namespace HandheldOptimiser.TweakDefinitions;

/// <summary>
/// Services that are safe to switch off on a gaming handheld. Every service name passes through
/// <see cref="SafetyGuard.IsServiceProtected"/> before anything is changed.
///
/// Start types are changed with sc.exe rather than by writing the registry directly: the Service Control
/// Manager caches configuration at boot, so a raw registry edit only takes effect after a restart, and a
/// revert done that way could not start the service again until then either.
/// </summary>
public static class ServiceTweaks
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    public static IReadOnlyList<Tweak> All =>
    [
        SysMain,
        SearchIndexer,
        PrintAndFax,
        CompatibilityAssistant,
        LinkTracking,
        UnusedHandheldServices,
        BackgroundExtras
    ];

    /// <summary>
    /// Services from drivers that run all the time but that a handheld seldom needs. Each is only touched where
    /// it is installed. Measured running in Xbox mode on an Ally (2026-10-28): about 17 and 33 MB. The Claude
    /// app's Cowork service was here too, but its package lets no one change how it starts, so the library
    /// stops it as a game starts instead (see WindowsProcessOptimiser).
    /// </summary>
    private readonly record struct ServiceDefault(string Name, int DefaultStart, bool DefaultDelayed = false, bool DefaultRunning = false);

    public static Tweak BackgroundExtras => DisableServices(
        id: "services.extras",
        name: "Turn off Logitech lighting and MIDI services",
        description:
            "Turns off the Logitech LampArray service and the Windows MIDI Service, where they are installed.",
        risk: RiskLevel.Moderate,
        warning:
            "Logitech Dynamic Lighting and MIDI instruments and controllers stop working until this is undone.",
        includeInOneClick: false,
        services:
        [
            new("logi_lamparray_service", 2, DefaultRunning: true),
            new("midisrv", 2, DefaultRunning: true)
        ]);

    public static Tweak CompatibilityAssistant => DisableServices(
        id: "services.pcasvc",
        name: "Turn off Program Compatibility Assistant",
        description:
            "Stops the service that checks every program launch for compatibility problems. Games do not " +
            "need it.",
        risk: RiskLevel.Safe,
        warning: null,
        includeInOneClick: true,
        services: [new("PcaSvc", 2, DefaultRunning: true)]);

    public static Tweak LinkTracking => DisableServices(
        id: "services.trkwks",
        name: "Turn off Distributed Link Tracking",
        description:
            "Stops the service that repairs shortcuts when their target moves to another drive or " +
            "network share. A single-drive handheld does not need it.",
        risk: RiskLevel.Safe,
        warning: null,
        includeInOneClick: true,
        services: [new("TrkWks", 2, DefaultRunning: true)]);

    /// <summary>
    /// All of these are Manual and stopped on a stock Ally, so disabling them frees nothing at runtime.
    /// The value is that nothing can start them later. Kept as one toggle and out of Apply Optimised Tweaks so it is
    /// not mistaken for a performance change.
    /// </summary>
    public static Tweak UnusedHandheldServices => DisableServices(
        id: "services.unused",
        name: "Turn off unused handheld services",
        description:
            "Turns off Retail Demo, Wallet, Payments and NFC, Phone Service, Downloaded Maps Manager, " +
            "Internet Connection Sharing, Mobile Hotspot, Windows Insider, Parental Controls, Media " +
            "Player Network Sharing and the ActiveX Installer. They normally sit stopped, so this is " +
            "tidying, not a performance gain.",
        risk: RiskLevel.Moderate,
        warning:
            "Mobile Hotspot, Internet Connection Sharing and Phone Link calls stop working, offline maps " +
            "stop updating, Microsoft Family parental controls are not enforced, and Windows Insider " +
            "builds cannot be received.",
        includeInOneClick: false,
        services:
        [
            new("RetailDemo", 3),
            new("WalletService", 3),
            new("SEMgrSvc", 3),
            new("PhoneSvc", 3),
            new("MapsBroker", 3),
            new("SharedAccess", 3),
            new("icssvc", 3),
            new("wisvc", 3),
            new("WpcMonSvc", 3),
            new("WMPNetworkSvc", 3),
            new("AxInstSV", 3)
        ]);

    public static Tweak SysMain => DisableServices(
        id: "services.sysmain",
        name: "Turn off SysMain (SuperFetch)",
        description:
            "Stops Windows preloading frequently used apps into RAM, leaving that memory free for the " +
            "game and the iGPU.",
        risk: RiskLevel.Safe,
        warning: null,
        includeInOneClick: true,
        services: [new("SysMain", 2, DefaultRunning: true)]);

    public static Tweak SearchIndexer => DisableServices(
        id: "services.wsearch",
        name: "Turn off Search Indexer",
        description:
            "Stops Windows indexing files in the background, removing a steady source of SSD reads and " +
            "CPU wake-ups.",
        risk: RiskLevel.Moderate,
        warning:
            "File and content searches in Start and File Explorer get slower, and apps that rely on the " +
            "index (such as Outlook search) return fewer results. Launching apps from Start by name " +
            "still works.",
        includeInOneClick: false,
        services: [new("WSearch", 2, DefaultDelayed: true, DefaultRunning: true)]);

    public static Tweak PrintAndFax => DisableServices(
        id: "services.printfax",
        name: "Turn off printing and fax",
        description:
            "Stops the Print Spooler and Fax services. Also closes a set of known printing security holes.",
        risk: RiskLevel.Moderate,
        warning:
            "Nothing can print while this is on, including \"Microsoft Print to PDF\". Undo this tweak " +
            "before printing or adding a printer.",
        includeInOneClick: false,
        services: [new("Spooler", 2, DefaultRunning: true), new("Fax", 3)]);

    private static Tweak DisableServices(
        string id,
        string name,
        string description,
        RiskLevel risk,
        string? warning,
        bool includeInOneClick,
        ServiceDefault[] services) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Category = TweakCategory.Services,
        Risk = risk,
        Warning = warning,
        IncludeInOneClick = includeInOneClick,

        // Detection reads the registry directly: it is kept in step because changes go through sc.exe,
        // and it avoids starting a PowerShell process for every card on the page.
        ScriptDetectIsQuick = true,
        ScriptDetect = (ctx, _) =>
        {
            var startTypes = services
                .Select(s => ctx.Registry.ReadValue(RegistryRoot.LocalMachine, $@"{ServicesKey}\{s.Name}", "Start"))
                .OfType<int>()
                .ToList();

            if (startTypes.Count == 0)
            {
                // None of these services exist on this edition of Windows (Fax is absent on Home).
                return Task.FromResult(TweakState.Unknown);
            }

            var disabled = startTypes.Count(t => t == 4);

            return Task.FromResult(
                disabled == startTypes.Count ? TweakState.Applied
                : disabled == 0 ? TweakState.NotApplied
                : TweakState.Partial);
        },

        ScriptApply = async (ctx, journal, ct) =>
        {
            foreach (var service in services)
            {
                if (SafetyGuard.IsServiceProtected(service.Name, out var reason))
                {
                    ctx.Log.Error($"BLOCKED service {service.Name}: {reason}");
                    return TweakResult.Blocked(id, reason!);
                }
            }

            // Only services that exist and are not already disabled are touched, and only those are
            // journalled, so revert never "restores" a service to a state we did not find it in.
            var toChange = new List<string>();

            foreach (var service in services)
            {
                var start = ctx.Registry.ReadValue(RegistryRoot.LocalMachine, $@"{ServicesKey}\{service.Name}", "Start");

                if (start is not int startType)
                {
                    ctx.Log.Trace($"    {service.Name}: not installed on this system, skipping");
                    continue;
                }

                if (startType == 4)
                {
                    ctx.Log.Trace($"    {service.Name}: already disabled");
                    continue;
                }

                var delayed = ctx.Registry.ReadValue(RegistryRoot.LocalMachine, $@"{ServicesKey}\{service.Name}", "DelayedAutostart");

                journal.CapturedState[$"service.{service.Name}.start"] = startType.ToString();
                journal.CapturedState[$"service.{service.Name}.delayed"] = delayed is int d && d == 1 ? "1" : "0";
                toChange.Add(service.Name);
            }

            if (toChange.Count == 0)
            {
                return TweakResult.NoChange(id);
            }

            var list = string.Join(",", toChange.Select(s => $"'{s}'"));

            foreach (var service in toChange)
            {
                try
                {
                    using var sc = new System.ServiceProcess.ServiceController(service);
                    journal.CapturedState[$"service.{service}.status"] = sc.Status.ToString();
                }
                catch
                {
                    // Service might not exist or could not be queried
                }
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                $$"""
                $ErrorActionPreference = 'Continue'
                $failed = $false
                foreach ($n in @({{list}})) {
                    Write-Output "Setting $n start type to Disabled"
                    & sc.exe config $n start= disabled | Out-Null
                    if ($LASTEXITCODE -ne 0) {
                        Write-Output "sc.exe config failed for $n (exit $LASTEXITCODE)"
                        $failed = $true
                        continue
                    }
                    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
                    if ($s -and $s.Status -ne 'Stopped') {
                        Write-Output "Stopping $n"
                        Stop-Service -Name $n -Force -ErrorAction Continue
                    }
                }
                if ($failed) { exit 1 }
                """,
                $"Disable services: {string.Join(", ", toChange)}",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok(id, $"\"{name}\" applied.")
                : TweakResult.Fail(id, "One or more services could not be disabled. The console has the detail.");
        },

        ScriptRevert = async (ctx, journal, ct) =>
        {
            var lines = new List<string>();

            foreach (var service in services)
            {
                if (!journal.CapturedState.TryGetValue($"service.{service.Name}.start", out var start))
                {
                    continue;
                }

                if (SafetyGuard.IsServiceProtected(service.Name, out var reason))
                {
                    ctx.Log.Error($"BLOCKED service {service.Name}: {reason}");
                    return TweakResult.Blocked(id, reason!);
                }

                journal.CapturedState.TryGetValue($"service.{service.Name}.delayed", out var delayed);
                journal.CapturedState.TryGetValue($"service.{service.Name}.status", out var runState);

                var scStart = start switch
                {
                    "2" when delayed == "1" => "delayed-auto",
                    "2" => "auto",
                    "3" => "demand",
                    "4" => "disabled",
                    _ => "demand"
                };

                lines.Add($"Restore-Svc '{service.Name}' '{scStart}' {(runState == "Running" ? "$true" : "$false")}");
            }

            if (lines.Count == 0)
            {
                return TweakResult.NoChange(id);
            }

            var outcome = await ctx.Runner.RunScriptAsync(
                $$"""
                $ErrorActionPreference = 'Continue'
                $script:failed = $false
                function Restore-Svc($n, $start, $wasRunning) {
                    Write-Output "Setting $n start type to $start"
                    & sc.exe config $n start= $start | Out-Null
                    if ($LASTEXITCODE -ne 0) {
                        Write-Output "sc.exe config failed for $n (exit $LASTEXITCODE)"
                        $script:failed = $true
                        return
                    }
                    if ($wasRunning) {
                        Write-Output "Starting $n"
                        Start-Service -Name $n -ErrorAction Continue
                    }
                }
                {{string.Join("\n", lines)}}
                if ($script:failed) { exit 1 }
                """,
                $"Restore services for \"{name}\"",
                ct);

            return outcome.Succeeded
                ? TweakResult.Ok(id, $"\"{name}\" undone.")
                : TweakResult.Fail(id, "One or more services could not be restored. The console has the detail.");
        },

        PopulateDefaultRollback = (ctx, journal, _) =>
        {
            foreach (var service in services)
            {
                if (ctx.Registry.ReadValue(RegistryRoot.LocalMachine, $@"{ServicesKey}\{service.Name}", "Start") is not int)
                {
                    continue;
                }

                journal.CapturedState[$"service.{service.Name}.start"] = service.DefaultStart.ToString();
                journal.CapturedState[$"service.{service.Name}.delayed"] = service.DefaultDelayed ? "1" : "0";
                journal.CapturedState[$"service.{service.Name}.status"] = service.DefaultRunning ? "Running" : "Stopped";
            }

            return Task.CompletedTask;
        }
    };
}
