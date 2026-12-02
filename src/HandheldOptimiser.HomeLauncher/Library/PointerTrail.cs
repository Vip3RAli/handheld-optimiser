using System.Runtime.InteropServices;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Keeps the mouse pointer moving in Xbox mode. On the Ally (2026-12-01) the pointer drawn by the graphics
/// card froze in place in Xbox mode outside games, while Windows went on moving the real pointer: things
/// lit up under it, and Win+Shift+S, which draws its own, showed it moving. A pointer trail makes Windows
/// draw the pointer itself, which fixed it. The shortest trail is switched on for this sign-in only and
/// never saved, and Windows signs out to leave Xbox mode, so the desktop is left as the player set it.
/// </summary>
internal static partial class PointerTrail
{
    private const uint GetMouseTrails = 0x005E;
    private const uint SetMouseTrails = 0x005D;

    // Tells running programs of the change, without writing it to the player's settings.
    private const uint SendChange = 0x0002;

    /// <summary>The shortest trail there is. 0 and 1 both mean no trail.</summary>
    internal const int Shortest = 2;

    /// <summary>Whether to switch the trail on: in Xbox mode, and only when the player has none of their own.</summary>
    internal static bool ShouldTurnOn(bool fullScreenExperience, int trails) => fullScreenExperience && trails <= 1;

    /// <summary>Switches the shortest trail on for this sign-in when Windows is in Xbox mode.</summary>
    public static void KeepPointerMoving()
    {
        try
        {
            var trails = 0;
            if (!SystemParametersInfoW(GetMouseTrails, 0, ref trails, 0)
                || !ShouldTurnOn(Native.IsFullScreenExperience(), trails))
            {
                return;
            }

            var none = 0;
            if (SystemParametersInfoW(SetMouseTrails, Shortest, ref none, SendChange))
            {
                Program.Log("Xbox mode: switched on the shortest pointer trail for this sign-in, so the pointer is drawn by Windows and does not freeze");
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Nothing to do on a Windows without it.
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint action, uint param, ref int value, uint flags);
}
