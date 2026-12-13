using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Handing an install to the Epic Games Launcher so that it takes. Left running since the device started,
/// the launcher finds a game it has never looked up "not owned" in its own cache, fails with an alert that
/// has no message (AI-NE), and then ignores the link for that game until it is exited, saying it "is already
/// being processed". All the player sees is the launcher's home page, or nothing. Seen three times on this
/// Ally on 2026-11-15; exiting the launcher and pressing again worked each time, so that is what is done
/// here, as the user asked: the launcher is closed first and the link starts it afresh. Downloads it had
/// under way carry on once it is back. The launcher's own log is the only place it says how the link went.
/// The launcher that came out in December 2026 looks a game it does not know up by itself, so it is left
/// running; it still only says in its log how the link went, in a new file each time it starts.
/// </summary>
internal static class EpicLauncherLog
{
    // How the new launcher's log names what came of a link. It looks a game up again for up to 15 seconds
    // before it gives up on it as unresolved. That name and the install dialog's were seen on 2026-12-13; the
    // others are names in the launcher's exe.
    private static readonly string[] NewRefusals =
    [
        "DeepLink.AppNameUnresolved", "DeepLink.UnresolvedAfterRefresh", "DeepLink.ActionRefused", "DeepLink.ActionFailed",
        "DeepLink.ActivationRejected", "DeepLink.InstallTargetUnresolved",
    ];

    private static readonly string[] NewAcceptances =
        ["DeepLink.InstallDialogRequested", "DeepLink.InstallResumedPaused", "DeepLink.InstallLinkOpenedStorePage"];

    private static readonly string OldLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EpicGamesLauncher", "Saved", "Logs", "EpicGamesLauncher.log");

    private static readonly string NewLogDir = Path.Combine(EpicLibrary.NewLauncherDir, "logs");

    private static bool IsNewLauncher => Directory.Exists(NewLogDir);

    /// <summary>The log the launcher is writing, or wrote last. The new launcher's names sort by time.</summary>
    private static string LogPath() => IsNewLauncher
        ? Directory.GetFiles(NewLogDir, "EpicGamesLauncher_*.log").Max(StringComparer.Ordinal) ?? string.Empty
        : OldLogPath;

    /// <summary>Which log the launcher has now and how long it is, to read only what it writes after a link is sent.</summary>
    private static (string Path, long Length) Position()
    {
        try
        {
            var path = LogPath();
            return (path, File.Exists(path) ? new FileInfo(path).Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (string.Empty, 0);
        }
    }

    /// <summary>Whether what the launcher wrote says it refused an install link.</summary>
    internal static bool Refused(string written) =>
        written.Contains("Reporting Alert code: AI-NE", StringComparison.Ordinal)
        || written.Contains("is already being processed by FAppInstallUriHandler", StringComparison.Ordinal)
        || NewRefusals.Any(name => written.Contains($"category={name}", StringComparison.Ordinal));

    /// <summary>Whether what the launcher wrote says it took an install link and is showing its install page.</summary>
    internal static bool Accepted(string written) =>
        !Refused(written) && (written.Contains("AppInstallUriHandler: Dispatching install", StringComparison.Ordinal)
            || written.Contains("kind=\"install_dialog\" category=DeepLink.Activated", StringComparison.Ordinal)
            || NewAcceptances.Any(name => written.Contains($"category={name}", StringComparison.Ordinal)));

    /// <summary>
    /// Opens the launcher's install page for a game, closing an old launcher first so that it starts afresh, and
    /// once more if it still refuses. Tells the player when it would not, as the library comes back in front.
    /// </summary>
    /// <param name="restart">False while a game is being played, which a launcher closed under it could disturb.</param>
    public static async Task InstallAsync(Game game, NoticePresenter notices, bool restart)
    {
        restart = restart && !IsNewLauncher;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (restart && await Task.Run(Exit))
            {
                Program.Log("Closed the Epic launcher so that it takes the install link afresh");
            }

            var from = Position();
            if (GameCatalog.Launch(game) is { } problem)
            {
                notices.ShowWhenInFront(problem);
                return;
            }

            if (!await RefusedAsync(from))
            {
                return;
            }

            Program.Log($"The Epic launcher refused the install link for {game.Key}");
            if (!restart)
            {
                break;
            }
        }

        notices.ShowWhenInFront(IsNewLauncher
            ? $"The Epic launcher would not open {game.Title}'s install page. Look for it in the launcher's own library."
            : $"The Epic launcher would not open {game.Title}'s install page. Exit the launcher from the system tray, then try again.");
    }

    /// <summary>Closes the launcher. True when it was running.</summary>
    private static bool Exit()
    {
        var processes = Process.GetProcessesByName("EpicGamesLauncher");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    Program.Log($"Could not close the Epic launcher: {ex.Message}");
                }
            }

            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// Follows the launcher's log after a link was sent, for as long as a launcher starting from nothing
    /// takes to get to it. True when the launcher refused the link; false when it took it, or said nothing.
    /// </summary>
    private static async Task<bool> RefusedAsync((string Path, long Length) from)
    {
        var accepted = 0;
        for (var look = 0; look < 75; look++)
        {
            await Task.Delay(1000);
            var written = await Task.Run(() => ReadFrom(from));
            if (Refused(written))
            {
                return true;
            }

            // The refusal follows the dispatch at once, so a dispatch still standing a few looks later took.
            if (Accepted(written) && ++accepted >= 3)
            {
                return false;
            }
        }

        return false;
    }

    private static string ReadFrom((string Path, long Length) from)
    {
        try
        {
            var path = LogPath();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Another log, or one shorter than it was, is a new one, started as the launcher did.
            stream.Position = path == from.Path && stream.Length >= from.Length ? from.Length : 0;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return string.Empty;
        }
    }
}
