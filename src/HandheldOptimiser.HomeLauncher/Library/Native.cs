using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HandheldOptimiser.HomeLauncher.Library;

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    public const uint ErrorSuccess = 0;

    [LibraryImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    public static partial uint XInputGetState(uint userIndex, out XInputState state);

    public static bool IsOnBattery() => GetSystemPowerStatus(out var status) && status.AcLineStatus == 0;

    [LibraryImport("user32.dll", EntryPoint = "PrivateExtractIconsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PrivateExtractIcons(string file, int index, int cx, int cy,
        out nint icon, out uint iconId, uint count, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(int processId);

    public const int AsfwAny = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput
    {
        public uint Type;
        // On x64 the union that follows starts at offset 8.
        public uint Alignment;
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
        // INPUT is 40 bytes because its largest member (MOUSEINPUT) is longer than KEYBDINPUT; this pads to it.
        public nint Padding;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial uint SendInput(uint count, KeyInput* inputs, int size);

    private const uint InputKeyboard = 1;
    private const ushort VkMenu = 0x12;
    private const uint KeyEventFKeyUp = 0x0002;

    /// <summary>
    /// Lets a program that a service started take the foreground. Windows only gives it to a program that
    /// has just had input, which a service-started one has not, so one Alt press is sent first.
    /// </summary>
    public static unsafe void TakeForegroundRights()
    {
        var inputs = stackalloc KeyInput[2];
        inputs[0] = new KeyInput { Type = InputKeyboard, VirtualKey = VkMenu };
        inputs[1] = new KeyInput { Type = InputKeyboard, VirtualKey = VkMenu, Flags = KeyEventFKeyUp };
        SendInput(2, inputs, sizeof(KeyInput));
        AllowSetForegroundWindow(AsfwAny);
    }

    /// <summary>
    /// Puts a window in front even when this process does not own the foreground: the Alt press has to
    /// come straight before SetForegroundWindow, or Windows has handed the right on by the time it is asked.
    /// </summary>
    public static void BringToFront(nint window)
    {
        TakeForegroundRights();
        SetForegroundWindow(window);
    }

    private const int SwMinimize = 6;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint window, int command);

    /// <summary>
    /// Minimises another program's window without waiting for it to answer, so a game that is busy or
    /// paused cannot hold the library up.
    /// </summary>
    public static void Minimise(nint window) => ShowWindowAsync(window, SwMinimize);

    [LibraryImport("api-ms-win-gaming-experience-l1-1-0.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsGamingFullScreenExperienceActive();

    /// <summary>
    /// Whether Windows is in its full screen experience (Xbox mode) right now. False on a build of Windows
    /// that does not have it, which is the same API set the main app checks for it.
    /// </summary>
    public static bool IsFullScreenExperience()
    {
        try
        {
            return IsGamingFullScreenExperienceActive();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private const ushort VkShift = 0x10;

    /// <summary>
    /// Presses and lets go of one key, with Shift held when asked, for whatever window has the keyboard.
    /// The store sign-in page uses it: the controller's presses become Tab, Shift+Tab, Enter and the arrows.
    /// </summary>
    public static unsafe bool PressKey(ushort virtualKey, bool shift = false)
    {
        var inputs = stackalloc KeyInput[4];
        var count = 0u;
        if (shift)
        {
            inputs[count++] = new KeyInput { Type = InputKeyboard, VirtualKey = VkShift };
        }

        inputs[count++] = new KeyInput { Type = InputKeyboard, VirtualKey = virtualKey };
        inputs[count++] = new KeyInput { Type = InputKeyboard, VirtualKey = virtualKey, Flags = KeyEventFKeyUp };
        if (shift)
        {
            inputs[count++] = new KeyInput { Type = InputKeyboard, VirtualKey = VkShift, Flags = KeyEventFKeyUp };
        }

        return SendInput(count, inputs, sizeof(KeyInput)) == count;
    }

    private const ushort VkLeftWindows = 0x5B;
    private const ushort VkG = 0x47;

    [LibraryImport("user32.dll", EntryPoint = "GetDesktopWindow")]
    public static partial nint DesktopWindow();

    /// <summary>
    /// Opens Xbox Game Bar as the player would, with Win+G. Windows does not deliver a synthetic key to an
    /// elevated window, so this does nothing while the main app is in front.
    /// </summary>
    /// <returns>False when Windows would not take the key presses.</returns>
    public static unsafe bool PressWinG()
    {
        var inputs = stackalloc KeyInput[4];
        inputs[0] = new KeyInput { Type = InputKeyboard, VirtualKey = VkLeftWindows };
        inputs[1] = new KeyInput { Type = InputKeyboard, VirtualKey = VkG };
        inputs[2] = new KeyInput { Type = InputKeyboard, VirtualKey = VkG, Flags = KeyEventFKeyUp };
        inputs[3] = new KeyInput { Type = InputKeyboard, VirtualKey = VkLeftWindows, Flags = KeyEventFKeyUp };
        return SendInput(4, inputs, sizeof(KeyInput)) == 4;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string name);

    /// <summary>
    /// Puts a window of the main app in front. Windows only allows this from the program the player is
    /// using, which the library is when a menu row is pressed.
    ///
    /// The main app runs as administrator and the library does not, so Windows will not let the library
    /// restore that window if it is minimised. The window is asked to restore itself instead, with a
    /// message the main app has agreed to take from the library (<paramref name="showMessage"/>); an
    /// older main app ignores it and is simply brought forward as it is.
    /// </summary>
    /// <returns>False when Windows would not give the window the foreground.</returns>
    public static bool BringToFront(nint window, int processId, string showMessage)
    {
        AllowSetForegroundWindow(processId);

        if (RegisterWindowMessage(showMessage) is var message and not 0)
        {
            PostMessage(window, message, 0, 0);
        }

        return SetForegroundWindow(window);
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* name, ref uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>
    /// The exe a process was started from, or null when it cannot be read. Asks only for the limited
    /// information any program may have about another, so it also works for one running as
    /// administrator, which Process.MainModule does not.
    /// </summary>
    public static unsafe string? ProcessPath(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0)
        {
            return null;
        }

        try
        {
            const int Capacity = 1024;
            var name = stackalloc char[Capacity];
            uint length = Capacity;
            return QueryFullProcessImageName(process, 0, name, ref length) ? new string(name, 0, (int)length) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(nint process, out IoCounters counters);

    /// <summary>
    /// How many bytes a process has written since it started, or null when it cannot be asked. Windows keeps
    /// the count as the writes happen, which is how a Steam download's progress is followed: Steam does not
    /// write its byte counts to the game's manifest until the download stops.
    /// </summary>
    public static long? BytesWritten(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0)
        {
            return null;
        }

        try
        {
            return GetProcessIoCounters(process, out var counters) ? (long)counters.WriteTransferCount : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "K32EnumProcesses", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumProcesses(int* processIds, uint sizeBytes, out uint bytesReturned);

    /// <summary>Process IDs for all running processes on the system, without allocating Process objects.</summary>
    public static unsafe List<int> ProcessIds()
    {
        var ids = new int[1024];
        while (true)
        {
            uint bytesReturned;
            fixed (int* pIds = ids)
            {
                if (!EnumProcesses(pIds, (uint)(ids.Length * sizeof(int)), out bytesReturned))
                {
                    return [];
                }
            }

            var count = (int)(bytesReturned / sizeof(int));
            if (count < ids.Length)
            {
                var result = new List<int>(count);
                for (var i = 0; i < count; i++)
                {
                    if (ids[i] > 0)
                    {
                        result.Add(ids[i]);
                    }
                }

                return result;
            }

            ids = new int[ids.Length * 2];
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EmptyWorkingSet(nint process);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBatteryStateData
    {
        public byte AcOnLine;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint CallNtPowerInformation(int level, nint input, uint inputLength, out SystemBatteryStateData output, uint outputLength);

    /// <summary>Estimated minutes of battery playtime remaining while discharging, or null when plugged in or unknown.</summary>
    public static int? ReadBatteryRemainingMinutes(int unknownRate, int level)
    {
        if (CallNtPowerInformation(level, 0, 0, out var state, (uint)Marshal.SizeOf<SystemBatteryStateData>()) != 0
            || state.AcOnLine != 0 || state.Charging != 0 || state.RemainingCapacity == 0 || state.Rate is 0 || state.Rate == unknownRate)
        {
            return null;
        }

        return (int)Math.Round(state.RemainingCapacity * 60.0 / Math.Abs(state.Rate));
    }

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool IsPwrHibernateAllowed();

    /// <summary>Sleeps or hibernates, and only returns once the device is awake again.</summary>
    [LibraryImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool wakeupEventsDisabled);

    // SYSTEM_POWER_CAPABILITIES, of which only the AoAc flag is read.
    private const int PowerCapabilitiesSize = 76;
    private const int AoAcOffset = 20;

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static unsafe partial bool GetPwrCapabilities(byte* capabilities);

    /// <summary>
    /// Whether the device sleeps with Modern Standby (always on, always connected), as most handhelds do.
    /// </summary>
    public static unsafe bool UsesModernStandby()
    {
        var capabilities = stackalloc byte[PowerCapabilitiesSize];
        return GetPwrCapabilities(capabilities) && capabilities[AoAcOffset] != 0;
    }

    private const uint WmSysCommand = 0x0112;
    private const nint ScMonitorPower = 0xF170;
    private const nint MonitorOff = 2;

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    /// <summary>Switches the display off, which is what sends a Modern Standby device to sleep.</summary>
    public static bool TurnDisplayOff(nint window) => PostMessage(window, WmSysCommand, ScMonitorPower, MonitorOff);

    public const uint WlanClientVersion = 2;
    public const int WlanInterfaceConnected = 1;
    public const int WlanOpcodeCurrentConnection = 7;

    [LibraryImport("wlanapi.dll")]
    public static partial uint WlanOpenHandle(uint clientVersion, nint reserved, out uint negotiatedVersion, out nint handle);

    [LibraryImport("wlanapi.dll")]
    public static partial uint WlanCloseHandle(nint handle, nint reserved);

    [LibraryImport("wlanapi.dll")]
    public static partial uint WlanEnumInterfaces(nint handle, nint reserved, out nint interfaceList);

    [LibraryImport("wlanapi.dll")]
    public static partial uint WlanQueryInterface(nint handle, in Guid interfaceGuid, int opcode, nint reserved,
        out uint dataSize, out nint data, nint opcodeValueType);

    [LibraryImport("wlanapi.dll")]
    public static partial void WlanFreeMemory(nint memory);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShellExecuteInfo
    {
        public uint Size;
        public uint Mask;
        public nint Window;
        public char* Verb;
        public char* File;
        public char* Parameters;
        public char* Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public char* Class;
        public nint ClassKey;
        public uint HotKey;
        public nint Icon;
        public nint Process;
    }

    // Needed for verbs such as "properties" that come from the shell rather than the file type.
    private const uint SeeMaskInvokeIdList = 0x0000000C;
    private const int SwShow = 5;

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteEx(ref ShellExecuteInfo info);

    /// <summary>Opens Explorer's Properties dialog for a file or folder.</summary>
    public static unsafe bool ShowProperties(string path)
    {
        fixed (char* verb = "properties", file = path)
        {
            var info = new ShellExecuteInfo
            {
                Size = (uint)sizeof(ShellExecuteInfo),
                Mask = SeeMaskInvokeIdList,
                Verb = verb,
                File = file,
                Show = SwShow
            };

            return ShellExecuteEx(ref info);
        }
    }

    /// <summary>
    /// The first icon in an exe or .ico at up to 256 px, which is what the store tiles show when a store
    /// keeps no cover art. Frozen, so it can be built off the UI thread.
    /// </summary>
    public static ImageSource? LoadIcon(string path, int size)
    {
        nint icon = 0;
        try
        {
            if (PrivateExtractIcons(path, 0, size, size, out icon, out _, 1, 0) == 0 || icon == 0)
            {
                return null;
            }

            var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or ExternalException)
        {
            return null;
        }
        finally
        {
            if (icon != 0)
            {
                DestroyIcon(icon);
            }
        }
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(nint rootPowerKey, out nint activePolicy);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    /// <summary>The active power plan's id, or null when it cannot be read.</summary>
    public static Guid? ActivePowerPlan()
    {
        if (PowerGetActiveScheme(0, out var policy) != ErrorSuccess || policy == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStructure<Guid>(policy);
        }
        finally
        {
            LocalFree(policy);
        }
    }

    // Not in the Windows SDK headers, but exported by powrprof.dll since Windows 10 1709. The Settings
    // app's power mode control calls these.
    [LibraryImport("powrprof.dll")]
    public static partial uint PowerGetEffectiveOverlayScheme(out Guid overlay);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSetActiveOverlayScheme(Guid overlay);

    /// <summary>DEVMODEW, laid out for a display rather than a printer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct DevMode
    {
        public fixed char DeviceName[32];
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        public fixed char FormName[32];
        public ushort LogPixels;
        public uint BitsPerPel;
        public uint PelsWidth;
        public uint PelsHeight;
        public uint DisplayFlags;
        public uint DisplayFrequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    public const uint DmPelsWidth = 0x00080000;
    public const uint DmPelsHeight = 0x00100000;
    public const uint DmDisplayFrequency = 0x00400000;
    public const uint DmInterlaced = 0x00000002;
    public const int DispChangeSuccessful = 0;
    public const int DispChangeRestart = 1;

    private const int EnumCurrentSettings = -1;
    private const uint CdsUpdateRegistry = 0x00000001;

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettings(string? deviceName, int modeNumber, ref DevMode mode);

    [LibraryImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ChangeDisplaySettingsEx(string? deviceName, ref DevMode mode, nint window, uint flags, nint parameters);

    /// <summary>The main screen's current resolution and refresh rate.</summary>
    public static bool CurrentDisplayMode(out DevMode mode) => DisplayMode(EnumCurrentSettings, out mode);

    /// <summary>One of the modes the main screen offers, numbered from 0; false past the last one.</summary>
    public static unsafe bool DisplayMode(int index, out DevMode mode)
    {
        mode = new DevMode { Size = (ushort)sizeof(DevMode) };
        return EnumDisplaySettings(null, index, ref mode);
    }

    /// <summary>Switches the main screen to a mode, for this user, kept after a restart when <paramref name="persist"/> is true.</summary>
    /// <returns>A DISP_CHANGE code; 0 is success.</returns>
    public static unsafe int ChangeDisplayMode(ref DevMode mode, bool persist = true)
    {
        mode.Size = (ushort)sizeof(DevMode);
        return ChangeDisplaySettingsEx(null, ref mode, 0, persist ? CdsUpdateRegistry : 0u, 0);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    public static partial nint ForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint window);

    public static bool IsMinimised(nint window) => IsIconic(window);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out WindowRect rect);

    /// <summary>The window's area in screen pixels, or 0 when it cannot be read.</summary>
    public static long WindowArea(nint window)
    {
        if (window == 0 || !GetWindowRect(window, out var rect))
        {
            return 0;
        }

        return (long)Math.Max(0, rect.Right - rect.Left) * Math.Max(0, rect.Bottom - rect.Top);
    }

    private static readonly nint HwndBottom = 1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>Drops a window to the bottom of the Z-order without activating it.</summary>
    public static void SendToBack(nint window)
    {
        if (window != 0)
        {
            SetWindowPos(window, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }
    }

    private const int SwRestore = 9;

    /// <summary>
    /// Puts a window straight behind another without activating it. Used to put the library back behind a
    /// game once the game is in front, so the library is what shows when the game closes.
    /// </summary>
    public static void PlaceBehind(nint window, nint inFront)
    {
        if (window != 0 && inFront != 0 && window != inFront)
        {
            SetWindowPos(window, inFront, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
        }
    }

    /// <summary>
    /// Puts another program's window in front, restored if it was minimised. Falls back to taking
    /// foreground rights if Windows holds the library in front. The library is left where it is in the
    /// Z-order: put in front, the game is above it anyway, and the library behind it is what shows when
    /// the game closes.
    /// </summary>
    public static bool SwitchTo(nint window, nint libraryWindow = 0)
    {
        if (window == 0)
        {
            return false;
        }

        var pid = WindowProcess(window);
        AllowSetForegroundWindow(pid != 0 ? pid : AsfwAny);

        if (IsIconic(window))
        {
            ShowWindow(window, SwRestore);
        }

        var switched = SetForegroundWindow(window);
        if (!switched || (libraryWindow != 0 && ForegroundWindow() == libraryWindow))
        {
            TakeForegroundRights();
            switched = SetForegroundWindow(window);
        }

        return switched || ForegroundWindow() == window;
    }

    // ----- Quick Resume -----

    private const uint ProcessSuspendResume = 0x0800;

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(nint process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(nint process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    /// <summary>
    /// A handle that can pause and resume the process, or 0 when Windows refuses one: for a process
    /// running as administrator, or one an anti-cheat driver protects. Close it with <see cref="CloseProcess"/>.
    /// </summary>
    public static nint OpenForPause(int processId) =>
        OpenProcess(ProcessSuspendResume | ProcessQueryLimitedInformation, false, processId);

    public static void CloseProcess(nint process) => CloseHandle(process);

    /// <summary>Stops every thread of the process. Each call needs one <see cref="ResumeProcess"/>.</summary>
    public static bool SuspendProcess(nint process) => NtSuspendProcess(process) >= 0;

    public static bool ResumeProcess(nint process) => NtResumeProcess(process) >= 0;

    /// <summary>When the process started, as a FILETIME, which tells it apart from a later one given the same id.</summary>
    public static long ProcessStarted(nint process) => GetProcessTimes(process, out var creation, out _, out _, out _) ? creation : 0;

    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;

    [LibraryImport("user32.dll")]
    private static unsafe partial nint SetWinEventHook(uint eventMin, uint eventMax, nint module,
        delegate* unmanaged<nint, uint, nint, int, int, uint, uint, void> callback, uint processId, uint threadId, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out int processId);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassName(nint window, char* name, int capacity);

    /// <summary>Raised on the thread that called <see cref="WatchForeground"/> whenever another window comes to the front.</summary>
    public static event Action<nint>? ForegroundChanged;

    /// <summary>Starts raising <see cref="ForegroundChanged"/>. Needs a message loop on this thread, as the UI thread has.</summary>
    public static unsafe nint WatchForeground() =>
        SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, &OnWinEvent, 0, 0, WinEventOutOfContext);

    public static void StopWatchingForeground(nint hook) => UnhookWinEvent(hook);

    [UnmanagedCallersOnly]
    private static void OnWinEvent(nint hook, uint winEvent, nint window, int objectId, int childId, uint thread, uint time)
    {
        // An exception cannot cross back into Windows, so it ends here.
        try
        {
            ForegroundChanged?.Invoke(window);
        }
        catch (Exception ex)
        {
            Program.Log($"Foreground change failed: {ex.Message}");
        }
    }

    /// <summary>The id of the process the window belongs to, or 0.</summary>
    public static int WindowProcess(nint window) => GetWindowThreadProcessId(window, out var processId) != 0 ? processId : 0;

    /// <summary>
    /// Whether the window is the stand-in Windows puts up for a program that has stopped responding,
    /// which is what a paused game's window turns into if it is brought to the front.
    /// </summary>
    public static unsafe bool IsGhostWindow(nint window)
    {
        const int Capacity = 16;
        var name = stackalloc char[Capacity];
        var length = GetClassName(window, name, Capacity);
        return length > 0 && new string(name, 0, length) == "Ghost";
    }

    // The display turning off and on, which is how a Modern Standby device's sleep and wake show up.
    public static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    public const int WmPowerBroadcast = 0x0218;
    public const int PbtApmSuspend = 0x0004;
    public const int PbtApmResumeSuspend = 0x0007;
    public const int PbtApmResumeAutomatic = 0x0012;
    public const int PbtPowerSettingChange = 0x8013;

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterPowerSettingNotification(nint notification);

    /// <summary>POWERBROADCAST_SETTING, for a setting whose data is one DWORD.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public uint Data;
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint QdcOnlyActivePaths = 2;
    private const int DisplayConfigGetSourceName = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    /// <summary>DISPLAYCONFIG_PATH_INFO: a screen Windows draws (the source) and where it shows (the target).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPath
    {
        public Luid SourceAdapter;
        public uint SourceId;
        public uint SourceModeIndex;
        public uint SourceStatus;
        public Luid TargetAdapter;
        public uint TargetId;
        public uint TargetModeIndex;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatus;
        public uint Flags;
    }

    /// <summary>DISPLAYCONFIG_MODE_INFO, which is only passed through.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DisplayModeInfo
    {
        public uint InfoType;
    }

    /// <summary>DISPLAYCONFIG_SOURCE_DEVICE_NAME: the \\.\DISPLAYn name of a source.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SourceDeviceName
    {
        public int Type;
        public uint Size;
        public Luid Adapter;
        public uint Id;
        public fixed char GdiDeviceName[32];
    }

    /// <summary>MONITORINFOEXW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MonitorInfo
    {
        public uint Size;
        public int MonitorLeft, MonitorTop, MonitorRight, MonitorBottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        public fixed char Device[32];
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    private static partial int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [LibraryImport("user32.dll")]
    private static unsafe partial int QueryDisplayConfig(uint flags, ref uint pathCount, DisplayPath* paths,
        ref uint modeCount, DisplayModeInfo* modes, nint topologyId);

    [LibraryImport("user32.dll")]
    private static unsafe partial int DisplayConfigGetDeviceInfo(SourceDeviceName* request);

    /// <summary>The \\.\DISPLAYn name of the screen a window is on, or null when it cannot be read.</summary>
    public static unsafe string? ScreenOf(nint window)
    {
        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        return monitor != 0 && GetMonitorInfo(monitor, ref info) ? new string(info.Device) : null;
    }

    /// <summary>
    /// Every screen Windows draws, by its \\.\DISPLAYn name, with the kind of connection each place it
    /// shows on uses (DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY). A screen duplicated on two displays is listed
    /// twice. Empty when Windows will not say.
    /// </summary>
    public static unsafe List<(string Screen, uint Technology)> ScreenConnections()
    {
        var found = new List<(string, uint)>();

        // Displays can come and go between the two calls, which then asks for a bigger buffer.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0)
            {
                return found;
            }

            var paths = new DisplayPath[pathCount];
            var modes = new DisplayModeInfo[modeCount];
            int result;
            fixed (DisplayPath* pathBuffer = paths)
            fixed (DisplayModeInfo* modeBuffer = modes)
            {
                result = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, pathBuffer, ref modeCount, modeBuffer, 0);
            }

            // ERROR_INSUFFICIENT_BUFFER: try again with the new sizes.
            if (result == 122)
            {
                continue;
            }

            if (result != 0)
            {
                return found;
            }

            for (var i = 0; i < pathCount; i++)
            {
                var request = new SourceDeviceName
                {
                    Type = DisplayConfigGetSourceName,
                    Size = (uint)sizeof(SourceDeviceName),
                    Adapter = paths[i].SourceAdapter,
                    Id = paths[i].SourceId
                };

                if (DisplayConfigGetDeviceInfo(&request) == 0)
                {
                    found.Add((new string(request.GdiDeviceName), paths[i].OutputTechnology));
                }
            }

            return found;
        }

        return found;
    }

    /// <summary>
    /// Hands the process's pages back to Windows. The library sits behind the game for hours, so its
    /// working set should be what the game can use, not what the library last touched.
    /// </summary>
    public static void TrimWorkingSet()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }
}
