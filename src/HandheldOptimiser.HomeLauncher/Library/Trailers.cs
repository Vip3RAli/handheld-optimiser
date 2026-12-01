using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Fetches and caches short, muted 720p H.264 game trailer clips from Steam's public store API
/// for the library's Game trailer background mode.
/// </summary>
internal static class Trailers
{
    internal const long MaxClipBytes = 10 * 1024 * 1024;
    internal const int MaxHlsSegments = 8;
    private const long MaxPlaylistBytes = 256 * 1024;
    private static readonly TimeSpan NotFoundMaxAge = TimeSpan.FromDays(7);
    private static readonly InFlight<string?> InFlight = new();

    private static readonly Regex BandwidthRegex = new(@"BANDWIDTH=(\d+)", RegexOptions.Compiled);
    private static readonly Regex ResolutionRegex = new(@"RESOLUTION=(\d+)x(\d+)", RegexOptions.Compiled);
    private static readonly Regex MapUriRegex = new(@"#EXT-X-MAP:[^\r\n]*URI=""([^""]+)""", RegexOptions.Compiled);

    internal sealed record MovieSource(string Url, bool IsHls);

    private static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HandheldOptimiser",
        "trailers");

    /// <summary>Returns the cached local .mp4 path if already downloaded, or null.</summary>
    public static string? FindCached(Game game)
    {
        var key = CacheKey(game);
        if (key is null)
        {
            return null;
        }

        var path = ClipPath(key);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                return path;
            }
        }
        catch (IOException)
        {
        }

        return null;
    }

    /// <summary>
    /// Returns a local .mp4 trailer path for <paramref name="game"/>, fetching and caching it from
    /// Steam or Xbox Display Catalog if needed, or null if no trailer is available.
    /// </summary>
    public static Task<string?> FindAsync(Game game, CancellationToken ct = default, Action<double?>? onProgress = null)
    {
        var key = CacheKey(game);
        if (key is null)
        {
            return Task.FromResult<string?>(null);
        }

        var cached = FindCached(game);
        if (cached is not null)
        {
            return Task.FromResult<string?>(cached);
        }

        if (IsMarkedNotFound(key))
        {
            return Task.FromResult<string?>(null);
        }

        return InFlight.RunAsync(key, () => FetchAsync(game, key, ct, onProgress));
    }

    /// <summary>Drops any cached trailer or negative lookup marker for <paramref name="game"/>.</summary>
    public static void Forget(Game game)
    {
        var key = CacheKey(game);
        if (key is null)
        {
            return;
        }

        DeleteQuietly(ClipPath(key));
        DeleteQuietly(NotFoundPath(key));
        DeleteQuietly(LegacyNotFoundPath(key));
    }

    internal static string? EffectiveTitle(Game game)
    {
        var overrideTitle = Artwork.SearchTitle(game);
        if (!string.IsNullOrWhiteSpace(overrideTitle))
        {
            return overrideTitle.Trim();
        }

        return string.IsNullOrWhiteSpace(game.Title) ? null : game.Title.Trim();
    }

    internal static string? CacheKey(Game game)
    {
        if (game.IsApp)
        {
            return null;
        }

        if (SteamAppId(game) is { } appId)
        {
            return "steam_" + SanitizeKey(appId);
        }

        if (!string.IsNullOrWhiteSpace(game.Key))
        {
            var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(game.Key.Trim())))[..16];
            return "game_" + keyHash;
        }

        var title = EffectiveTitle(game);
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title.ToLowerInvariant())))[..16];
        return "title_" + hash;
    }

    private static string? SteamAppId(Game game)
    {
        if (game.Store != GameStore.Steam
            || SteamShortcuts.IsShortcut(game)
            || !game.Key.StartsWith("steam:", StringComparison.Ordinal))
        {
            return null;
        }

        var raw = game.Key[6..];
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0
            ? raw
            : null;
    }

    internal static bool IsTrustedVideoHost(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".akamaihd.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamcontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".xboxservices.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static MovieSource? ParseMovieSource(string json, string appId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(appId, out var entry)
                || !entry.TryGetProperty("success", out var success)
                || success.ValueKind != JsonValueKind.True)
            {
                return null;
            }

            if (!entry.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("movies", out var movies)
                || movies.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            JsonElement? fallback = null;
            foreach (var movie in movies.EnumerateArray())
            {
                if (movie.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                fallback ??= movie;
                if (movie.TryGetProperty("highlight", out var highlight) && highlight.ValueKind == JsonValueKind.True)
                {
                    var source = ExtractSource(movie);
                    if (source is not null)
                    {
                        return source;
                    }
                }
            }

            return fallback is { } first ? ExtractSource(first) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static Uri? ParseHlsVideoVariant(string masterPlaylist, Uri baseUri)
    {
        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Uri? best720 = null;
        long best720Bandwidth = -1;
        Uri? fallback = null;
        long fallbackBandwidth = long.MaxValue;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                continue;
            }

            string? nextUriLine = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                var candidate = lines[j].Trim();
                if (candidate.Length == 0 || candidate.StartsWith('#'))
                {
                    continue;
                }

                nextUriLine = candidate;
                break;
            }

            if (nextUriLine is null || !Uri.TryCreate(baseUri, nextUriLine, out var resolved) || !IsTrustedVideoHost(resolved))
            {
                continue;
            }

            long bandwidth = 0;
            var bwMatch = BandwidthRegex.Match(line);
            if (bwMatch.Success)
            {
                long.TryParse(bwMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out bandwidth);
            }

            var height = 0;
            var resMatch = ResolutionRegex.Match(line);
            if (resMatch.Success)
            {
                int.TryParse(resMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
            }

            if (height is > 0 and <= 720 && bandwidth >= best720Bandwidth)
            {
                best720 = resolved;
                best720Bandwidth = bandwidth;
            }

            if (bandwidth < fallbackBandwidth)
            {
                fallback = resolved;
                fallbackBandwidth = bandwidth;
            }
        }

        return best720 ?? fallback;
    }

    internal static IReadOnlyList<Uri> ParseHlsSegments(string mediaPlaylist, Uri baseUri, int maxChunks = MaxHlsSegments)
    {
        var uris = new List<Uri>();
        var mapMatch = MapUriRegex.Match(mediaPlaylist);
        if (mapMatch.Success && Uri.TryCreate(baseUri, mapMatch.Groups[1].Value, out var initUri) && IsTrustedVideoHost(initUri))
        {
            uris.Add(initUri);
        }

        var chunksAdded = 0;
        var lines = mediaPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!Uri.TryCreate(baseUri, line, out var segUri) || !IsTrustedVideoHost(segUri))
            {
                continue;
            }

            uris.Add(segUri);
            chunksAdded++;
            if (chunksAdded >= maxChunks)
            {
                break;
            }
        }

        return uris;
    }

    internal static bool IsMp4Container(ReadOnlySpan<byte> bytes)
    {
        return bytes.Length >= 12
            && bytes[4] == (byte)'f'
            && bytes[5] == (byte)'t'
            && bytes[6] == (byte)'y'
            && bytes[7] == (byte)'p';
    }

    private static MovieSource? ExtractSource(JsonElement movie)
    {
        if (movie.TryGetProperty("mp4", out var mp4) && mp4.ValueKind == JsonValueKind.Object)
        {
            foreach (var quality in new[] { "480", "max" })
            {
                if (mp4.TryGetProperty(quality, out var urlEl)
                    && urlEl.ValueKind == JsonValueKind.String
                    && urlEl.GetString() is { } url
                    && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && IsTrustedVideoHost(uri))
                {
                    return new MovieSource(url, IsHls: false);
                }
            }
        }

        if (movie.TryGetProperty("hls_h264", out var hlsEl)
            && hlsEl.ValueKind == JsonValueKind.String
            && hlsEl.GetString() is { } hlsUrl
            && Uri.TryCreate(hlsUrl, UriKind.Absolute, out var hlsUri)
            && IsTrustedVideoHost(hlsUri))
        {
            return new MovieSource(hlsUrl, IsHls: true);
        }

        return null;
    }

    private static async Task<string?> FetchAsync(Game game, string key, CancellationToken ct, Action<double?>? onProgress)
    {
        try
        {
            onProgress?.Invoke(null);
            var (source, steamDefinitiveMiss) = await TryFindSteamSourceAsync(game, ct).ConfigureAwait(false);
            var xboxDefinitiveMiss = false;

            if (source is null)
            {
                (source, xboxDefinitiveMiss) = await TryFindXboxCatalogSourceAsync(game, ct).ConfigureAwait(false);
            }

            if (source is null)
            {
                if (steamDefinitiveMiss && xboxDefinitiveMiss)
                {
                    MarkNotFound(key);
                }

                return null;
            }

            var bytes = source.IsHls
                ? await DownloadHlsClipAsync(new Uri(source.Url), ct, onProgress).ConfigureAwait(false)
                : await DownloadDirectClipAsync(new Uri(source.Url), ct, onProgress).ConfigureAwait(false);

            if (bytes is null || !IsMp4Container(bytes))
            {
                return null;
            }

            var path = ClipPath(key);
            await AtomicFile.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            DeleteQuietly(NotFoundPath(key));
            DeleteQuietly(LegacyNotFoundPath(key));
            return path;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            Program.Log($"Trailers: fetch failed for {game.Title}: {ex.Message}");
            return null;
        }
    }

    private static async Task<(MovieSource? Source, bool DefinitiveMiss)> TryFindSteamSourceAsync(Game game, CancellationToken ct)
    {
        var appId = SteamAppId(game);
        if (appId is null)
        {
            var title = EffectiveTitle(game);
            if (string.IsNullOrWhiteSpace(title))
            {
                return (null, true);
            }

            var searchUrl = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(title)}&l=english&cc=us";
            using var response = await HttpClients.Shared.GetAsync(searchUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, false);
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            appId = StoreDetails.ParseSearch(json, title);
            if (appId is null)
            {
                return (null, true);
            }
        }

        var detailsUrl = $"https://store.steampowered.com/api/appdetails?appids={Uri.EscapeDataString(appId)}&l=english&filters=movies";
        using var detailsResponse = await HttpClients.Shared.GetAsync(detailsUrl, ct).ConfigureAwait(false);
        if (!detailsResponse.IsSuccessStatusCode)
        {
            return (null, false);
        }

        var detailsJson = await detailsResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var source = ParseMovieSource(detailsJson, appId);
        return (source, source is null);
    }

    private static async Task<(MovieSource? Source, bool DefinitiveMiss)> TryFindXboxCatalogSourceAsync(Game game, CancellationToken ct)
    {
        var title = EffectiveTitle(game);
        if (string.IsNullOrWhiteSpace(title))
        {
            return (null, true);
        }

        var url = $"https://displaycatalog.mp.microsoft.com/v7.0/productFamilies/Games/products?query={Uri.EscapeDataString(title)}&market=US&languages=en-US&fieldsTemplate=Details";
        using var response = await HttpClients.Shared.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, false);
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var source = ParseXboxCatalogMovieSource(json, title);
        return (source, source is null);
    }

    internal static MovieSource? ParseXboxCatalogMovieSource(string json, string title)
    {
        var wanted = ComparableTitle(title);
        if (wanted.Length == 0)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("Products", out var products)
                || products.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            MovieSource? suffixMatch = null;
            foreach (var product in products.EnumerateArray())
            {
                if (product.ValueKind != JsonValueKind.Object
                    || !product.TryGetProperty("LocalizedProperties", out var locs)
                    || locs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var loc in locs.EnumerateArray())
                {
                    if (loc.ValueKind != JsonValueKind.Object
                        || !loc.TryGetProperty("ProductTitle", out var titleEl)
                        || titleEl.ValueKind != JsonValueKind.String
                        || titleEl.GetString() is not { } productTitle)
                    {
                        continue;
                    }

                    var candidateTitle = ComparableTitle(productTitle);
                    var exact = candidateTitle == wanted;
                    var stripped = !exact && StripStoreSuffix(candidateTitle) == wanted;
                    if (!exact && !stripped)
                    {
                        continue;
                    }

                    var source = ExtractXboxVideoSource(loc);
                    if (source is null)
                    {
                        continue;
                    }

                    if (exact)
                    {
                        return source;
                    }

                    suffixMatch ??= source;
                }
            }

            return suffixMatch;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MovieSource? ExtractXboxVideoSource(JsonElement localizedProperty)
    {
        if (!localizedProperty.TryGetProperty("CMSVideos", out var videos) || videos.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        MovieSource? fallback = null;
        foreach (var video in videos.EnumerateArray())
        {
            if (video.ValueKind != JsonValueKind.Object
                || !video.TryGetProperty("HLS", out var hlsEl)
                || hlsEl.ValueKind != JsonValueKind.String
                || hlsEl.GetString() is not { } hlsUrl
                || !Uri.TryCreate(hlsUrl, UriKind.Absolute, out var hlsUri)
                || !IsTrustedVideoHost(hlsUri))
            {
                continue;
            }

            var candidate = new MovieSource(hlsUrl, IsHls: true);
            if (video.TryGetProperty("VideoPurpose", out var purposeEl)
                && purposeEl.ValueKind == JsonValueKind.String
                && string.Equals(purposeEl.GetString(), "HeroTrailer", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            fallback ??= candidate;
        }

        return fallback;
    }

    private static string ComparableTitle(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastSpace = true;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastSpace = false;
            }
            else if (!lastSpace && sb.Length > 0)
            {
                sb.Append(' ');
                lastSpace = true;
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string StripStoreSuffix(string comparable)
    {
        string[] suffixes =
        [
            " game of the year edition",
            " digital deluxe edition",
            " standard edition",
            " deluxe edition",
            " deluxe upgrade",
            " ultimate edition",
            " complete edition",
            " definitive edition",
            " launch edition",
            " gold edition",
            " goty edition",
            " xbox series x s",
            " xbox one",
            " for windows",
            " for pc",
            " remastered",
            " windows",
            " xbox",
            " pc"
        ];

        var current = comparable;
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (current.EndsWith(suffix, StringComparison.Ordinal))
                {
                    current = current[..^suffix.Length].TrimEnd();
                    changed = true;
                    break;
                }
            }
        }

        return current;
    }

    internal static double ComputeHlsProgress(
        int segmentIndex,
        int segmentCount,
        long segmentBytesRead,
        long? segmentTotalBytes,
        long totalBytesRead,
        long maxClipBytes)
    {
        if (segmentCount <= 0 || maxClipBytes <= 0)
        {
            return 0;
        }

        var segFrac = segmentTotalBytes is > 0
            ? Math.Clamp((double)segmentBytesRead / segmentTotalBytes.Value, 0.0, 1.0)
            : 0.0;
        var bySegment = (segmentIndex + segFrac) / segmentCount;
        var byBytes = (double)totalBytesRead / maxClipBytes;
        return Math.Clamp(Math.Max(bySegment, byBytes), 0.0, 1.0);
    }

    private static async Task<byte[]?> DownloadDirectClipAsync(Uri uri, CancellationToken ct, Action<double?>? onProgress)
    {
        if (!IsTrustedVideoHost(uri))
        {
            return null;
        }

        using var response = await HttpClients.Shared.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var contentLength = response.Content.Headers.ContentLength;
        var expectedTotal = contentLength is > 0 ? Math.Min(contentLength.Value, MaxClipBytes) : (long?)null;
        return await ReadStreamWithProgressAsync(response.Content, MaxClipBytes, ct, (read, _) =>
        {
            if (expectedTotal is > 0)
            {
                onProgress?.Invoke(Math.Clamp((double)read / expectedTotal.Value, 0.0, 1.0));
            }
            else
            {
                onProgress?.Invoke(null);
            }
        }).ConfigureAwait(false);
    }

    private static async Task<byte[]?> DownloadHlsClipAsync(Uri masterUri, CancellationToken ct, Action<double?>? onProgress)
    {
        if (!IsTrustedVideoHost(masterUri))
        {
            return null;
        }

        var masterText = await FetchTextAsync(masterUri, ct).ConfigureAwait(false);
        if (masterText is null)
        {
            return null;
        }

        var variantUri = ParseHlsVideoVariant(masterText, masterUri);
        if (variantUri is null)
        {
            return null;
        }

        var variantText = await FetchTextAsync(variantUri, ct).ConfigureAwait(false);
        if (variantText is null)
        {
            return null;
        }

        var segments = ParseHlsSegments(variantText, variantUri, MaxHlsSegments);
        if (segments.Count < 2)
        {
            return null;
        }

        onProgress?.Invoke(0.0);
        using var buffer = new MemoryStream();
        var bestProgress = 0.0;
        for (var i = 0; i < segments.Count; i++)
        {
            var segUri = segments[i];
            ct.ThrowIfCancellationRequested();
            using var response = await HttpClients.Shared.GetAsync(segUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return buffer.Length > 0 && i > 0 ? buffer.ToArray() : null;
            }

            var remaining = MaxClipBytes - buffer.Length;
            if (remaining <= 0)
            {
                break;
            }

            var priorBytes = buffer.Length;
            var segIndex = i;
            var chunk = await ReadStreamWithProgressAsync(response.Content, remaining, ct, (segRead, segTotal) =>
            {
                var p = ComputeHlsProgress(segIndex, segments.Count, segRead, segTotal, priorBytes + segRead, MaxClipBytes);
                if (p > bestProgress)
                {
                    bestProgress = p;
                    onProgress?.Invoke(bestProgress);
                }
            }).ConfigureAwait(false);

            if (chunk is null || chunk.Length == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, chunk.Length);
        }

        onProgress?.Invoke(1.0);
        return buffer.Length > 0 ? buffer.ToArray() : null;
    }

    private static async Task<byte[]?> ReadStreamWithProgressAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken ct,
        Action<long, long?> onChunk)
    {
        var totalLength = content.Headers.ContentLength;
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[32 * 1024];
        while (ms.Length < maxBytes)
        {
            var toRead = (int)Math.Min(buf.Length, maxBytes - ms.Length);
            var n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
            onChunk(ms.Length, totalLength);
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static async Task<string?> FetchTextAsync(Uri uri, CancellationToken ct)
    {
        if (!IsTrustedVideoHost(uri))
        {
            return null;
        }

        using var response = await HttpClients.Shared.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var bytes = await HttpClients.ReadCappedAsync(response.Content, MaxPlaylistBytes, ct).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    private static string ClipPath(string key) => Path.Combine(CacheDir, key + ".mp4");

    private static string NotFoundPath(string key) => Path.Combine(CacheDir, key + ".v2.none");

    private static string LegacyNotFoundPath(string key) => Path.Combine(CacheDir, key + ".none");

    private static bool IsMarkedNotFound(string key)
    {
        var path = NotFoundPath(key);
        try
        {
            return File.Exists(path) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)) < NotFoundMaxAge;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void MarkNotFound(string key)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(NotFoundPath(key), string.Empty);
        }
        catch (IOException)
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string SanitizeKey(string raw)
    {
        var chars = raw.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '-' && chars[i] != '_')
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }
}
