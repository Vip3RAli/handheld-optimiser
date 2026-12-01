using System.Runtime.InteropServices;

namespace HandheldOptimiser.PowerService;

/// <summary>
/// Purges Windows' standby memory list before a game starts so stale file cache does not force
/// page-fault stutters on 16 GB shared-memory handhelds. Runs in the service (which already holds
/// administrator/SYSTEM rights) and is rate-limited so repeated launches cannot thrash the cache.
/// </summary>
internal static partial class StandbyMemory
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    private const string SeProfileSingleProcessPrivilege = "SeProfileSingleProcessPrivilege";
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int SystemMemoryListInformation = 80;
    private const int MemoryPurgeStandbyList = 4;

    private static readonly object Gate = new();
    private static DateTime _lastPurge = DateTime.MinValue;

    public static bool CanPurge(DateTime now, DateTime lastPurge, TimeSpan minInterval) =>
        lastPurge == DateTime.MinValue || now - lastPurge >= minInterval;

    public static AutoTdpStatus Answer(AutoTdpStatus last)
    {
        var now = MonotonicClock.UtcNow;
        lock (Gate)
        {
            if (!CanPurge(now, _lastPurge, Cooldown))
            {
                return last;
            }

            _lastPurge = now;
        }

        Purge();
        return last;
    }

    public static void Purge()
    {
        if (!EnablePrivilege(SeProfileSingleProcessPrivilege))
        {
            Log.Write("Standby memory purge skipped: could not enable SeProfileSingleProcessPrivilege");
            return;
        }

        var before = AvailableMemoryMb();
        var command = MemoryPurgeStandbyList;
        var status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
        if (status != 0)
        {
            Log.Write($"Standby memory purge failed (NTSTATUS 0x{status:X8})");
            return;
        }

        var after = AvailableMemoryMb();
        var freed = before is { } b && after is { } a ? Math.Max(0, a - b) : (long?)null;
        Log.Write(freed is { } mb
            ? $"Standby memory purged (+{mb} MB available, now {after} MB free)"
            : "Standby memory purged");
    }

    private static long? AvailableMemoryMb()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)(status.AvailPhys / (1024 * 1024)) : null;
    }

    private static bool EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            return false;
        }

        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid))
            {
                return false;
            }

            var privileges = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, 0, 0))
            {
                return false;
            }

            // ERROR_NOT_ALL_ASSIGNED (1300): AdjustTokenPrivileges returns true even when the privilege wasn't granted.
            return Marshal.GetLastPInvokeError() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? systemName, string name, out Luid luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(nint tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, nint previousState, nint returnLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);
}
