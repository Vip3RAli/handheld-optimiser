namespace HandheldOptimiser.PowerService;

/// <summary>
/// Pure policy helpers for the Auto-mode desktop fan controller: when a custom curve selected in the
/// Game Bar widget should control the fans outside games and full screen mode.
/// </summary>
internal static class DesktopFans
{
    /// <summary>
    /// Returns true only when Auto mode is active, a non-default fan mode is chosen, no TDP Engine session
    /// is running, no game is actively rendering, and Windows is not in full screen mode.
    /// </summary>
    public static bool ShouldApply(bool autoMode, string? desktopFans, bool sessionActive,
        bool gameRendering, bool fullScreenMode) =>
        autoMode
        && !string.IsNullOrEmpty(desktopFans)
        && !sessionActive
        && !gameRendering
        && !fullScreenMode;
}
