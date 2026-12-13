using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Reads installed games from the Epic Games Launcher's own files. The launcher that came out in December
/// 2026 keeps one list of its installs with the user's data, and took away the manifests the one before it
/// kept for every user; both are read. Most Epic games need the launcher for sign-in, so they are started
/// through its URI with silent=true, which keeps the launcher minimised.
/// </summary>
internal static class EpicLibrary
{
    private static readonly string ManifestDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Epic", "EpicGamesLauncher", "Data", "Manifests");

    /// <summary>Where the new launcher keeps its data.</summary>
    internal static readonly string NewLauncherDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.epicgames.eglv2");

    private static readonly string InstallationsPath = Path.Combine(NewLauncherDir, "installations.jsonl");

    // Each game the new launcher installed has an entry here, named after its app name. Its list of
    // installs has no titles.
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EpicGames-";

    public static IEnumerable<Game> Scan() => ScanInstallations().Concat(ScanManifests());

    private static List<Game> ScanInstallations()
    {
        try
        {
            if (!File.Exists(InstallationsPath))
            {
                return [];
            }

            // The launcher adds to the file while it runs.
            using var stream = new FileStream(InstallationsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var owned = StoreSessions.Get(GameStore.Epic) is { } session
                ? EpicAccountApi.ReadOwned(EpicAccountApi.OwnedPath(session.AccountId))
                : [];
            return ParseInstallations(reader.ReadToEnd(), owned, UninstallTitle, File.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? UninstallTitle(string appName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey + appName);
            return key?.GetValue("DisplayName") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The games in the new launcher's list of installs: a JSON object on each line, where a later line about
    /// an install replaces the earlier ones, and one marked deleted takes it away.
    /// </summary>
    /// <param name="owned">The account's list, which says what is a game, or nothing when not signed in here.</param>
    /// <param name="titleOf">The title Windows lists an app name under, if it does.</param>
    internal static List<Game> ParseInstallations(
        string text, IReadOnlyList<EpicOwnedGame> owned, Func<string, string?> titleOf, Func<string, bool> exeExists)
    {
        var installs = new Dictionary<string, Game?>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);

                // The first line is about the file itself, and has no id.
                if (doc.RootElement.ValueKind == JsonValueKind.Object && Str(doc.RootElement, "installationId") is { } id)
                {
                    installs[id] = ReadInstallation(doc.RootElement, owned, titleOf, exeExists);
                }
            }
            catch (JsonException)
            {
                // A line the launcher was halfway through writing; the next scan reads it again.
            }
        }

        return installs.Values.OfType<Game>().ToList();
    }

    private static Game? ReadInstallation(
        JsonElement root, IReadOnlyList<EpicOwnedGame> owned, Func<string, string?> titleOf, Func<string, bool> exeExists)
    {
        // Add-ons have no exe, and Unreal Engine is listed beside the games under a namespace of its own.
        if ((root.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
            || Str(root, "artifactId") is not { } appName || Str(root, "namespace") is not { } ns || ns == "ue"
            || Str(root, "itemId") is not { } itemId || Str(root, "dir") is not { } folder
            || Str(root, "launchExecutable") is not { } exe)
        {
            return null;
        }

        var entry = owned.FirstOrDefault(g => g.AppName == appName);
        var exePath = Path.GetFullPath(Path.Combine(folder, exe));
        var complete = root.TryGetProperty("complete", out var done) && done.ValueKind == JsonValueKind.True;

        // An install that is not complete may be a game being updated, whose exe is there, or a new download.
        if (entry is { IsGame: false } || (!complete && !exeExists(exePath)))
        {
            return null;
        }

        var title = titleOf(appName) is { Length: > 0 } listed ? listed
            : entry?.Title ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return AsGame(appName, title, ns, itemId, folder, exePath);
    }

    private static Game AsGame(string appName, string title, string ns, string itemId, string? folder, string? exePath) => new(
        Key: $"epic:{appName}",
        Title: title,
        Store: GameStore.Epic,
        CoverPath: null,
        IconPath: exePath,
        LaunchTarget: $"com.epicgames.launcher://apps/{Uri.EscapeDataString($"{ns}:{itemId}:{appName}")}?action=launch&silent=true",
        InstallDirectory: folder,
        ExecutablePath: exePath);

    private static IEnumerable<Game> ScanManifests()
    {
        string[] manifests;
        try
        {
            manifests = Directory.GetFiles(ManifestDir, "*.item");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var path in manifests)
        {
            var game = ReadManifest(path);
            if (game is not null)
            {
                yield return game;
            }
        }
    }

    private static Game? ReadManifest(string path)
    {
        try
        {
            return ParseManifest(File.ReadAllText(path), File.Exists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static Game? ParseManifest(string json, Func<string, bool>? exeExists = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var appName = Str(root, "AppName");
            var title = Str(root, "DisplayName");
            var ns = Str(root, "CatalogNamespace");
            var itemId = Str(root, "CatalogItemId");
            var mainGame = Str(root, "MainGameAppName");

            var isGame = root.TryGetProperty("AppCategories", out var cats)
                && cats.ValueKind == JsonValueKind.Array
                && cats.EnumerateArray().Any(c => c.GetString() == "games");
            var incomplete = root.TryGetProperty("bIsIncompleteInstall", out var inc) && inc.ValueKind == JsonValueKind.True;

            // DLC manifests point MainGameAppName at the base game.
            var isDlc = !string.IsNullOrEmpty(mainGame) && !string.Equals(mainGame, appName, StringComparison.OrdinalIgnoreCase);

            if (appName is null || title is null || ns is null || itemId is null || !isGame || isDlc)
            {
                return null;
            }

            var installDir = Str(root, "InstallLocation");
            var exe = Str(root, "LaunchExecutable");
            var exePath = installDir is not null && exe is not null ? Path.Combine(installDir, exe) : null;

            // Epic sets bIsIncompleteInstall while updating an installed game too, keeping CompleteVersion
            // (and the game's exe) until the patch finishes; a brand-new download has neither.
            if (incomplete && Str(root, "CompleteVersion") is null && (exePath is null || !(exeExists ?? File.Exists)(exePath)))
            {
                return null;
            }

            return AsGame(appName, title, ns, itemId, installDir, exePath);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
