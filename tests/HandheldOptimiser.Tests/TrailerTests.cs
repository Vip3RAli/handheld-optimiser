using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class TrailerTests
{
    [Fact]
    public void BackgroundKind_StepsThroughTrailer()
    {
        Assert.Equal(BackgroundKind.Trailer, SettingSteps.Step(BackgroundKind.AnimatedArtwork, 1));
        Assert.Equal(BackgroundKind.Green, SettingSteps.Step(BackgroundKind.Trailer, 1));
        Assert.Equal(BackgroundKind.Trailer, SettingSteps.Step(BackgroundKind.Green, -1));
    }

    [Fact]
    public void IsTrustedVideoHost_AllowsSteamHttpsOnly()
    {
        Assert.True(Trailers.IsTrustedVideoHost(new Uri("https://video.fastly.steamstatic.com/store_trailers/123/hls.m3u8")));
        Assert.True(Trailers.IsTrustedVideoHost(new Uri("https://cdn.akamai.steamstatic.com/steam/apps/123/movie480.mp4")));
        Assert.True(Trailers.IsTrustedVideoHost(new Uri("https://steamcdn-a.akamaihd.net/steam/apps/123/movie480.mp4")));
        Assert.True(Trailers.IsTrustedVideoHost(new Uri("https://cdn.trailers.xboxservices.com/trailers/123/manifest.m3u8")));

        Assert.False(Trailers.IsTrustedVideoHost(new Uri("http://video.fastly.steamstatic.com/store_trailers/123/hls.m3u8")));
        Assert.False(Trailers.IsTrustedVideoHost(new Uri("http://cdn.trailers.xboxservices.com/trailers/123/manifest.m3u8")));
        Assert.False(Trailers.IsTrustedVideoHost(new Uri("https://evil.example.com/movie.mp4")));
    }

    [Fact]
    public void ParseMovieSource_PrefersHighlightAndSupportsHlsAndMp4()
    {
        const string json = """
        {
          "377160": {
            "success": true,
            "data": {
              "movies": [
                {
                  "id": 1,
                  "highlight": false,
                  "hls_h264": "https://video.fastly.steamstatic.com/store_trailers/377160/first/hls_264_master.m3u8"
                },
                {
                  "id": 2,
                  "highlight": true,
                  "hls_h264": "https://video.fastly.steamstatic.com/store_trailers/377160/highlight/hls_264_master.m3u8"
                }
              ]
            }
          }
        }
        """;

        var source = Trailers.ParseMovieSource(json, "377160");
        Assert.NotNull(source);
        Assert.True(source!.IsHls);
        Assert.Contains("/highlight/", source.Url);

        const string legacyJson = """
        {
          "10": {
            "success": true,
            "data": {
              "movies": [
                {
                  "id": 5,
                  "highlight": true,
                  "mp4": {
                    "480": "https://cdn.akamai.steamstatic.com/steam/apps/10/movie480.mp4",
                    "max": "https://cdn.akamai.steamstatic.com/steam/apps/10/movie_max.mp4"
                  }
                }
              ]
            }
          }
        }
        """;

        var legacy = Trailers.ParseMovieSource(legacyJson, "10");
        Assert.NotNull(legacy);
        Assert.False(legacy!.IsHls);
        Assert.EndsWith("movie480.mp4", legacy.Url);
    }

    [Fact]
    public void ParseMovieSource_RejectsUntrustedHostsAndEmptyMovies()
    {
        const string untrusted = """
        {
          "377160": {
            "success": true,
            "data": {
              "movies": [
                {
                  "id": 1,
                  "highlight": true,
                  "hls_h264": "https://attacker.example/evil.m3u8"
                }
              ]
            }
          }
        }
        """;

        Assert.Null(Trailers.ParseMovieSource(untrusted, "377160"));
        Assert.Null(Trailers.ParseMovieSource("""{"377160":{"success":false}}""", "377160"));
        Assert.Null(Trailers.ParseMovieSource("not-json", "377160"));
    }

    [Fact]
    public void ParseHlsVideoVariant_PicksBestUpTo720p()
    {
        const string master = """
        #EXTM3U
        #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
        hls_360.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720
        hls_720.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080
        hls_1080.m3u8
        """;

        var baseUri = new Uri("https://video.fastly.steamstatic.com/store_trailers/377160/123/hls_264_master.m3u8");
        var chosen = Trailers.ParseHlsVideoVariant(master, baseUri);

        Assert.NotNull(chosen);
        Assert.Equal("https://video.fastly.steamstatic.com/store_trailers/377160/123/hls_720.m3u8", chosen!.ToString());
    }

    [Fact]
    public void ParseHlsSegments_ExtractsInitAndCapsChunks()
    {
        const string playlist = """
        #EXTM3U
        #EXT-X-TARGETDURATION:2
        #EXT-X-MAP:URI="dash_h264/init-stream0.m4s"
        #EXTINF:2.0,
        dash_h264/chunk-stream0-00001.m4s
        #EXTINF:2.0,
        dash_h264/chunk-stream0-00002.m4s
        #EXTINF:2.0,
        dash_h264/chunk-stream0-00003.m4s
        """;

        var baseUri = new Uri("https://video.fastly.steamstatic.com/store_trailers/377160/123/hls_720.m3u8");
        var segments = Trailers.ParseHlsSegments(playlist, baseUri, maxChunks: 2);

        Assert.Equal(3, segments.Count);
        Assert.EndsWith("init-stream0.m4s", segments[0].ToString());
        Assert.EndsWith("chunk-stream0-00001.m4s", segments[1].ToString());
        Assert.EndsWith("chunk-stream0-00002.m4s", segments[2].ToString());
    }

    [Fact]
    public void IsMp4Container_ChecksFtypHeader()
    {
        byte[] valid = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m'];
        byte[] invalid = [0x00, 0x00, 0x00, 0x18, (byte)'n', (byte)'o', (byte)'p', (byte)'e', 0, 0, 0, 0];

        Assert.True(Trailers.IsMp4Container(valid));
        Assert.False(Trailers.IsMp4Container(invalid));
        Assert.False(Trailers.IsMp4Container(valid[..6]));
    }

    [Fact]
    public void ParseXboxCatalogMovieSource_PrefersExactMatchAndHeroTrailer()
    {
        const string json = """
        {
          "Products": [
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Fortnite Battle Royale",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/br/manifest.m3u8" }
                  ]
                }
              ]
            },
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Fortnite",
                  "CMSVideos": [
                    { "VideoPurpose": "trailer", "HLS": "https://cdn.trailers.xboxservices.com/other/manifest.m3u8" },
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/hero/manifest.m3u8" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var source = Trailers.ParseXboxCatalogMovieSource(json, "Fortnite");
        Assert.NotNull(source);
        Assert.True(source!.IsHls);
        Assert.Equal("https://cdn.trailers.xboxservices.com/hero/manifest.m3u8", source.Url);
    }

    [Fact]
    public void ParseXboxCatalogMovieSource_MatchesStoreSuffixesAndRejectsUnrelatedOrUntrusted()
    {
        const string suffixJson = """
        {
          "Products": [
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Aimlabs Ultimate Edition",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/aimlabs/manifest.m3u8" }
                  ]
                }
              ]
            },
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "VALORANT PC",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/valorant/manifest.m3u8" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var valorant = Trailers.ParseXboxCatalogMovieSource(suffixJson, "Valorant");
        Assert.NotNull(valorant);
        Assert.Equal("https://cdn.trailers.xboxservices.com/valorant/manifest.m3u8", valorant!.Url);

        const string alanWakeJson = """
        {
          "Products": [
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Battle Tanks: Online War Tank Games",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/tanks/manifest.m3u8" }
                  ]
                }
              ]
            },
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Alan Wake 2 Deluxe Upgrade",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://cdn.trailers.xboxservices.com/aw2/manifest.m3u8" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var aw2 = Trailers.ParseXboxCatalogMovieSource(alanWakeJson, "Alan Wake 2");
        Assert.NotNull(aw2);
        Assert.Equal("https://cdn.trailers.xboxservices.com/aw2/manifest.m3u8", aw2!.Url);

        const string minecraftJson = """
        {
          "Products": [
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Minecraft Legends",
                  "CMSVideos": [
                    { "VideoPurpose": "trailer", "HLS": "https://cdn.trailers.xboxservices.com/legends/manifest.m3u8" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        Assert.Null(Trailers.ParseXboxCatalogMovieSource(minecraftJson, "Minecraft"));

        const string untrustedJson = """
        {
          "Products": [
            {
              "LocalizedProperties": [
                {
                  "ProductTitle": "Roblox - Windows",
                  "CMSVideos": [
                    { "VideoPurpose": "HeroTrailer", "HLS": "https://evil.example.com/roblox/manifest.m3u8" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        Assert.Null(Trailers.ParseXboxCatalogMovieSource(untrustedJson, "Roblox"));
    }

    [Fact]
    public void TrailerBackdrop_HelpersHandleStrideAndFrameDropThreshold()
    {
        Assert.Equal((5120, false), TrailerBackdrop.ComputeRowCopyLayout(1280, 5120));
        Assert.Equal((5120, true), TrailerBackdrop.ComputeRowCopyLayout(1280, -5120));
        Assert.Equal((5120, false), TrailerBackdrop.ComputeRowCopyLayout(1280, 0));

        Assert.False(TrailerBackdrop.ShouldDropFrame(1.000, 1.010));
        Assert.True(TrailerBackdrop.ShouldDropFrame(1.000, 1.050));
    }

    [Fact]
    public void TrailerBackdrop_OpensCachedClipIfPresent()
    {
        var cacheDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HandheldOptimiser",
            "trailers");
        if (!System.IO.Directory.Exists(cacheDir))
        {
            return;
        }

        var sample = System.IO.Directory.EnumerateFiles(cacheDir, "*.mp4").FirstOrDefault();
        if (sample is null)
        {
            return;
        }

        using var player = TrailerBackdrop.Open(sample);
        Assert.NotNull(player);
        Assert.True(player!.Width > 0);
        Assert.True(player.Height > 0);
    }

    [Fact]
    public void EffectiveTitleAndCacheKey_SupportNonSteamGamesAndIgnoreApps()
    {
        var epicGame = new Game("epic:Fortnite", "Fortnite", GameStore.Epic, null, null, "com.epicgames.launcher://apps/Fortnite");
        var steamGame = new Game("steam:377160", "Fallout 4", GameStore.Steam, null, null, "steam://rungameid/377160");
        var customApp = new Game("added:chrome", "Google Chrome", GameStore.Other, null, null, "chrome.exe", IsApp: true);

        Assert.Equal("Fortnite", Trailers.EffectiveTitle(epicGame));
        var epicKey = Trailers.CacheKey(epicGame);
        Assert.NotNull(epicKey);
        Assert.StartsWith("game_", epicKey);

        Assert.Equal("steam_377160", Trailers.CacheKey(steamGame));
        Assert.Null(Trailers.CacheKey(customApp));
    }

    [Fact]
    public void ComputeHlsProgress_IsMonotonicWithinBounds()
    {
        var p0 = Trailers.ComputeHlsProgress(0, 8, 0, 1_000_000, 0, Trailers.MaxClipBytes);
        var p1 = Trailers.ComputeHlsProgress(0, 8, 500_000, 1_000_000, 500_000, Trailers.MaxClipBytes);
        var p2 = Trailers.ComputeHlsProgress(4, 8, 0, 1_000_000, 4_000_000, Trailers.MaxClipBytes);
        var p3 = Trailers.ComputeHlsProgress(7, 8, 1_000_000, 1_000_000, Trailers.MaxClipBytes, Trailers.MaxClipBytes);

        Assert.Equal(0.0, p0);
        Assert.True(p1 > p0 && p1 < p2);
        Assert.True(p2 > p1 && p2 < p3);
        Assert.Equal(1.0, p3);
    }

    [Fact]
    public void FindCachedAndForget_RoundTripDiskCache()
    {
        var uniqueGame = new Game($"epic:test_{Guid.NewGuid():N}", "Test Trailer Game", GameStore.Epic, null, null, "test.exe");
        var key = Trailers.CacheKey(uniqueGame)!;
        var cacheDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HandheldOptimiser",
            "trailers");
        var clipPath = System.IO.Path.Combine(cacheDir, key + ".mp4");

        try
        {
            Assert.Null(Trailers.FindCached(uniqueGame));
            System.IO.Directory.CreateDirectory(cacheDir);
            System.IO.File.WriteAllBytes(clipPath, [0, 0, 0, 12, (byte)'f', (byte)'t', (byte)'y', (byte)'p']);

            Assert.Equal(clipPath, Trailers.FindCached(uniqueGame));

            Trailers.Forget(uniqueGame);
            Assert.Null(Trailers.FindCached(uniqueGame));
        }
        finally
        {
            if (System.IO.File.Exists(clipPath))
            {
                System.IO.File.Delete(clipPath);
            }
        }
    }
}
