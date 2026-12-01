using System.Runtime.InteropServices;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Raises the running game's CPU priority slightly (Above Normal) and clears Windows Efficiency Mode
/// (EcoQoS) so background tasks do not preempt gameplay or shader compilation. Skips anti-cheat games
/// and broad/system folders just like Quick Resume does.
/// </summary>
internal static partial class GameProcessPriority
{
    public const uint IdlePriorityClass = 0x00000040;
    public const uint NormalPriorityClass = 0x00000020;
    public const uint BelowNormalPriorityClass = 0x00004000;
    public const uint AboveNormalPriorityClass = 0x00008000;

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    /// <summary>Only boost games in a specific, non-system install folder with no detected anti-cheat.</summary>
    public static bool ShouldBoost(string? folder, string? antiCheat) =>
        !string.IsNullOrWhiteSpace(folder)
        && antiCheat is null
        && !GamePause.TooBroad(folder);

    /// <summary>Raise normal or lower priorities; leave High or Realtime untouched.</summary>
    public static bool ShouldRaisePriority(uint currentPriorityClass) =>
        currentPriorityClass is NormalPriorityClass or BelowNormalPriorityClass or IdlePriorityClass;

    public static unsafe int BoostProcesses(IEnumerable<int> processIds)
    {
        var boosted = 0;

        foreach (var pid in processIds)
        {
            var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
            if (handle == 0)
            {
                continue;
            }

            try
            {
                var changed = false;
                var current = GetPriorityClass(handle);
                if (current != 0 && ShouldRaisePriority(current) && SetPriorityClass(handle, AboveNormalPriorityClass))
                {
                    changed = true;
                }

                var throttling = new ProcessPowerThrottlingState
                {
                    Version = 1,
                    ControlMask = ProcessPowerThrottlingExecutionSpeed,
                    StateMask = 0
                };

                if (SetProcessInformation(handle, ProcessPowerThrottling, &throttling, (uint)sizeof(ProcessPowerThrottlingState)))
                {
                    changed = true;
                }

                if (changed)
                {
                    boosted++;
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return boosted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetPriorityClass(nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(nint process, uint priorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetProcessInformation(nint process, int processInformationClass,
        void* processInformation, uint processInformationSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
