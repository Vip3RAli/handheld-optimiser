using System.Text.Json;
using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>Which pictures are taken as full screen wallpapers, from what each store answers.</summary>
public class WallpapersTests
{
    [Theory]
    [InlineData(1920, 1080, true)]
    [InlineData(1328, 829, true)]
    [InlineData(3840, 1240, false)]
    [InlineData(960, 540, false)]
    [InlineData(1920, 1440, false)]
    public void Takes_only_pictures_near_the_screens_shape_and_big_enough(int width, int height, bool expected) =>
        Assert.Equal(expected, Wallpapers.IsWallpaper(width, height));

    [Fact]
    public void Finds_Epics_wide_art_by_id_or_by_name()
    {
        using var catalogue = JsonDocument.Parse("""
            [{"id":"abc","title":"Aven Colony","keyImages":[
              {"type":"DieselGameBoxTall","url":"https://cdn1.epicgames.com/tall","width":1200,"height":1600},
              {"type":"OfferImageWide","url":"https://cdn1.epicgames.com/offer","width":2560,"height":1440},
              {"type":"DieselGameBox","url":"https://cdn1.epicgames.com/box","width":2560,"height":1440}]}]
            """);

        Assert.Equal(["https://cdn1.epicgames.com/box", "https://cdn1.epicgames.com/offer"], Wallpapers.EpicArt(catalogue, "abc", "x"));
        Assert.Equal(2, Wallpapers.EpicArt(catalogue, null, "AVEN COLONY™").Count);
        Assert.Empty(Wallpapers.EpicArt(catalogue, "other", "Aven Colony"));
    }

    [Fact]
    public void Finds_Epics_wide_art_in_its_services_answer()
    {
        using var answer = JsonDocument.Parse("""
            {"abc":{"id":"abc","title":"Aven Colony","keyImages":[
              {"type":"DieselGameBox","url":"https://cdn1.epicgames.com/box","width":2560,"height":1440}]}}
            """);

        Assert.Equal(["https://cdn1.epicgames.com/box"], Wallpapers.EpicArt(answer, "abc", "x"));
    }

    [Fact]
    public void Reads_the_catalogue_id_from_an_Epic_launch_address() =>
        Assert.Equal(("ns", "item"), Wallpapers.EpicIds("com.epicgames.launcher://apps/ns%3Aitem%3AApp?action=launch&silent=true"));

    [Fact]
    public void Puts_Microsofts_untitled_art_first()
    {
        using var products = JsonDocument.Parse("""
            {"Products":[{"LocalizedProperties":[{"Images":[
              {"ImagePurpose":"TitledHeroArt","Uri":"//store-images.s-microsoft.com/titled","Width":1920,"Height":1080},
              {"ImagePurpose":"Poster","Uri":"//store-images.s-microsoft.com/poster","Width":1440,"Height":2160},
              {"ImagePurpose":"SuperHeroArt","Uri":"//store-images.s-microsoft.com/hero","Width":3840,"Height":2160}]}]}]}
            """);

        Assert.Equal(["https://store-images.s-microsoft.com/hero", "https://store-images.s-microsoft.com/titled"],
            Wallpapers.MicrosoftArt(products));
    }

    [Fact]
    public void Matches_Steam_only_by_the_same_name()
    {
        using var search = JsonDocument.Parse("""{"items":[{"id":1,"name":"Diablo II"},{"id":2,"name":"Diablo® IV"}]}""");

        Assert.Equal("2", Wallpapers.SteamMatch(search, "Diablo IV"));
        Assert.Null(Wallpapers.SteamMatch(search, "Diablo"));
    }

    [Fact]
    public void Reads_Steams_screenshots()
    {
        using var details = JsonDocument.Parse("""{"620":{"success":true,"data":{"screenshots":[{"path_full":"a"},{"path_full":"b"}]}}}""");
        using var none = JsonDocument.Parse("""{"620":{"success":false}}""");

        Assert.Equal(["a", "b"], Wallpapers.SteamScreenshots(details, "620"));
        Assert.Empty(Wallpapers.SteamScreenshots(none, "620"));
    }

    [Fact]
    public void Goes_through_each_wallpaper_then_the_banner_and_round_again()
    {
        var set = new WallpaperSet(["a", "b"], 0);
        Assert.Equal("1 of 2", Wallpapers.Describe(set));
        Assert.Equal("Banner", Wallpapers.Describe(set with { Chosen = Wallpapers.Following(1, 2) }));
        Assert.Equal(0, Wallpapers.Following(2, 2));
    }
}
