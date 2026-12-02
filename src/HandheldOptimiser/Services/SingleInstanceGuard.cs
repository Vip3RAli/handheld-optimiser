using System.Runtime.InteropServices;

namespace HandheldOptimiser.Services;

/// <summary>
/// Ensures only one copy of Handheld Optimiser runs at a time. A second launch signals the running
/// instance to bring its window to the front (or start an update) and exits.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultShowEventName = @"Local\HandheldOptimiser.MainApp.Show";
    public const string DefaultUpdateEventName = @"Local\HandheldOptimiser.MainApp.Update";

    private const uint AsfwAny = 0xFFFFFFFF;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    private readonly EventWaitHandle _showEvent;
    private readonly EventWaitHandle _updateEvent;
    private RegisteredWaitHandle? _showRegistration;
    private RegisteredWaitHandle? _updateRegistration;
    private bool _disposed;

    private SingleInstanceGuard(EventWaitHandle showEvent, EventWaitHandle updateEvent)
    {
        _showEvent = showEvent;
        _updateEvent = updateEvent;
    }

    public static SingleInstanceGuard? TryAcquire(
        bool installUpdate,
        string showEventName = DefaultShowEventName,
        string updateEventName = DefaultUpdateEventName)
    {
        EventWaitHandle? showEvent = null;
        EventWaitHandle? updateEvent = null;

        try
        {
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName, out var createdNew);
            updateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, updateEventName);

            if (!createdNew)
            {
                try
                {
                    AllowSetForegroundWindow(AsfwAny);
                }
                catch
                {
                    // Best-effort foreground handoff.
                }

                (installUpdate ? updateEvent : showEvent).Set();
                updateEvent.Dispose();
                showEvent.Dispose();
                return null;
            }

            return new SingleInstanceGuard(showEvent, updateEvent);
        }
        catch (UnauthorizedAccessException)
        {
            updateEvent?.Dispose();
            showEvent?.Dispose();
            return null;
        }
    }

    public void Listen(Action onShow, Action onUpdate)
    {
        if (_disposed)
        {
            return;
        }

        _showRegistration?.Unregister(null);
        _updateRegistration?.Unregister(null);

        _showRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => onShow(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _updateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _updateEvent,
            (_, _) => onUpdate(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _showRegistration?.Unregister(null);
        _updateRegistration?.Unregister(null);
        _showRegistration = null;
        _updateRegistration = null;
        _showEvent.Dispose();
        _updateEvent.Dispose();
    }
}
