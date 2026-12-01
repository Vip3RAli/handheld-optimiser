using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class AchievementBrowserTests
{
    [Theory]
    [InlineData("https://cdn.example/a.png", "https://cdn.example/a.png")]
    [InlineData("http://cdn.example/a.png", "https://cdn.example/a.png")]
    [InlineData("//cdn.example/a.png", "https://cdn.example/a.png")]
    [InlineData("file:///c:/evil.png", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SafeIconUrl_NormalizesAndValidatesUrls(string? raw, string? expected) =>
        Assert.Equal(expected, Achievements.SafeIconUrl(raw));

    [Theory]
    [InlineData("292030", "icon.jpg", "https://shared.fastly.steamstatic.com/community_assets/images/apps/292030/icon.jpg")]
    [InlineData("292030", "http://cdn.example/a.jpg", "https://cdn.example/a.jpg")]
    [InlineData("292030", "../secret.jpg", null)]
    [InlineData("292030", "sub/icon.jpg", null)]
    [InlineData(null, "icon.jpg", null)]
    public void SteamIconUrl_BuildsCdnUrlAndBlocksTraversal(string? appId, string? icon, string? expected) =>
        Assert.Equal(expected, Achievements.SteamIconUrl(appId, icon));

    [Fact]
    public void ParseSteamGameSchema_ExtractsUnlockedAndLockedIcons()
    {
        const string json = """
            {"game":{"availableGameStats":{"achievements":[
              {"name":"ACH_ONE","icon":"http://steamcdn-a.akamaihd.net/1.jpg","icongray":"https://steamcdn-a.akamaihd.net/1g.jpg"},
              {"name":"ACH_TWO","icon":"file:///c:/bad.jpg","icongray":""}
            ]}}}
            """;

        var map = Achievements.ParseSteamGameSchema(json);

        Assert.Single(map);
        Assert.Equal(("https://steamcdn-a.akamaihd.net/1.jpg", "https://steamcdn-a.akamaihd.net/1g.jpg"), map["ACH_ONE"]);
    }

    [Fact]
    public void ParseGenericAchievementsJson_ResolvesLocalIconsWithinFolderAndRejectsTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ach-icons-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "img"));
        var localIcon = Path.Combine(tempDir, "img", "a.png");
        File.WriteAllBytes(localIcon, [1, 2, 3]);

        try
        {
            const string json = """
                [
                  {"name":"A1","displayName":"First","description":"Desc","earned":true,"icon":"img/a.png","icongray":"../outside.png"},
                  {"name":"A2","displayName":"Second","earned":false,"icon":"https://cdn.example/2.png"}
                ]
                """;

            var parsed = Achievements.ParseGenericAchievementsJson("other:test", json, tempDir);

            Assert.NotNull(parsed);
            Assert.Equal(localIcon, parsed.Items[0].IconUrl);
            Assert.Null(parsed.Items[0].LockedIconUrl);
            Assert.Equal("https://cdn.example/2.png", parsed.Items[1].IconUrl);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AchievementRowModel_FilterAndSort_OrdersMostRecentUnlockedFirstWithout40Cap()
    {
        var baseTime = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var items = new List<AchievementItem>();
        for (var i = 0; i < 60; i++)
        {
            items.Add(new AchievementItem($"id_{i}", $"Ach {i:D2}", "desc", Unlocked: i < 20,
                UnlockedAt: i < 20 ? baseTime.AddMinutes(i) : null));
        }

        var all = AchievementRowModel.FilterAndSort(items, AchievementFilter.All);
        Assert.Equal(60, all.Count);
        Assert.Equal("id_19", all[0].Id);
        Assert.Equal("id_0", all[19].Id);
        Assert.Equal("Ach 20", all[20].Name);

        var unlocked = AchievementRowModel.FilterAndSort(items, AchievementFilter.Unlocked);
        Assert.Equal(20, unlocked.Count);
        Assert.All(unlocked, x => Assert.True(x.Unlocked));

        var locked = AchievementRowModel.FilterAndSort(items, AchievementFilter.Locked);
        Assert.Equal(40, locked.Count);
        Assert.All(locked, x => Assert.False(x.Unlocked));
    }

    [Fact]
    public void AchievementRowModel_FormatStatus_FormatsRelativeAndCalendarDates()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(13));

        Assert.Equal("Locked", AchievementRowModel.FormatStatus(new AchievementItem("1", "A", null, false), now));
        Assert.Equal("Unlocked", AchievementRowModel.FormatStatus(new AchievementItem("2", "B", null, true), now));
        Assert.Equal("Today", AchievementRowModel.FormatStatus(new AchievementItem("3", "C", null, true, now.AddHours(-3)), now));
        Assert.Equal("Yesterday", AchievementRowModel.FormatStatus(new AchievementItem("4", "D", null, true, now.AddHours(-30)), now));

        var sameYear = AchievementRowModel.FormatStatus(new AchievementItem("5", "E", null, true, now.AddDays(-20)), now);
        Assert.False(string.IsNullOrWhiteSpace(sameYear));
        Assert.DoesNotContain("2026", sameYear);

        var olderYear = AchievementRowModel.FormatStatus(new AchievementItem("6", "F", null, true, now.AddYears(-2)), now);
        Assert.Contains("2024", olderYear);
    }

    [Fact]
    public void AchievementIcons_CacheFilePath_IsDeterministicAndSafe()
    {
        var path1 = AchievementIcons.CacheFilePath("steam:292030", "https://example.com/icon.png", @"C:\Cache");
        var path2 = AchievementIcons.CacheFilePath("steam:292030", "https://example.com/icon.png", @"C:\Cache");
        var path3 = AchievementIcons.CacheFilePath("steam:292030", "https://example.com/other.png", @"C:\Cache");

        Assert.Equal(path1, path2);
        Assert.NotEqual(path1, path3);
        Assert.StartsWith(@"C:\Cache\steam_292030\", path1);
        Assert.EndsWith(".img", path1);
    }

    [Fact]
    public void StoreSession_Gamerscore_RoundTripsJson()
    {
        var session = new StoreSession
        {
            Store = GameStore.Xbox,
            AccountId = "2533270000000001",
            AccountName = "Player One",
            Gamerscore = 42850,
        };

        var json = JsonSerializer.Serialize(session);
        var roundTripped = JsonSerializer.Deserialize<StoreSession>(json);

        Assert.NotNull(roundTripped);
        Assert.Equal(42850, roundTripped.Gamerscore);
    }

    [Fact]
    public void XamlContracts_IncludeGamerscoreAndUpgradedAchievementBrowser()
    {
        var lib = Library();
        var topBarXaml = File.ReadAllText(Path.Combine(lib, "TopBarView.xaml"));
        var menuXaml = File.ReadAllText(Path.Combine(lib, "MenuView.xaml"));
        var resourcesXaml = File.ReadAllText(Path.Combine(lib, "LibraryResources.xaml"));

        Assert.Contains("x:Name=\"GamerscorePanel\"", topBarXaml);
        Assert.Contains("x:Name=\"GamerscoreText\"", topBarXaml);

        Assert.Contains("x:Name=\"AchievementsSummary\"", menuXaml);
        Assert.Contains("x:Name=\"AchievementsProgressFill\"", menuXaml);
        Assert.Contains("x:Name=\"AchievementsFilterItem\"", menuXaml);
        Assert.Contains("x:Name=\"AchievementsList\"", menuXaml);
        Assert.Contains("VirtualizingPanel.IsVirtualizing=\"True\"", menuXaml);

        Assert.Contains("x:Key=\"AchievementListItemStyle\"", resourcesXaml);
        Assert.Contains("x:Key=\"AchievementFocusBorder\"", resourcesXaml);
    }

    [Fact]
    public void LibraryResources_HasNoDuplicateResourceKeys()
    {
        var doc = XDocument.Load(Path.Combine(Library(), "LibraryResources.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var keys = doc.Root!
            .Elements()
            .Select(e => e.Attribute(x + "Key")?.Value)
            .Where(k => k is not null)
            .ToList();

        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(keys, k => k == "AchievementListItemStyle");
    }

    private static string Library([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "HandheldOptimiser.HomeLauncher", "Library"));
}
