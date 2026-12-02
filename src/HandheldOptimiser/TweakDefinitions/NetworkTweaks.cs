using System.Net.NetworkInformation;
using Microsoft.Win32;
using HandheldOptimiser.Models;

namespace HandheldOptimiser.TweakDefinitions;

public static class NetworkTweaks
{
    private const string WirelessSubgroup = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";
    private const string WifiPowerSavingSetting = "12bbebe6-58d6-4636-95bb-3217ef867c1a";
    private const string TcpInterfacesKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";

    public static IReadOnlyList<Tweak> All =>
    [
        NetworkThrottling,
        WifiPowerSaving,
        DisableNagle,
        Ndu,
        UpdateSharing
    ];

    public static Tweak WifiPowerSaving => PowerPlanHelper.CreateTweak(
        id: "network.wifi_powersaving",
        name: "Turn off Wi-Fi power saving",
        description:
            "Sets the wireless adapter power saving mode to Maximum Performance across all power plans, " +
            "reducing ping spikes and hitching in online games and cloud or remote play streaming.",
        category: TweakCategory.Network,
        risk: RiskLevel.Moderate,
        warning:
            "Keeping Wi-Fi at maximum performance on battery uses slightly more power while idle or playing.",
        includeInOneClick: false,
        subgroup: WirelessSubgroup,
        setting: WifiPowerSavingSetting,
        ac: 0,
        dc: 0,
        defaultAc: 0,
        defaultDc: 2);

    public static Tweak DisableNagle => CreateNagleTweak();

    public static Tweak CreateNagleTweak(Func<IReadOnlyList<string>>? getInterfaceIds = null)
    {
        var readIds = getInterfaceIds ?? GetActiveTcpInterfaceIds;

        return new()
        {
            Id = "network.nagle",
            Name = "Turn off TCP packet delay (Nagle's algorithm)",
            Description =
                "Sets TcpAckFrequency and TCPNoDelay to 1 on active network adapters so Windows sends " +
                "small TCP game packets immediately instead of waiting to batch them.",
            Category = TweakCategory.Network,
            Risk = RiskLevel.Moderate,
            RequiresReboot = true,
            IncludeInOneClick = false,
            Warning =
                "Most action games and shooters use UDP and will not change. Helps TCP-based online games " +
                "(such as MMOs and ARPGs), and may slightly increase Wi-Fi packet overhead.",
            ScriptDetectIsQuick = true,

            ScriptDetect = (ctx, _) =>
            {
                var ids = ValidInterfaceIds(readIds());
                if (ids.Count == 0)
                {
                    return Task.FromResult(TweakState.Unknown);
                }

                var total = ids.Count * 2;
                var applied = 0;

                foreach (var guid in ids)
                {
                    var key = $@"{TcpInterfacesKey}\{guid}";
                    if (ctx.Registry.ReadValue(RegistryRoot.LocalMachine, key, "TcpAckFrequency") is 1)
                    {
                        applied++;
                    }

                    if (ctx.Registry.ReadValue(RegistryRoot.LocalMachine, key, "TCPNoDelay") is 1)
                    {
                        applied++;
                    }
                }

                return Task.FromResult(
                    applied == total ? TweakState.Applied
                    : applied == 0 ? TweakState.NotApplied
                    : TweakState.Partial);
            },

            ScriptApply = (ctx, journal, _) =>
            {
                var ids = ValidInterfaceIds(readIds());
                if (ids.Count == 0)
                {
                    return Task.FromResult(TweakResult.NoChange("network.nagle", "No active network adapters were found."));
                }

                var changed = false;
                var failed = false;

                foreach (var guid in ids)
                {
                    var key = $@"{TcpInterfacesKey}\{guid}";
                    foreach (var valueName in new[] { "TcpAckFrequency", "TCPNoDelay" })
                    {
                        var existing = ctx.Registry.ReadValue(RegistryRoot.LocalMachine, key, valueName);
                        if (existing is 1)
                        {
                            continue;
                        }

                        var snapshot = ctx.Registry.WriteValue(
                            new RegistryValueSpec(RegistryRoot.LocalMachine, key, valueName, 1, RegistryValueKind.DWord));
                        if (snapshot is null)
                        {
                            failed = true;
                            continue;
                        }

                        // Stored in CapturedState rather than RegistrySnapshots because dynamic adapter GUID
                        // subkeys are not statically listed on the Tweak for OwnsRegistryValue.
                        journal.CapturedState.TryAdd(
                            $"nagle.{guid}.{valueName}",
                            existing is int prior ? prior.ToString(System.Globalization.CultureInfo.InvariantCulture) : "absent");
                        changed = true;
                    }
                }

                if (failed)
                {
                    return Task.FromResult(TweakResult.Fail("network.nagle", "Could not update one or more network adapters. The console has the detail."));
                }

                return Task.FromResult(changed
                    ? TweakResult.Ok("network.nagle", "TCP packet delay turned off on active adapters.", rebootRequired: true)
                    : TweakResult.NoChange("network.nagle"));
            },

            ScriptRevert = (ctx, journal, _) =>
            {
                var changed = false;
                var failed = false;

                foreach (var (entryKey, saved) in journal.CapturedState)
                {
                    if (!entryKey.StartsWith("nagle.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var parts = entryKey.Split('.');
                    if (parts.Length != 3
                        || !Guid.TryParse(parts[1], out var parsedGuid)
                        || parts[2] is not ("TcpAckFrequency" or "TCPNoDelay"))
                    {
                        continue;
                    }

                    var guid = parsedGuid.ToString("B").ToUpperInvariant();
                    var valueName = parts[2];
                    var key = $@"{TcpInterfacesKey}\{guid}";

                    RegistryValueSnapshot snapshot;
                    if (saved == "absent")
                    {
                        snapshot = new RegistryValueSnapshot
                        {
                            Root = RegistryRoot.LocalMachine,
                            SubKey = key,
                            ValueName = valueName,
                            KeyExisted = true,
                            ValueExisted = false
                        };
                    }
                    else if (int.TryParse(saved, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var prior))
                    {
                        snapshot = new RegistryValueSnapshot
                        {
                            Root = RegistryRoot.LocalMachine,
                            SubKey = key,
                            ValueName = valueName,
                            KeyExisted = true,
                            ValueExisted = true,
                            OriginalKind = RegistryValueKind.DWord,
                            OriginalValue = prior.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        };
                    }
                    else
                    {
                        continue;
                    }

                    if (ctx.Registry.RestoreSnapshot(snapshot))
                    {
                        changed = true;
                    }
                    else
                    {
                        failed = true;
                    }
                }

                if (failed)
                {
                    return Task.FromResult(TweakResult.Fail("network.nagle", "Could not restore one or more network adapters. The console has the detail."));
                }

                return Task.FromResult(changed
                    ? TweakResult.Ok("network.nagle", "TCP packet delay settings restored.", rebootRequired: true)
                    : TweakResult.NoChange("network.nagle"));
            },

            PopulateDefaultRollback = (_, journal, _) =>
            {
                foreach (var guid in ValidInterfaceIds(readIds()))
                {
                    journal.CapturedState[$"nagle.{guid}.TcpAckFrequency"] = "absent";
                    journal.CapturedState[$"nagle.{guid}.TCPNoDelay"] = "absent";
                }

                return Task.CompletedTask;
            }
        };
    }

    private static IReadOnlyList<string> GetActiveTcpInterfaceIds()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                                 or NetworkInterfaceType.Wireless80211
                                 or NetworkInterfaceType.GigabitEthernet
                             && ni.OperationalStatus != OperationalStatus.NotPresent)
                .Select(ni => ni.Id)
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static List<string> ValidInterfaceIds(IEnumerable<string> rawIds)
    {
        var result = new List<string>();
        foreach (var raw in rawIds)
        {
            if (Guid.TryParse(raw, out var guid))
            {
                var formatted = guid.ToString("B").ToUpperInvariant();
                if (!result.Contains(formatted, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(formatted);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// DODownloadMode 0 is "HTTP only": Delivery Optimization still downloads updates from Microsoft, it
    /// just stops trading pieces with other PCs. Everything else about Delivery Optimization is behind
    /// <see cref="Services.SafetyGuard"/>, which lets this one value through and nothing else.
    /// </summary>
    public static Tweak UpdateSharing => new()
    {
        Id = "network.updatesharing",
        Name = "Turn off update sharing with other PCs",
        Description =
            "Stops Windows sharing update downloads with other PCs. Updates still download from " +
            "Microsoft as normal. Matters most when docked on a network with other Windows PCs.",
        Category = TweakCategory.BackgroundActivity,
        Risk = RiskLevel.Moderate,
        RequiresReboot = true,
        IncludeInOneClick = false,
        Warning =
            "Settings > Windows Update > Delivery Optimization shows \"Some settings are managed by your " +
            "organization\" and its sharing switch is greyed out until you undo this tweak.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization",
                "DODownloadMode", 0, RegistryValueKind.DWord, RegistryDefault.Absent)
        ]
    };

    /// <summary>
    /// The multimedia scheduler caps non-multimedia network packet processing at 10 packets/ms while
    /// audio or video is playing. 0xFFFFFFFF removes the cap. Stored as a DWORD, so it is written as -1.
    /// </summary>
    public static Tweak NetworkThrottling => new()
    {
        Id = "network.throttling",
        Name = "Turn off network throttling",
        Description =
            "Removes the cap Windows puts on network traffic while audio is playing, which is always the " +
            "case in a game. Can smooth out ping spikes.",
        Category = TweakCategory.Network,
        Risk = RiskLevel.Safe,
        RequiresReboot = true,
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord, RegistryDefault.Of(10))
        ]
    };

    /// <summary>
    /// Ndu is a kernel driver, not a service, so its start type lives only in the registry and there is
    /// nothing to stop at runtime; it unloads on the next boot.
    /// </summary>
    public static Tweak Ndu => new()
    {
        Id = "network.ndu",
        Name = "Turn off network data usage counting",
        Description =
            "Stops the Network Data Usage (Ndu) driver, which counts how much data each app uses.",
        Category = TweakCategory.Network,
        Risk = RiskLevel.Moderate,
        RequiresReboot = true,
        Warning =
            "Data usage in Settings and Task Manager's per-app network history stop updating, and " +
            "metered-connection data limits are no longer tracked.",
        RegistryValues =
        [
            new(RegistryRoot.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Ndu", "Start", 4, RegistryValueKind.DWord, RegistryDefault.Of(2))
        ]
    };
}
