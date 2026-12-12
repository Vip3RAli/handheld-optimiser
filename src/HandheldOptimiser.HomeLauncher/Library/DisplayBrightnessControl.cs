using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Reads and sets brightness across the handheld's built-in screen (WMI) and any connected external
/// monitors supporting DDC/CI (such as USB-C, DisplayPort, or HDMI displays). Runs in the player's
/// desktop session because Session 0 services have no desktop monitor handles.
/// </summary>
internal static class DisplayBrightnessControl
{
    private const string WmiScope = @"root\wmi";
    private const uint EddGetDeviceInterfaceName = 0x00000001;
    private const byte VcpBrightness = 0x10;

    /// <summary>Reads every controllable screen and its current brightness (0..100).</summary>
    public static IReadOnlyList<DisplayBrightness> ReadAll()
    {
        var results = new List<DisplayBrightness>();
        var builtIn = ReadBuiltIn();
        if (builtIn is { } internalPanel)
        {
            results.Add(new DisplayBrightness(
                DisplayBrightness.BuiltInId,
                DisplayBrightness.CleanDisplayName(null, null, isBuiltIn: true),
                Math.Clamp(internalPanel.Level, 0, 100),
                IsBuiltIn: true));
        }

        var friendlyNames = ReadFriendlyNames();
        var builtInScreens = ReadBuiltInScreenNames();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DisplayBrightness.BuiltInId };
        var externalIndex = 0;

        foreach (var mon in EnumerateDesktopMonitors())
        {
            if (builtIn is { InstanceKey.Length: > 0 } b &&
                string.Equals(b.InstanceKey, mon.InstanceKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (builtInScreens.Contains(mon.GdiDevice))
            {
                continue;
            }

            if (mon.PhysicalHandles.Length == 0)
            {
                continue;
            }

            try
            {
                foreach (var phys in mon.PhysicalHandles)
                {
                    if (!TryReadMonitorBrightness(phys.Handle, out var min, out var current, out var max) || max <= min)
                    {
                        continue;
                    }

                    externalIndex++;
                    var baseId = DisplayBrightness.SanitiseExternalId(mon.DeviceId, externalIndex);
                    var id = MakeUniqueId(baseId, usedIds);
                    friendlyNames.TryGetValue(mon.InstanceKey, out var edidName);
                    var name = DisplayBrightness.CleanDisplayName(edidName, phys.Description ?? mon.DeviceName, isBuiltIn: false);
                    var percent = DisplayBrightness.ToPercent(min, current, max);
                    results.Add(new DisplayBrightness(id, name, percent, IsBuiltIn: false));
                }
            }
            finally
            {
                DestroyMonitors(mon.PhysicalHandles);
            }
        }

        return results;
    }

    /// <summary>Sets brightness (0..100%) on the specified display ID.</summary>
    public static bool Set(string id, int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        if (string.Equals(id, DisplayBrightness.BuiltInId, StringComparison.OrdinalIgnoreCase))
        {
            return Brightness.Set(clamped);
        }

        var builtIn = ReadBuiltIn();
        var builtInScreens = ReadBuiltInScreenNames();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DisplayBrightness.BuiltInId };
        var externalIndex = 0;

        foreach (var mon in EnumerateDesktopMonitors())
        {
            if (builtIn is { InstanceKey.Length: > 0 } b &&
                string.Equals(b.InstanceKey, mon.InstanceKey, StringComparison.OrdinalIgnoreCase))
            {
                DestroyMonitors(mon.PhysicalHandles);
                continue;
            }

            if (builtInScreens.Contains(mon.GdiDevice))
            {
                DestroyMonitors(mon.PhysicalHandles);
                continue;
            }

            if (mon.PhysicalHandles.Length == 0)
            {
                continue;
            }

            try
            {
                foreach (var phys in mon.PhysicalHandles)
                {
                    if (!TryReadMonitorBrightness(phys.Handle, out var min, out _, out var max) || max <= min)
                    {
                        continue;
                    }

                    externalIndex++;
                    var baseId = DisplayBrightness.SanitiseExternalId(mon.DeviceId, externalIndex);
                    var candidateId = MakeUniqueId(baseId, usedIds);
                    if (!string.Equals(candidateId, id, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var target = DisplayBrightness.FromPercent(clamped, min, max);
                    if (SetMonitorBrightness(phys.Handle, target))
                    {
                        return true;
                    }

                    return SetVCPFeature(phys.Handle, VcpBrightness, target);
                }
            }
            finally
            {
                DestroyMonitors(mon.PhysicalHandles);
            }
        }

        return false;
    }

    private static string MakeUniqueId(string baseId, HashSet<string> usedIds)
    {
        var candidate = baseId;
        var suffix = 2;
        while (!usedIds.Add(candidate))
        {
            candidate = $"{baseId}-{suffix++}";
        }

        return candidate;
    }

    private static (string InstanceKey, int Level)? ReadBuiltIn()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(WmiScope,
                "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var results = searcher.Get();
            foreach (var screen in results)
            {
                using (screen)
                {
                    var key = DisplayBrightness.NormaliseInstanceKey(screen["InstanceName"] as string);
                    var level = Convert.ToInt32(screen["CurrentBrightness"], System.Globalization.CultureInfo.InvariantCulture);
                    return (key, level);
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException)
        {
            Program.Log($"Could not read built-in brightness: {ex.Message}");
        }

        return null;
    }

    private static Dictionary<string, string> ReadFriendlyNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(WmiScope, "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
            using var results = searcher.Get();
            foreach (var item in results)
            {
                using (item)
                {
                    var key = DisplayBrightness.NormaliseInstanceKey(item["InstanceName"] as string);
                    if (key.Length == 0 || item["UserFriendlyName"] is not ushort[] raw)
                    {
                        continue;
                    }

                    var chars = raw.TakeWhile(c => c != 0).Select(c => (char)c).ToArray();
                    var name = new string(chars).Trim();
                    if (name.Length > 0)
                    {
                        map[key] = name;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            // Friendly names are best-effort; fallback descriptions still work.
        }

        return map;
    }

    private static HashSet<string> ReadBuiltInScreenNames()
    {
        var builtIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (screen, tech) in Native.ScreenConnections())
            {
                if (Displays.IsBuiltIn(tech))
                {
                    builtIn.Add(screen);
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
        }

        return builtIn;
    }

    private static bool TryReadMonitorBrightness(nint handle, out uint min, out uint current, out uint max)
    {
        if (GetMonitorBrightness(handle, out min, out current, out max) && max > min)
        {
            return true;
        }

        if (GetVCPFeatureAndVCPFeatureReply(handle, VcpBrightness, 0, out current, out max) && max > 0)
        {
            min = 0;
            return true;
        }

        min = 0;
        current = 0;
        max = 0;
        return false;
    }

    private static List<DesktopMonitor> EnumerateDesktopMonitors()
    {
        var list = new List<DesktopMonitor>();
        try
        {
            EnumDisplayMonitors(0, 0, (hMon, _, _, _) =>
            {
                var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(hMon, ref info))
                {
                    return true;
                }

                var dev = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                var deviceId = string.Empty;
                var deviceName = string.Empty;
                if (EnumDisplayDevices(info.DeviceName, 0, ref dev, EddGetDeviceInterfaceName))
                {
                    deviceId = dev.DeviceID ?? string.Empty;
                    deviceName = dev.DeviceString ?? string.Empty;
                }

                var phys = Array.Empty<PhysicalHandle>();
                if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out var count) && count > 0)
                {
                    var native = new PhysicalMonitor[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMon, count, native))
                    {
                        phys = new PhysicalHandle[count];
                        for (var i = 0; i < count; i++)
                        {
                            phys[i] = new PhysicalHandle(native[i].Handle, native[i].Description);
                        }
                    }
                }

                list.Add(new DesktopMonitor(
                    info.DeviceName ?? string.Empty,
                    deviceId,
                    DisplayBrightness.NormaliseInstanceKey(deviceId),
                    deviceName,
                    phys));
                return true;
            }, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception)
        {
            Program.Log($"Could not enumerate monitors: {ex.Message}");
        }

        return list;
    }

    private static void DestroyMonitors(PhysicalHandle[] handles)
    {
        if (handles.Length == 0)
        {
            return;
        }

        var native = new PhysicalMonitor[handles.Length];
        for (var i = 0; i < handles.Length; i++)
        {
            native[i] = new PhysicalMonitor { Handle = handles[i].Handle, Description = handles[i].Description ?? string.Empty };
        }

        _ = DestroyPhysicalMonitors((uint)native.Length, native);
    }

    private sealed record DesktopMonitor(string GdiDevice, string DeviceId, string InstanceKey, string DeviceName, PhysicalHandle[] PhysicalHandles);
    private sealed record PhysicalHandle(nint Handle, string? Description);

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public nint Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(nint hMonitor, uint dwPhysicalMonitorArraySize, [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(nint hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(nint hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(nint hMonitor, byte bVCPCode, nint pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(nint hMonitor, byte bVCPCode, uint dwNewValue);
}
