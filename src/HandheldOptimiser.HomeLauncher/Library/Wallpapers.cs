using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>The pictures that could fill the screen for one game, and which the player has.</summary>
/// <param name="Urls">The candidates, best first.</param>
/// <param name="Chosen">The candidate in use. One past the last is the game's banner, as it was before wallpapers.</param>
internal sealed record WallpaperSet(List<string> Urls, int Chosen);

/// <summary>
/// Full screen wallpapers for installed games, since most banner artwork is about three times as wide as
/// tall: the store's own wide art first (Epic's from the cache its old launcher kept, or else from its
/// catalogue when signed in to Epic here; Microsoft's from its catalogue), then screenshots from Steam's
/// store, matched by id or by the same name. A game with none keeps its banner. Each picture is downloaded
/// once. None of these services needs a key.
/// </summary>
internal static class Wallpapers
{
    private const int MaxScreenshots = 8;

    // Wide enough to fill a 1080p screen without turning soft.
    private const int LeastWidth = 1280;

    // From 16:10, a little of which is cut off, to a little wider than 16:9.
    private const double Narrowest = 1.55;
    private const double Widest = 1.9;

    private static readonly TimeSpan RetryNothingAfter = TimeSpan.FromDays(7);

    private static readonly string EpicCatalogue = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Epic", "EpicGamesLauncher", "Data", "Catalog", "catcache.bin");

    // One lookup or change at a time for each game, as each reads and writes that game's list.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsWallpaper(int width, int height) =>
        width >= LeastWidth && height > 0 && (double)width / height is >= Narrowest and <= Widest;

    /// <summary>What is known without asking anyone: the chosen picture if it is on disk, and whether a lookup is still due.</summary>
    public static (string? Path, bool Due) Cached(Game game)
    {
        if (game.IsApp)
        {
            return (null, false);
        }

        if (Read(game) is not { } set)
        {
            return (null, true);
        }

        if (set.Urls.Count == 0)
        {
            return (null, Stale(ListPath(game)));
        }

        if (set.Chosen >= set.Urls.Count)
        {
            return (null, false);
        }

        var path = PicturePath(game, set.Urls[set.Chosen]);
        return File.Exists(path) ? (path, false) : (null, true);
    }

    /// <summary>
    /// The file holding the game's wallpaper, looking it up and downloading it first if need be, or null when
    /// it has none or the player chose its banner. Call it off the UI thread.
    /// </summary>
    public static Task<string?> FindAsync(Game game) => game.IsApp
        ? Task.FromResult<string?>(null)
        : Gated(game, async () =>
        {
            var set = Read(game);
            if (set is null || set.Urls.Count == 0 && Stale(ListPath(game)))
            {
                set = new WallpaperSet(await LookUpAsync(game), 0);
                await SaveAsync(game, set);
            }

            return (await EnsureAsync(game, set)).Path;
        });

    /// <summary>
    /// Moves the game on to its next wallpaper, and after the last to its banner. Call it off the UI thread.
    /// </summary>
    /// <returns>Where it is now, or null when the game has no wallpapers or they could not be fetched.</returns>
    public static Task<WallpaperSet?> NextAsync(Game game) => Gated(game, async () =>
    {
        var set = Read(game);
        if (set is null || set.Urls.Count == 0)
        {
            set = new WallpaperSet(await LookUpAsync(game), 0);
        }
        else
        {
            set = set with { Chosen = Following(set.Chosen, set.Urls.Count) };
        }

        await SaveAsync(game, set);
        set = (await EnsureAsync(game, set)).Set;
        return set.Urls.Count == 0 ? null : set;
    });

    internal static int Following(int chosen, int count) => chosen >= count ? 0 : chosen + 1;

    /// <summary>Which wallpaper the game is on, for its menu row, or null before it has been looked up.</summary>
    public static string? Describe(Game game) => Read(game) is { } set ? Describe(set) : null;

    internal static string Describe(WallpaperSet set) =>
        set.Urls.Count == 0 ? "None found"
        : set.Chosen >= set.Urls.Count ? "Banner"
        : $"{set.Chosen + 1} of {set.Urls.Count}";

    /// <summary>Drops what was found, as when the player corrects the title the game is looked up by.</summary>
    public static void Forget(Game game)
    {
        foreach (var file in Directory.Exists(Artwork.CacheDir)
            ? Directory.GetFiles(Artwork.CacheDir, Artwork.FileName(game) + ".wall*")
            : [])
        {
            File.Delete(file);
        }
    }

    private static async Task<T?> Gated<T>(Game game, Func<Task<T?>> work)
    {
        var gate = Gates.GetOrAdd(game.Key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or IOException or UnauthorizedAccessException or FormatException)
        {
            // Offline, a service in trouble or a full disk: the banner this time, and ask again next time.
            Program.Log($"The wallpaper for {game.Key} could not be fetched: {ex.Message}");
            return default;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The chosen picture on disk, downloading it if need be. A candidate that is gone, or turns out to be
    /// the wrong shape or too small, is struck off and the next one takes its place.
    /// </summary>
    private static async Task<(string? Path, WallpaperSet Set)> EnsureAsync(Game game, WallpaperSet set)
    {
        while (set.Chosen < set.Urls.Count)
        {
            var url = set.Urls[set.Chosen];
            var path = PicturePath(game, url);
            if (File.Exists(path))
            {
                return (path, set);
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out var address) && Artwork.IsStoreImageHost(address))
            {
                var (bytes, result) = await Artwork.DownloadAsync(address);
                if (result == Artwork.Fetched.TryLater)
                {
                    return (null, set);
                }

                if (bytes is not null && Size(bytes) is var (width, height) && IsWallpaper(width, height))
                {
                    await AtomicFile.WriteAllBytesAsync(path, bytes);
                    return (path, set);
                }
            }

            set.Urls.RemoveAt(set.Chosen);
            await SaveAsync(game, set);
        }

        return (null, set);
    }

    private static (int Width, int Height) Size(byte[] bytes)
    {
        if (!Artwork.IsImage(bytes))
        {
            return (0, 0);
        }

        using var stream = new MemoryStream(bytes, writable: false);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static async Task<List<string>> LookUpAsync(Game game)
    {
        var corrected = Artwork.SearchTitle(game);
        var title = corrected ?? game.Title;
        var shortcut = SteamShortcuts.IsShortcut(game);
        var found = new List<string>();

        // Epic's own art. A game added to Steam or by hand that the player also has on Epic is found by its name.
        if (game.Store == GameStore.Epic || game.Store == GameStore.Other || shortcut)
        {
            found.AddRange(await EpicArtAsync(game.Store == GameStore.Epic ? EpicIds(game.LaunchTarget) : null, title));
        }

        if (game.Store == GameStore.Xbox)
        {
            var family = game.Key[(game.Key.IndexOf(':') + 1)..];
            using var products = await GetJsonAsync("https://displaycatalog.mp.microsoft.com/v7.0/products/lookup"
                + $"?alternateId=PackageFamilyName&value={Uri.EscapeDataString(family)}&market=GB&languages=en-gb&fieldsTemplate=Details");
            found.AddRange(MicrosoftArt(products));
        }

        var appId = game.Store == GameStore.Steam && !shortcut && corrected is null
            ? game.Key[(game.Key.IndexOf(':') + 1)..]
            : null;
        if (appId is null)
        {
            using var search = await GetJsonAsync(
                $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(title)}&l=english&cc=GB");
            appId = SteamMatch(search, title);
        }

        if (appId is not null)
        {
            using var details = await GetJsonAsync($"https://store.steampowered.com/api/appdetails?appids={appId}&l=english");
            found.AddRange(SteamScreenshots(details, appId).Take(MaxScreenshots));
        }

        return found.Distinct().ToList();
    }

    /// <returns>The answer, or null when the service has nothing at that address.</returns>
    private static async Task<JsonDocument?> GetJsonAsync(string url)
    {
        using var response = await HttpClients.Shared.GetAsync(url);
        if (!response.IsSuccessStatusCode && !Artwork.IsTryLater(response.StatusCode))
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>The catalogue's namespace and id in an Epic game's launch address, "apps/namespace:item:app".</summary>
    internal static (string Namespace, string Item)? EpicIds(string launchTarget)
    {
        var from = launchTarget.IndexOf("apps/", StringComparison.Ordinal);
        if (from < 0)
        {
            return null;
        }

        var parts = Uri.UnescapeDataString(launchTarget[(from + 5)..].Split('?')[0]).Split(':');
        return parts.Length == 3 ? (parts[0], parts[1]) : null;
    }

    private static async Task<List<string>> EpicArtAsync((string Namespace, string Item)? ids, string title)
    {
        if (File.Exists(EpicCatalogue))
        {
            var encoded = await File.ReadAllTextAsync(EpicCatalogue);
            using var catalogue = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
            if (EpicArt(catalogue, ids?.Item, title) is { Count: > 0 } kept)
            {
                return kept;
            }
        }

        // The launcher of December 2026 keeps no catalogue the library can read, so Epic is asked.
        ids ??= EpicAccountApi.OwnedGames().Where(g => Plain(g.Title) == Plain(title))
            .Select(g => ((string, string)?)(g.Namespace, g.CatalogItemId)).FirstOrDefault();
        if (ids is not { } id || await EpicAccountApi.CatalogItemAsync(id.Namespace, id.Item) is not { } json)
        {
            return [];
        }

        using var answer = JsonDocument.Parse(json);
        return EpicArt(answer, id.Item, title);
    }

    /// <summary>
    /// The wide art of one entry in Epic's catalogue, found by its id, or without one by its name. The old
    /// launcher kept the entries as a list; Epic's service answers with them named by their ids.
    /// </summary>
    internal static List<string> EpicArt(JsonDocument catalogue, string? itemId, string title)
    {
        var entries = catalogue.RootElement.ValueKind == JsonValueKind.Object
            ? catalogue.RootElement.EnumerateObject().Select(p => p.Value).Where(e => e.ValueKind == JsonValueKind.Object)
            : Items(catalogue.RootElement);
        foreach (var entry in entries)
        {
            var wanted = itemId is not null
                ? Text(entry, "id") == itemId
                : Plain(Text(entry, "title")) == Plain(title);
            if (!wanted || !entry.TryGetProperty("keyImages", out var images))
            {
                continue;
            }

            var art = Items(images)
                .Where(i => Text(i, "type") is "DieselGameBox" or "OfferImageWide" && IsWallpaper(Number(i, "width"), Number(i, "height")))
                .OrderBy(i => Text(i, "type") == "DieselGameBox" ? 0 : 1)
                .Select(i => Text(i, "url"))
                .OfType<string>()
                .ToList();
            if (art.Count > 0)
            {
                return art;
            }
        }

        return [];
    }

    /// <summary>Microsoft's hero art: without a title across it first, then with.</summary>
    internal static List<string> MicrosoftArt(JsonDocument? products)
    {
        if (products is null || !products.RootElement.TryGetProperty("Products", out var list))
        {
            return [];
        }

        return Items(list)
            .SelectMany(p => p.TryGetProperty("LocalizedProperties", out var localised) ? Items(localised) : [])
            .SelectMany(p => p.TryGetProperty("Images", out var images) ? Items(images) : [])
            .Where(i => Text(i, "ImagePurpose") is "SuperHeroArt" or "TitledHeroArt" && IsWallpaper(Number(i, "Width"), Number(i, "Height")))
            .OrderBy(i => Text(i, "ImagePurpose") == "SuperHeroArt" ? 0 : 1)
            .Select(i => Text(i, "Uri"))
            .OfType<string>()
            .Select(u => u.StartsWith("//", StringComparison.Ordinal) ? "https:" + u : u)
            .ToList();
    }

    /// <summary>The Steam app with the same name. Only the same: a near one would put another game's picture up.</summary>
    internal static string? SteamMatch(JsonDocument? search, string title) =>
        search is not null && search.RootElement.TryGetProperty("items", out var items)
            ? Items(items)
                .Where(i => Plain(Text(i, "name")) == Plain(title) && Number(i, "id") > 0)
                .Select(i => Number(i, "id").ToString(System.Globalization.CultureInfo.InvariantCulture))
                .FirstOrDefault()
            : null;

    internal static List<string> SteamScreenshots(JsonDocument? details, string appId) =>
        details is not null && details.RootElement.TryGetProperty(appId, out var app)
        && app.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("screenshots", out var screenshots)
            ? Items(screenshots).Select(s => Text(s, "path_full")).OfType<string>().ToList()
            : [];

    private static string Plain(string? title) =>
        string.Concat((title ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static IEnumerable<JsonElement> Items(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static string ListPath(Game game) => Path.Combine(Artwork.CacheDir, Artwork.FileName(game) + ".walls.json");

    // Named by the address, so a list looked up again never shows an older list's picture.
    private static string PicturePath(Game game, string url) => Path.Combine(Artwork.CacheDir,
        $"{Artwork.FileName(game)}.wall.{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)), 0, 6)}");

    private static bool Stale(string path) => DateTime.UtcNow - File.GetLastWriteTimeUtc(path) >= RetryNothingAfter;

    private static WallpaperSet? Read(Game game)
    {
        try
        {
            var path = ListPath(game);
            return File.Exists(path) && JsonSerializer.Deserialize<WallpaperSet>(File.ReadAllText(path)) is { Urls: not null } set
                ? set with { Chosen = Math.Max(0, set.Chosen) }
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static Task SaveAsync(Game game, WallpaperSet set) =>
        AtomicFile.WriteAllTextAsync(ListPath(game), JsonSerializer.Serialize(set));
}
