using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Lazy on-demand disk cache for achievement icons. Icons are only downloaded when the player opens a game's
/// Achievements browser, decoded at thumbnail size (96 px), and held only on the active list rows.
/// </summary>
internal static class AchievementIcons
{
    private const int DecodeWidth = 96;
    private const long MaxIconBytes = 2 * 1024 * 1024;
    private const int MaxConcurrentDownloads = 4;

    private static readonly SemaphoreSlim DownloadSlots = new(MaxConcurrentDownloads);

    private static string DefaultCacheFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HandheldOptimiser", "achievements", "icons");

    /// <summary>Deterministic cache file path for a game's achievement icon URL.</summary>
    public static string CacheFilePath(string gameKey, string url, string? cacheFolder = null)
    {
        var safeGame = string.Concat(gameKey.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];
        return Path.Combine(cacheFolder ?? DefaultCacheFolder, safeGame, hash + ".img");
    }

    /// <summary>
    /// Loads an achievement icon from a local path, the disk cache, or over HTTPS on demand.
    /// Safe to call from any thread; returns a frozen <see cref="ImageSource"/> or null.
    /// </summary>
    public static async Task<ImageSource?> LoadAsync(string gameKey, string? iconRef, CancellationToken cancel = default, string? cacheFolder = null)
    {
        if (string.IsNullOrWhiteSpace(iconRef) || cancel.IsCancellationRequested)
        {
            return null;
        }

        if (Path.IsPathFullyQualified(iconRef))
        {
            return File.Exists(iconRef) ? GameTile.LoadCover(iconRef, DecodeWidth) : null;
        }

        if (Achievements.SafeIconUrl(iconRef) is not { } url)
        {
            return null;
        }

        var cachePath = CacheFilePath(gameKey, url, cacheFolder);
        if (File.Exists(cachePath))
        {
            if (GameTile.LoadCover(cachePath, DecodeWidth) is { } cached)
            {
                return cached;
            }

            try { File.Delete(cachePath); } catch { }
        }

        try
        {
            await DownloadSlots.WaitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (cancel.IsCancellationRequested)
            {
                return null;
            }

            if (File.Exists(cachePath) && GameTile.LoadCover(cachePath, DecodeWidth) is { } raceCached)
            {
                return raceCached;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await HttpClients.Shared.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await HttpClients.ReadCappedAsync(response.Content, MaxIconBytes, cancel);
            if (bytes is not { Length: > 0 })
            {
                return null;
            }

            var folder = Path.GetDirectoryName(cachePath)!;
            Directory.CreateDirectory(folder);
            var temp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, cancel);
                File.Move(temp, cachePath, overwrite: true);
            }
            catch
            {
                try { File.Delete(temp); } catch { }
                throw;
            }

            return GameTile.LoadCover(cachePath, DecodeWidth);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
            or IOException or UnauthorizedAccessException or UriFormatException)
        {
            return null;
        }
        finally
        {
            DownloadSlots.Release();
        }
    }
}
