using System.IO;
using System.Text.Json;
using System.Windows.Media;
using HandheldOptimiser.HomeLauncher.Library;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class AnimatedBackdropTests
{
    /// <summary>A valid 2-frame 1x1 animated GIF89a (frame 0 red, frame 1 blue, 60 ms / 80 ms delays).</summary>
    private static byte[] TwoFrameGif() =>
    [
        // Header: GIF89a
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61,
        // Logical Screen Descriptor: 1x1, GCT flag (1 bit) + color res + sort + size=1 (4 colors) -> 0x91
        0x01, 0x00, 0x01, 0x00, 0x91, 0x00, 0x00,
        // Global Color Table (4 entries * 3 bytes): red, blue, black, white
        0xFF, 0x00, 0x00,
        0x00, 0x00, 0xFF,
        0x00, 0x00, 0x00,
        0xFF, 0xFF, 0xFF,
        // Netscape 2.0 Application Extension (loop forever)
        0x21, 0xFF, 0x0B,
        0x4E, 0x45, 0x54, 0x53, 0x43, 0x41, 0x50, 0x45, 0x32, 0x2E, 0x30,
        0x03, 0x01, 0x00, 0x00, 0x00,
        // Frame 0 Graphic Control Extension (delay 6 -> 60 ms)
        0x21, 0xF9, 0x04, 0x04, 0x06, 0x00, 0x00, 0x00,
        // Frame 0 Image Descriptor (0,0,1,1)
        0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        // Frame 0 Image Data (LZW min code size 2, clear, index 0, EOI)
        0x02, 0x02, 0x44, 0x01, 0x00,
        // Frame 1 Graphic Control Extension (delay 8 -> 80 ms)
        0x21, 0xF9, 0x04, 0x04, 0x08, 0x00, 0x00, 0x00,
        // Frame 1 Image Descriptor (0,0,1,1)
        0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        // Frame 1 Image Data (LZW min code size 2, clear, index 1, EOI)
        0x02, 0x02, 0x4C, 0x01, 0x00,
        // Trailer
        0x3B
    ];

    /// <summary>A valid 1-frame 1x1 static GIF89a.</summary>
    private static byte[] OneFrameGif() =>
    [
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61,
        0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
        0xFF, 0x00, 0x00,
        0x00, 0x00, 0x00,
        0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        0x02, 0x02, 0x44, 0x01, 0x00,
        0x3B
    ];

    [Fact]
    public void BackgroundKind_includes_animated_artwork_in_step_cycle()
    {
        var current = BackgroundKind.Colours;
        var visited = new List<BackgroundKind>();
        for (var i = 0; i < Enum.GetValues<BackgroundKind>().Length; i++)
        {
            current = SettingSteps.Step(current, 1);
            visited.Add(current);
        }

        Assert.Contains(BackgroundKind.AnimatedArtwork, visited);
        Assert.Equal(BackgroundKind.Colours, current);
    }

    [Fact]
    public void AnimatedImageUrls_returns_only_full_https_steamgriddb_urls_and_skips_thumbs_and_other_hosts()
    {
        using var doc = JsonDocument.Parse("""
        {
          "success": true,
          "data": [
            {
              "url": "https://cdn2.steamgriddb.com/hero/abc.webp",
              "thumb": "https://cdn2.steamgriddb.com/hero_thumb/abc.png"
            },
            {
              "url": "http://cdn2.steamgriddb.com/hero/insecure.webp",
              "thumb": "https://cdn2.steamgriddb.com/hero_thumb/insecure.png"
            },
            {
              "url": "https://evil.example.com/hero/bad.webp",
              "thumb": "https://cdn2.steamgriddb.com/hero_thumb/bad.png"
            },
            {
              "url": "https://steamgriddb.com/hero/def.png"
            }
          ]
        }
        """);

        var urls = Artwork.AnimatedImageUrls(doc).Select(u => u.ToString()).ToList();

        Assert.Equal(
            ["https://cdn2.steamgriddb.com/hero/abc.webp", "https://steamgriddb.com/hero/def.png"],
            urls);
    }

    [Theory]
    [InlineData(-10, AnimatedBackdrop.DefaultFrameMs)]
    [InlineData(0, AnimatedBackdrop.DefaultFrameMs)]
    [InlineData(10, AnimatedBackdrop.MinFrameMs)]
    [InlineData(40, 40)]
    [InlineData(120, 120)]
    public void ClampFrameDuration_clamps_invalid_and_very_fast_frame_delays(int raw, int expected) =>
        Assert.Equal(expected, AnimatedBackdrop.ClampFrameDuration(raw));

    [Fact]
    public void IsAnimatedImage_rejects_invalid_and_static_images_and_accepts_multi_frame_animation()
    {
        Assert.False(AnimatedBackdrop.IsAnimatedImage([]));
        Assert.False(AnimatedBackdrop.IsAnimatedImage([1, 2, 3, 4]));
        Assert.False(AnimatedBackdrop.IsAnimatedImage(OneFrameGif()));
        Assert.True(AnimatedBackdrop.IsAnimatedImage(TwoFrameGif()));
    }

    [Fact]
    public void AnimatedBackdrop_opens_renders_frames_and_disposes_cleanly()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ho-anim-test-{Guid.NewGuid():N}.gif");
        try
        {
            File.WriteAllBytes(tempFile, TwoFrameGif());

            using var backdrop = AnimatedBackdrop.Open(
                tempFile,
                1920,
                1080,
                ArtworkBlur.Light,
                ArtworkPosition.Top,
                Color.FromRgb(0x1E, 0x3A, 0x5F),
                Color.FromRgb(0x0F, 0x11, 0x15),
                0.7);

            Assert.NotNull(backdrop);
            Assert.Equal(AnimatedBackdrop.MaxWidth, backdrop!.Width);
            Assert.Equal(AnimatedBackdrop.MaxHeight, backdrop.Height);
            Assert.Equal(2, backdrop.FrameCount);

            var initial = backdrop.InitialFullFrame(out var firstDelay);
            Assert.Equal(AnimatedBackdrop.MaxWidth * AnimatedBackdrop.MaxHeight * 4, initial.Length);
            Assert.Equal(60, firstDelay);

            var next = backdrop.AdvanceFrame();
            Assert.NotNull(next);
            Assert.Equal(backdrop.Width * backdrop.PictureHeight * 4, next!.Value.BandPixels.Length);
            Assert.Equal(80, next.Value.DelayMs);

            backdrop.Dispose();
            Assert.Null(backdrop.AdvanceFrame());
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
