using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using SkiaSharp;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Streams animated SteamGridDB hero banners (animated WebP or APNG) frame-by-frame via SkiaSharp,
/// applying the same blur, shade and gradient fade as static artwork while keeping memory bounded.
/// </summary>
internal sealed class AnimatedBackdrop : IDisposable
{
    internal const int MaxWidth = 960;
    internal const int MaxHeight = 540;
    internal const int MinFrameMs = 40;
    internal const int DefaultFrameMs = 50;
    private const int BytesPerPixel = 4;

    private readonly object _sync = new();
    private readonly SKData _data;
    private readonly SKCodec _codec;
    private readonly SKCodecFrameInfo[] _frameInfos;
    private readonly SKBitmap _canvas;
    private SKBitmap? _savedCanvas;
    private readonly SKBitmap _scaled;
    private readonly byte[] _baseGradient;
    private readonly byte[] _bandOutput;
    private readonly double[] _rowShow;
    private readonly double[] _rowAlpha;
    private readonly int _blurRadius;

    private int _currentFrame = -1;
    private int _canvasFrame = -1;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int FirstRow { get; }
    public int PictureHeight { get; }
    public int FrameCount { get; }

    private AnimatedBackdrop(
        SKData data,
        SKCodec codec,
        SKCodecFrameInfo[] frameInfos,
        int width,
        int height,
        int firstRow,
        int pictureHeight,
        byte[] baseGradient,
        double[] rowShow,
        double[] rowAlpha,
        int blurRadius)
    {
        _data = data;
        _codec = codec;
        _frameInfos = frameInfos;
        Width = width;
        Height = height;
        FirstRow = firstRow;
        PictureHeight = pictureHeight;
        FrameCount = frameInfos.Length;
        _baseGradient = baseGradient;
        _rowShow = rowShow;
        _rowAlpha = rowAlpha;
        _blurRadius = blurRadius;

        _canvas = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _scaled = new SKBitmap(width, pictureHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        _bandOutput = new byte[width * pictureHeight * BytesPerPixel];
    }

    internal static int ClampFrameDuration(int rawDurationMs) =>
        rawDurationMs <= 0 ? DefaultFrameMs : Math.Max(MinFrameMs, rawDurationMs);

    internal static bool IsAnimatedImage(byte[] bytes)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            return codec is not null
                && codec.FrameCount > 1
                && codec.Info.Width > 0
                && codec.Info.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    public static AnimatedBackdrop? Open(
        string path,
        int screenWidth,
        int screenHeight,
        ArtworkBlur blur,
        ArtworkPosition position,
        Color from,
        Color to,
        double shade)
    {
        SKData? data = null;
        SKCodec? codec = null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            data = SKData.CreateCopy(bytes);
            codec = SKCodec.Create(data);
            if (codec is null || codec.FrameCount <= 1 || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            {
                codec?.Dispose();
                data.Dispose();
                return null;
            }

            var frameInfos = codec.FrameInfo;
            if (frameInfos.Length <= 1)
            {
                codec.Dispose();
                data.Dispose();
                return null;
            }

            var (width, height) = CapSize(screenWidth, screenHeight);
            var pictureHeight = Math.Clamp((int)Math.Round((double)width * codec.Info.Height / codec.Info.Width), 1, height);
            var firstRow = position == ArtworkPosition.Bottom ? height - pictureHeight : 0;

            var baseGradient = Backdrops.BuildGradientPixels(from, to, width, height, shade);
            var alphas = Backdrops.ShadeByRow(height, Backdrops.PictureShade);
            var rowAlpha = new double[pictureHeight];
            var rowShow = new double[pictureHeight];

            var atBottom = position == ArtworkPosition.Bottom;
            var fade = pictureHeight < height ? pictureHeight * Backdrops.FadeShare : 0;
            for (var y = 0; y < pictureHeight; y++)
            {
                var fromMeetingEdge = atBottom ? y : pictureHeight - 1 - y;
                rowShow[y] = fromMeetingEdge >= fade ? 1 : Backdrops.Smooth(fromMeetingEdge / fade);
                rowAlpha[y] = alphas[firstRow + y];
            }

            var blurRadius = blur switch
            {
                ArtworkBlur.Off => 0,
                ArtworkBlur.Light => 2,
                ArtworkBlur.Strong => 8,
                _ => 4
            };

            return new AnimatedBackdrop(
                data,
                codec,
                frameInfos,
                width,
                height,
                firstRow,
                pictureHeight,
                baseGradient,
                rowShow,
                rowAlpha,
                blurRadius);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            codec?.Dispose();
            data?.Dispose();
            return null;
        }
    }

    public byte[] InitialFullFrame(out int delayMs)
    {
        lock (_sync)
        {
            if (_disposed || !RenderFrameLocked(0))
            {
                delayMs = DefaultFrameMs;
                return _baseGradient;
            }

            _currentFrame = 0;
            delayMs = ClampFrameDuration(_frameInfos[0].Duration);

            var full = new byte[_baseGradient.Length];
            Buffer.BlockCopy(_baseGradient, 0, full, 0, full.Length);
            Buffer.BlockCopy(_bandOutput, 0, full, FirstRow * Width * BytesPerPixel, _bandOutput.Length);
            return full;
        }
    }

    public (byte[] BandPixels, int DelayMs)? AdvanceFrame()
    {
        lock (_sync)
        {
            if (_disposed || FrameCount <= 0)
            {
                return null;
            }

            var next = (_currentFrame + 1) % FrameCount;
            if (!RenderFrameLocked(next))
            {
                return null;
            }

            _currentFrame = next;
            return (_bandOutput, ClampFrameDuration(_frameInfos[next].Duration));
        }
    }

    private bool RenderFrameLocked(int frameIndex)
    {
        var info = _frameInfos[frameIndex];
        var previousFrame = _canvasFrame;

        if (frameIndex == 0 || info.RequiredFrame == -1)
        {
            _canvas.Erase(SKColors.Transparent);
        }
        else if (previousFrame >= 0 && previousFrame < _frameInfos.Length)
        {
            var prevDisposal = _frameInfos[previousFrame].DisposalMethod;
            if (prevDisposal == SKCodecAnimationDisposalMethod.RestorePrevious && _savedCanvas is not null)
            {
                var src = _savedCanvas.GetPixels();
                var dst = _canvas.GetPixels();
                if (src != IntPtr.Zero && dst != IntPtr.Zero)
                {
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)src, (void*)dst, _canvas.ByteCount, _canvas.ByteCount);
                    }
                }
            }
            else if (prevDisposal == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
            {
                _canvas.Erase(SKColors.Transparent);
            }
        }

        if (info.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
        {
            _savedCanvas ??= new SKBitmap(_canvas.Info);
            var src = _canvas.GetPixels();
            var dst = _savedCanvas.GetPixels();
            if (src != IntPtr.Zero && dst != IntPtr.Zero)
            {
                unsafe
                {
                    Buffer.MemoryCopy((void*)src, (void*)dst, _canvas.ByteCount, _canvas.ByteCount);
                }
            }
        }

        var priorFrame = info.RequiredFrame >= 0 && info.RequiredFrame == previousFrame
            ? info.RequiredFrame
            : -1;

        var result = _codec.GetPixels(_canvas.Info, _canvas.GetPixels(), new SKCodecOptions(frameIndex, priorFrame));
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return false;
        }

        _canvasFrame = frameIndex;

        // A new pixmap each frame, so it is disposed here rather than left to the finaliser.
        using var target = _scaled.PeekPixels();
        if (!_canvas.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear)))
        {
            return false;
        }

        var scaledPtr = _scaled.GetPixels();
        if (scaledPtr == IntPtr.Zero)
        {
            return false;
        }

        Marshal.Copy(scaledPtr, _bandOutput, 0, _bandOutput.Length);

        if (_blurRadius > 0)
        {
            Backdrops.ApplyBoxBlur(_bandOutput, Width, PictureHeight, _blurRadius);
        }

        var rowBytes = Width * BytesPerPixel;
        Parallel.For(0, PictureHeight, y =>
        {
            var show = _rowShow[y];
            var alpha = _rowAlpha[y];
            var keep = 1 - alpha;
            var bandRow = y * rowBytes;
            var gradRow = (FirstRow + y) * rowBytes;

            for (var x = 0; x < rowBytes; x += BytesPerPixel)
            {
                var s = bandRow + x;
                var g = gradRow + x;
                _bandOutput[s] = Backdrops.Round((_bandOutput[s] * keep + Backdrops.ShadeBlue * alpha) * show + _baseGradient[g] * (1 - show));
                _bandOutput[s + 1] = Backdrops.Round((_bandOutput[s + 1] * keep + Backdrops.ShadeGreen * alpha) * show + _baseGradient[g + 1] * (1 - show));
                _bandOutput[s + 2] = Backdrops.Round((_bandOutput[s + 2] * keep + Backdrops.ShadeRed * alpha) * show + _baseGradient[g + 2] * (1 - show));
                _bandOutput[s + 3] = 255;
            }
        });

        return true;
    }

    private static (int Width, int Height) CapSize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width <= MaxWidth && height <= MaxHeight)
        {
            return (width, height);
        }

        var scale = Math.Min((double)MaxWidth / width, (double)MaxHeight / height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _scaled.Dispose();
            _savedCanvas?.Dispose();
            _canvas.Dispose();
            _codec.Dispose();
            _data.Dispose();
        }
    }
}
