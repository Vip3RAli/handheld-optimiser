using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>One achievement for a game, unlocked or locked.</summary>
internal sealed record AchievementItem(
    string Id,
    string Name,
    string? Description,
    bool Unlocked,
    DateTimeOffset? UnlockedAt = null,
    string? IconUrl = null,
    string? LockedIconUrl = null,
    int? Gamerscore = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DisplayIconUrl => Unlocked ? (IconUrl ?? LockedIconUrl) : (LockedIconUrl ?? IconUrl);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesUnlockedIconWhileLocked => !Unlocked && LockedIconUrl is null && IconUrl is not null;
}

/// <summary>The achievements found or synced for one game.</summary>
internal sealed record GameAchievements(
    string GameKey,
    int Unlocked,
    int Total,
    IReadOnlyList<AchievementItem> Items,
    DateTimeOffset SyncedAt)
{
    public int Percentage => Total > 0 ? (int)Math.Round(Unlocked * 100.0 / Total) : 0;

    public string Describe() => Total > 0 ? $"{Unlocked} / {Total} ({Percentage}%)" : "None";
}

/// <summary>
/// Syncs and reads achievements for Steam games (the account signed in inside the library, the Web API
/// key, or Steam's own stats files), GOG games (GOG
/// Galaxy's database) and games with an achievements.json in their folder. Synced achievements are kept
/// in <c>%LOCALAPPDATA%\HandheldOptimiser\achievements</c> so the library shows them at once.
/// </summary>
internal static class Achievements
{
    private static readonly HttpClient Http = HttpClients.Create(TimeSpan.FromSeconds(10));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static string CacheFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HandheldOptimiser", "achievements");

    private static readonly ConcurrentDictionary<string, GameAchievements?> MemoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearCache() => MemoryCache.Clear();

    /// <summary>
    /// The achievements last synced for a game, or null. Only the small cached file is read: the menus and the
    /// Continue card ask on the window's thread, and store files are read when a sync runs, off it.
    /// </summary>
    public static GameAchievements? For(Game game) =>
        MemoryCache.GetOrAdd(game.Key, key => ReadCache(key)) is { Total: > 0 } cached ? cached : null;

    /// <summary>Syncs achievements for one game from its store or local database and updates the cache.</summary>
    public static async Task<GameAchievements?> SyncGameAsync(Game game)
    {
        if (game.Store == GameStore.Steam && SteamAppId(game) is { } appId)
        {
            // Signed in inside the library: the account's own sign-in, with unlock times, and no key needed.
            // The key asks the same of Steam, so it is only tried when not signed in. It also earns a 400 for
            // a game with no achievements, which Tiny Glade showed on 2026-11-14.
            var session = await SteamAccountApi.FreshAsync();
            if (session is not null
                && await SteamAccountApi.AchievementsAsync(session, game.Key, appId) is { Total: > 0 } signedIn)
            {
                WriteCache(signedIn);
                return signedIn;
            }

            var apiKey = LibrarySettings.SteamKey;
            var steamId = StoreAccounts.Read(GameStore.Steam).UserId ?? FirstSteamId64();
            if (session is null && !string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(steamId))
            {
                var remote = await FetchSteamAchievementsAsync(game.Key, appId, steamId, apiKey);
                if (remote is { Total: > 0 })
                {
                    WriteCache(remote);
                    return remote;
                }
            }
        }

        // GOG signed in inside the library: the game's own achievements service, with unlock times. GOG
        // Galaxy's database, read below, covers the rest.
        if (game.Store == GameStore.Gog && game.Key.StartsWith("gog:", StringComparison.Ordinal)
            && await GogAccountApi.FreshAsync() is { } gog
            && await GogAccountApi.AchievementsAsync(gog, game.Key, game.Key[4..]) is { Total: > 0 } fromGog)
        {
            WriteCache(fromGog);
            return fromGog;
        }

        // Xbox signed in inside the library: Xbox Live's achievements, with unlock times, for a game the
        // account has played. The game's id for Xbox Live comes from the played list.
        if (game.Store == GameStore.Xbox && game.Key.StartsWith("xbox:", StringComparison.Ordinal)
            && XboxAccountApi.Find(game.Key[5..]) is { } played
            && await XboxAccountApi.FreshAsync() is { } xbox
            && await XboxAccountApi.AchievementsAsync(xbox, game.Key, played.TitleId) is { Total: > 0 } fromXbox)
        {
            WriteCache(fromXbox);
            return fromXbox;
        }

        var local = await Task.Run(() => ReadLocal(game));
        if (local is { Total: > 0 })
        {
            WriteCache(local);
            return local;
        }

        return ReadCache(game.Key);
    }

    /// <summary>How long after a sync of every game the library syncs them all again by itself, which the user asked for on 2026-11-16.</summary>
    public static readonly TimeSpan SyncAllAfter = TimeSpan.FromDays(1);

    /// <summary>
    /// Whether the daily sync of every game is due: never synced, a day or more ago, or a time in the future,
    /// which a clock put right since would leave waiting.
    /// </summary>
    public static bool SyncAllDue(DateTimeOffset? last, DateTimeOffset now) =>
        last is not { } at || at > now || now - at >= SyncAllAfter;

    /// <summary>Syncs achievements for all installed games in the library.</summary>
    /// <returns>How many games had achievements, and the total unlocked across them.</returns>
    public static async Task<(int Games, int Unlocked)> SyncAllAsync(IEnumerable<Game> games)
    {
        var count = 0;
        var unlocked = 0;

        foreach (var game in games.Where(g => g.Installed && !g.IsApp))
        {
            var synced = await SyncGameAsync(game);
            if (synced is { Total: > 0 })
            {
                count++;
                unlocked += synced.Unlocked;
            }
        }

        return (count, unlocked);
    }

    // ----- Steam Web API -----

    private static async Task<GameAchievements?> FetchSteamAchievementsAsync(string gameKey, string appId, string steamId, string apiKey)
    {
        var url = $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v0001/?appid={Uri.EscapeDataString(appId)}&key={Uri.EscapeDataString(apiKey)}&steamid={Uri.EscapeDataString(steamId)}&l=english";
        try
        {
            var json = await Http.GetStringAsync(url);
            if (ParseSteamPlayerAchievements(gameKey, json) is not { } parsed)
            {
                return null;
            }

            // Best-effort schema lookup to attach unlocked/locked icon URLs.
            try
            {
                var schemaUrl = $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?appid={Uri.EscapeDataString(appId)}&key={Uri.EscapeDataString(apiKey)}&l=english";
                var schemaJson = await Http.GetStringAsync(schemaUrl);
                var icons = ParseSteamGameSchema(schemaJson);
                if (icons.Count > 0)
                {
                    var enriched = parsed.Items
                        .Select(item => icons.TryGetValue(item.Id, out var found)
                            ? item with { IconUrl = item.IconUrl ?? found.Icon, LockedIconUrl = item.LockedIconUrl ?? found.IconGray }
                            : item)
                        .ToList();
                    return parsed with { Items = enriched };
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
            }

            return parsed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            Program.Log($"Could not fetch Steam achievements for {gameKey}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Extracts unlocked/locked icon URLs keyed by achievement API name from Steam's <c>GetSchemaForGame/v2</c>.</summary>
    internal static Dictionary<string, (string? Icon, string? IconGray)> ParseSteamGameSchema(string json)
    {
        var map = new Dictionary<string, (string? Icon, string? IconGray)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("game", out var game)
                || !game.TryGetProperty("availableGameStats", out var stats)
                || !stats.TryGetProperty("achievements", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (var entry in list.EnumerateArray())
            {
                if (!entry.TryGetProperty("name", out var n) || n.GetString() is not { Length: > 0 } id)
                {
                    continue;
                }

                var icon = entry.TryGetProperty("icon", out var ic) ? SafeIconUrl(ic.GetString()) : null;
                var iconGray = entry.TryGetProperty("icongray", out var ig) ? SafeIconUrl(ig.GetString()) : null;
                if (icon is not null || iconGray is not null)
                {
                    map[id] = (icon, iconGray);
                }
            }
        }
        catch (JsonException)
        {
        }

        return map;
    }

    /// <summary>Parses the JSON returned by Steam's <c>GetPlayerAchievements/v0001</c> endpoint.</summary>
    internal static GameAchievements? ParseSteamPlayerAchievements(string gameKey, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("playerstats", out var stats)
                || !stats.TryGetProperty("achievements", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var items = new List<AchievementItem>();
            foreach (var entry in list.EnumerateArray())
            {
                var id = entry.TryGetProperty("apiname", out var api) ? api.GetString() : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var name = entry.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } title ? title : id;
                var desc = entry.TryGetProperty("description", out var d) && d.GetString() is { Length: > 0 } text ? text : null;
                var achieved = entry.TryGetProperty("achieved", out var a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() != 0;
                DateTimeOffset? unlockedAt = null;
                if (achieved && entry.TryGetProperty("unlocktime", out var u) && u.ValueKind == JsonValueKind.Number && u.GetInt64() is > 0 and var unix)
                {
                    unlockedAt = DateTimeOffset.FromUnixTimeSeconds(unix);
                }

                items.Add(new AchievementItem(id, name, desc, achieved, unlockedAt));
            }

            if (items.Count == 0)
            {
                return null;
            }

            var unlockedCount = items.Count(i => i.Unlocked);
            return new GameAchievements(gameKey, unlockedCount, items.Count, items, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ----- Local Store Databases & Caches -----

    private static GameAchievements? ReadLocal(Game game)
    {
        if (ReadGogGalaxyAchievements(GogLibrary.DefaultDatabasePath, game) is { Total: > 0 } gog)
        {
            return gog;
        }

        if (game.Store == GameStore.Steam && SteamAppId(game) is { } appId && SteamLibrary.SteamDirectory() is { } steamPath)
        {
            var account = StoreAccounts.Read(GameStore.Steam).UserId is { } steamId && ulong.TryParse(steamId, out var id64)
                && id64 > SteamIdBase
                ? (id64 - SteamIdBase).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
            if (ReadSteamStats(Path.Combine(steamPath, "appcache", "stats"), game.Key, appId, account) is { Total: > 0 } localSteam)
            {
                return localSteam;
            }
        }

        if (game.InstallDirectory is { } folder && Directory.Exists(folder))
        {
            if (ReadFolderAchievementsJson(game.Key, folder) is { Total: > 0 } folderAch)
            {
                return folderAch;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a GOG game's achievements from GOG Galaxy 2.0's database. <c>UserAchievements</c> has a row for
    /// every achievement with whether it is unlocked, and <c>LocalizedAchievements</c> its name, in English
    /// (language 16). Release keys are <c>gog_&lt;product id&gt;</c>. Checked against a real database on
    /// 2026-11-11. Galaxy also lists games from linked stores, under keys this library does not share, so only
    /// GOG's own games are read.
    /// </summary>
    internal static GameAchievements? ReadGogGalaxyAchievements(string dbPath, Game game)
    {
        if (game.Store != GameStore.Gog || !File.Exists(dbPath))
        {
            return null;
        }

        var releaseKey = $"gog_{RawId(game)}".Replace("'", "''");
        var rows = Sqlite.Query(
            dbPath,
            "SELECT u.apikey, l.name, l.description, u.isUnlocked FROM UserAchievements u "
            + "LEFT JOIN LocalizedAchievements l ON l.gameReleaseKey = u.gameReleaseKey AND l.apikey = u.apikey AND l.languageId = 16 "
            + $"WHERE u.gameReleaseKey = '{releaseKey}';",
            4);

        var items = (rows ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r[0]))
            .Select(r => new AchievementItem(r[0]!, string.IsNullOrWhiteSpace(r[1]) ? r[0]! : r[1]!,
                string.IsNullOrWhiteSpace(r[2]) ? null : r[2], r[3] == "1"))
            .ToList();

        return items.Count > 0
            ? new GameAchievements(game.Key, items.Count(i => i.Unlocked), items.Count, items, DateTimeOffset.UtcNow)
            : null;
    }

    /// <summary>
    /// Reads a Steam game's achievements from Steam's own stats files, for when there is no Web API key or no
    /// connection. Both are binary KeyValues, which <see cref="SteamAppInfo.ReadObject"/> reads:
    /// <c>UserGameStatsSchema_&lt;app&gt;.bin</c> has <c>&lt;app&gt;/stats/&lt;stat&gt;</c>, and a stat of
    /// achievements has <c>bits/&lt;bit&gt;</c>, each with its <c>name</c> and <c>display/name|desc/english</c>.
    /// <c>UserGameStats_&lt;account&gt;_&lt;app&gt;.bin</c> has <c>cache/&lt;stat&gt;/data</c>, a number whose
    /// bits are the achievements unlocked. Checked against this device's files on 2026-11-11.
    /// </summary>
    /// <param name="account">The Steam account's 32-bit id, whose file is read when there are several.</param>
    internal static GameAchievements? ReadSteamStats(string statsDir, string gameKey, string appId, string? account)
    {
        var schemaPath = Path.Combine(statsDir, $"UserGameStatsSchema_{appId}.bin");
        try
        {
            if (!File.Exists(schemaPath))
            {
                return null;
            }

            var userFiles = Directory.GetFiles(statsDir, $"UserGameStats_*_{appId}.bin");
            var userFile = userFiles.FirstOrDefault(f => account is not null
                    && Path.GetFileName(f).Equals($"UserGameStats_{account}_{appId}.bin", StringComparison.OrdinalIgnoreCase))
                ?? userFiles.FirstOrDefault();

            return ParseSteamStats(gameKey, appId, File.ReadAllBytes(schemaPath),
                userFile is null ? null : File.ReadAllBytes(userFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Turns a stats schema and the player's stats (null when none) into the game's achievements.</summary>
    internal static GameAchievements? ParseSteamStats(string gameKey, string appId, byte[] schema, byte[]? user)
    {
        try
        {
            var position = 0;
            var schemaRoot = SteamAppInfo.ReadObject(schema, ref position, schema.Length, names: null, depth: 0);
            if ((schemaRoot.GetValueOrDefault(appId) ?? schemaRoot.Values.FirstOrDefault()) is not Dictionary<string, object> app
                || app.GetValueOrDefault("stats") is not Dictionary<string, object> stats)
            {
                return null;
            }

            Dictionary<string, object>? cache = null;
            if (user is not null)
            {
                position = 0;
                cache = SteamAppInfo.ReadObject(user, ref position, user.Length, names: null, depth: 0)
                    .GetValueOrDefault("cache") as Dictionary<string, object>;
            }

            var items = new List<AchievementItem>();
            foreach (var (statId, value) in stats)
            {
                if (value is not Dictionary<string, object> stat || stat.GetValueOrDefault("bits") is not Dictionary<string, object> bits)
                {
                    continue;
                }

                var unlockedBits = cache?.GetValueOrDefault(statId) is Dictionary<string, object> saved && saved.GetValueOrDefault("data") is int data
                    ? unchecked((uint)data)
                    : 0u;

                foreach (var (bitText, bitValue) in bits.OrderBy(b => int.TryParse(b.Key, out var n) ? n : int.MaxValue))
                {
                    if (bitValue is not Dictionary<string, object> bit || bit.GetValueOrDefault("name") is not string { Length: > 0 } name
                        || !int.TryParse(bitText, out var index) || index is < 0 or > 31)
                    {
                        continue;
                    }

                    var display = bit.GetValueOrDefault("display") as Dictionary<string, object>;
                    var title = English(display?.GetValueOrDefault("name")) ?? name;
                    var description = English(display?.GetValueOrDefault("desc"));
                    var iconUrl = SteamIconUrl(appId, display?.GetValueOrDefault("icon") as string);
                    var lockedIconUrl = SteamIconUrl(appId, display?.GetValueOrDefault("icon_gray") as string);
                    items.Add(new AchievementItem(name, title, description, (unlockedBits & (1u << index)) != 0, null, iconUrl, lockedIconUrl));
                }
            }

            return items.Count > 0
                ? new GameAchievements(gameKey, items.Count(i => i.Unlocked), items.Count, items, DateTimeOffset.UtcNow)
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or FormatException)
        {
            return null;
        }
    }

    /// <summary>A schema text: a plain string, or one per language, of which the English is taken.</summary>
    private static string? English(object? text) => text switch
    {
        string { Length: > 0 } plain => plain,
        Dictionary<string, object> languages when languages.GetValueOrDefault("english") is string { Length: > 0 } english => english,
        _ => null
    };

    internal static GameAchievements? ReadFolderAchievementsJson(string gameKey, string folder)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(folder, "achievements.json"),
            Path.Combine(folder, "steam_settings", "achievements.json")
        })
        {
            try
            {
                if (File.Exists(candidate) && ParseGenericAchievementsJson(gameKey, File.ReadAllText(candidate), Path.GetDirectoryName(candidate)) is { Total: > 0 } parsed)
                {
                    return parsed;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    internal static GameAchievements? ParseGenericAchievementsJson(string gameKey, string json, string? baseFolder = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var items = new List<AchievementItem>();
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                var id = (elem.TryGetProperty("name", out var n) ? n.GetString() : null)
                    ?? (elem.TryGetProperty("id", out var i) ? i.GetString() : null);
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var display = (elem.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString() : null)
                    ?? (elem.TryGetProperty("title", out var t) ? t.GetString() : null)
                    ?? id;
                var desc = elem.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                var earned = (elem.TryGetProperty("earned", out var e) && e.ValueKind == JsonValueKind.True)
                    || (elem.TryGetProperty("unlocked", out var u) && u.ValueKind == JsonValueKind.True)
                    || (elem.TryGetProperty("achieved", out var a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() != 0);
                var iconRaw = elem.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null;
                var grayRaw = (elem.TryGetProperty("icongray", out var ig) && ig.ValueKind == JsonValueKind.String ? ig.GetString() : null)
                    ?? (elem.TryGetProperty("icon_gray", out var ig2) && ig2.ValueKind == JsonValueKind.String ? ig2.GetString() : null);
                var iconUrl = ResolveLocalOrWebIcon(iconRaw, baseFolder);
                var lockedIconUrl = ResolveLocalOrWebIcon(grayRaw, baseFolder);

                items.Add(new AchievementItem(id, display, desc, earned, null, iconUrl, lockedIconUrl));
            }

            return items.Count > 0
                ? new GameAchievements(gameKey, items.Count(x => x.Unlocked), items.Count, items, DateTimeOffset.UtcNow)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? SafeIconUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        var normalized = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + trimmed[7..]
            : trimmed.StartsWith("//", StringComparison.Ordinal) ? "https:" + trimmed
            : trimmed;
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
    }

    internal static string? SteamIconUrl(string? appId, string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return null;
        }

        var trimmed = icon.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return SafeIconUrl(trimmed);
        }

        if (string.IsNullOrWhiteSpace(appId)
            || trimmed.Contains('/')
            || trimmed.Contains('\\')
            || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return $"https://shared.fastly.steamstatic.com/community_assets/images/apps/{Uri.EscapeDataString(appId)}/{Uri.EscapeDataString(trimmed)}";
    }

    private static string? ResolveLocalOrWebIcon(string? raw, string? baseFolder)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return SafeIconUrl(trimmed);
        }

        if (string.IsNullOrWhiteSpace(baseFolder))
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(baseFolder);
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, trimmed));
            if (full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
            {
                return full;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        return null;
    }

    // ----- Cache on disk -----

    internal static GameAchievements? ReadCache(string gameKey, string? cacheFolder = null)
    {
        var path = CachePath(gameKey, cacheFolder ?? CacheFolder);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<GameAchievements>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static void WriteCache(GameAchievements achievements, string? cacheFolder = null)
    {
        var folder = cacheFolder ?? CacheFolder;
        try
        {
            Directory.CreateDirectory(folder);
            var path = CachePath(achievements.GameKey, folder);
            File.WriteAllText(path, JsonSerializer.Serialize(achievements, JsonOptions));
            if (cacheFolder is null)
            {
                MemoryCache[achievements.GameKey] = achievements;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log($"Could not cache achievements for {achievements.GameKey}: {ex.Message}");
        }
    }

    private static string CachePath(string gameKey, string folder)
    {
        var safe = string.Concat(gameKey.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(folder, safe + ".json");
    }

    // Steam's 64-bit ids are this plus the account's 32-bit id.
    private const ulong SteamIdBase = 76561197960265728UL;

    // A non-Steam game added to Steam has no achievements, and its made-up app id is not one Steam knows.
    private static string? SteamAppId(Game game) =>
        game.Key.StartsWith("steam:", StringComparison.OrdinalIgnoreCase) && !SteamShortcuts.IsShortcut(game)
            ? game.Key["steam:".Length..]
            : null;

    private static string RawId(Game game)
    {
        var colon = game.Key.IndexOf(':');
        return colon >= 0 ? game.Key[(colon + 1)..] : game.Key;
    }

    private static string? FirstSteamId64() =>
        SteamLibrary.ActiveAccountId32() is { } id32
            ? (SteamIdBase + id32).ToString()
            : null;
}
