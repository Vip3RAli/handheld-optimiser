using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>
/// Decodes local .mp4 trailer files on a dedicated background thread using Windows Media Foundation
/// (<c>IMFSourceReader</c>) and double-buffers BGRA frames for VSync-locked presentation on a
/// <see cref="WriteableBitmap"/>. Avoids WPF <c>MediaElement</c> (<c>wmp.dll</c>) frame-rate throttling
/// on fragmented MP4 streams.
/// </summary>
internal sealed class TrailerBackdrop : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfSourceReaderFirstVideoStream = 0xFFFFFFFC;
    private const uint MfSourceReaderfEndOfStream = 2;
    private const double DropThresholdSeconds = 0.035;

    private static readonly Guid MfSourceReaderEnableVideoProcessing = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");

    private readonly object _sync = new();
    private readonly CancellationTokenSource _cts = new();
    private byte[] _decodeBuffer;
    private byte[] _readyBuffer;
    private byte[] _presentBuffer;
    private readonly ManualResetEventSlim _playing = new(true);
    private bool _hasNewFrame;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }

    private TrailerBackdrop(int width, int height, byte[] initialFrame)
    {
        Width = width;
        Height = height;
        var byteCount = width * height * 4;
        _decodeBuffer = new byte[byteCount];
        _readyBuffer = initialFrame;
        _presentBuffer = new byte[byteCount];
    }

    internal static (int AbsStride, bool BottomUp) ComputeRowCopyLayout(int width, int rawStride)
    {
        if (rawStride == 0)
        {
            return (width * 4, false);
        }

        return rawStride < 0
            ? (-rawStride, true)
            : (rawStride, false);
    }

    internal static bool ShouldDropFrame(double frameTimeSec, double elapsedSec) =>
        elapsedSec - frameTimeSec > DropThresholdSeconds;

    /// <summary>
    /// Opens <paramref name="path"/> on a dedicated background decode thread, decodes the first frame,
    /// and returns a running <see cref="TrailerBackdrop"/>, or null if decoding fails.
    /// </summary>
    public static TrailerBackdrop? Open(string path)
    {
        var ready = new TaskCompletionSource<TrailerBackdrop?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunDecodeLoop(path, ready))
        {
            IsBackground = true,
            Name = "TrailerDecoder"
        };
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>Copies the initial decoded frame into <paramref name="target"/> on the UI thread.</summary>
    public void CopyInitialFrame(WriteableBitmap target)
    {
        lock (_sync)
        {
            Buffer.BlockCopy(_readyBuffer, 0, _presentBuffer, 0, _presentBuffer.Length);
            _hasNewFrame = false;
        }

        WriteToBitmap(target, _presentBuffer);
    }

    /// <summary>
    /// Copies the latest decoded frame into <paramref name="target"/> if a new frame is ready.
    /// Called from <see cref="System.Windows.Media.CompositionTarget.Rendering"/>.
    /// </summary>
    public bool TryCopyLatestFrame(WriteableBitmap target)
    {
        lock (_sync)
        {
            if (_disposed || !_hasNewFrame)
            {
                return false;
            }

            (_readyBuffer, _presentBuffer) = (_presentBuffer, _readyBuffer);
            _hasNewFrame = false;
        }

        WriteToBitmap(target, _presentBuffer);
        return true;
    }

    /// <summary>Holds the trailer where it is. The decoder waits, using no processor, until <see cref="Resume"/>.</summary>
    public void Pause() => _playing.Reset();

    /// <summary>Carries on from where <see cref="Pause"/> held it.</summary>
    public void Resume() => _playing.Set();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _cts.Cancel();
    }

    private void PushDecodedFrame(int byteCount)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            (_decodeBuffer, _readyBuffer) = (_readyBuffer, _decodeBuffer);
            _hasNewFrame = true;
        }
    }

    private unsafe void WriteToBitmap(WriteableBitmap target, byte[] pixels)
    {
        target.Lock();
        try
        {
            var destSize = target.BackBufferStride * Height;
            var copyBytes = Math.Min(pixels.Length, destSize);
            fixed (byte* src = pixels)
            {
                Buffer.MemoryCopy(src, (void*)target.BackBuffer, destSize, copyBytes);
            }

            target.AddDirtyRect(new Int32Rect(0, 0, Width, Height));
        }
        finally
        {
            target.Unlock();
        }
    }

    private static void RunDecodeLoop(string path, TaskCompletionSource<TrailerBackdrop?> ready)
    {
        var mfStarted = false;
        var attrsPtr = IntPtr.Zero;
        var readerPtr = IntPtr.Zero;
        var mtPtr = IntPtr.Zero;
        var curMtPtr = IntPtr.Zero;
        TrailerBackdrop? instance = null;

        // The wrappers below are released before MFShutdown, so the reader and its file are gone by then.
        var wrappers = new List<object>(4);

        try
        {
            if (MFStartup(MfVersion, 0) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            mfStarted = true;

            if (MFCreateAttributes(out attrsPtr, 1) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var attrs = (IMFAttributes)Marshal.GetObjectForIUnknown(attrsPtr);
            wrappers.Add(attrs);
            var enableVp = MfSourceReaderEnableVideoProcessing;
            attrs.SetUINT32(ref enableVp, 1);

            if (MFCreateSourceReaderFromURL(path, attrsPtr, out readerPtr) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var reader = (IMFSourceReader)Marshal.GetObjectForIUnknown(readerPtr);
            wrappers.Add(reader);

            if (MFCreateMediaType(out mtPtr) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var mt = (IMFAttributes)Marshal.GetObjectForIUnknown(mtPtr);
            wrappers.Add(mt);
            var kMaj = MfMtMajorType;
            var vMaj = MfMediaTypeVideo;
            var kSub = MfMtSubtype;
            var vSub = MfVideoFormatRgb32;
            mt.SetGUID(ref kMaj, ref vMaj);
            mt.SetGUID(ref kSub, ref vSub);

            if (reader.SetCurrentMediaType(MfSourceReaderFirstVideoStream, IntPtr.Zero, mtPtr) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            if (reader.GetCurrentMediaType(MfSourceReaderFirstVideoStream, out curMtPtr) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var curMt = (IMFAttributes)Marshal.GetObjectForIUnknown(curMtPtr);
            wrappers.Add(curMt);
            var kFs = MfMtFrameSize;
            if (curMt.GetUINT64(ref kFs, out var frameSize) < 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var width = (int)(frameSize >> 32);
            var height = (int)(frameSize & 0xFFFFFFFF);
            if (width <= 0 || height <= 0)
            {
                ready.TrySetResult(null);
                return;
            }

            var kStride = MfMtDefaultStride;
            var rawStride = curMt.GetUINT32(ref kStride, out var strideU) >= 0 ? unchecked((int)strideU) : width * 4;
            var (absStride, bottomUp) = ComputeRowCopyLayout(width, rawStride);

            var initialPixels = new byte[width * height * 4];
            if (!ReadFirstFrame(reader, width, height, absStride, bottomUp, initialPixels, out var firstTs))
            {
                ready.TrySetResult(null);
                return;
            }

            instance = new TrailerBackdrop(width, height, initialPixels);
            Program.Log($"Playing a trailer at {width}x{height}");
            ready.TrySetResult(instance);

            var clock = Stopwatch.StartNew();
            var loopFirstTs = firstTs;
            var token = instance._cts.Token;

            while (!token.IsCancellationRequested)
            {
                if (!instance._playing.IsSet)
                {
                    try
                    {
                        instance._playing.Wait(token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    // The clock ran on while the trailer was held, so it is timed again from the next frame.
                    loopFirstTs = -1;
                }

                var hr = reader.ReadSample(MfSourceReaderFirstVideoStream, 0, out _, out var streamFlags, out var ts, out var samplePtr);
                if (hr < 0)
                {
                    break;
                }

                if ((streamFlags & MfSourceReaderfEndOfStream) != 0)
                {
                    if (samplePtr != IntPtr.Zero)
                    {
                        Marshal.Release(samplePtr);
                    }

                    var gNull = Guid.Empty;
                    var pvZero = new PropVariant { vt = 20, hVal = 0 };
                    if (reader.SetCurrentPosition(ref gNull, ref pvZero) < 0)
                    {
                        break;
                    }

                    loopFirstTs = -1;
                    clock.Restart();
                    continue;
                }

                if (samplePtr == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    if (loopFirstTs < 0)
                    {
                        loopFirstTs = ts;
                        clock.Restart();
                    }

                    var frameTimeSec = (ts - loopFirstTs) / 10_000_000.0;
                    var elapsedSec = clock.Elapsed.TotalSeconds;
                    if (ShouldDropFrame(frameTimeSec, elapsedSec))
                    {
                        continue;
                    }

                    if (CopySampleToBuffer(samplePtr, width, height, absStride, bottomUp, instance._decodeBuffer))
                    {
                        instance.PushDecodedFrame(instance._decodeBuffer.Length);
                    }

                    var waitMs = (int)((frameTimeSec - clock.Elapsed.TotalSeconds) * 1000.0);
                    if (waitMs > 1)
                    {
                        token.WaitHandle.WaitOne(waitMs);
                    }
                }
                finally
                {
                    Marshal.Release(samplePtr);
                }
            }
        }
        catch (Exception ex)
        {
            Program.Log($"TrailerBackdrop decode error: {ex.Message}");
            ready.TrySetResult(null);
        }
        finally
        {
            instance?._cts.Dispose();
            foreach (var wrapper in wrappers)
            {
                Marshal.ReleaseComObject(wrapper);
            }

            if (curMtPtr != IntPtr.Zero) Marshal.Release(curMtPtr);
            if (mtPtr != IntPtr.Zero) Marshal.Release(mtPtr);
            if (readerPtr != IntPtr.Zero) Marshal.Release(readerPtr);
            if (attrsPtr != IntPtr.Zero) Marshal.Release(attrsPtr);
            if (mfStarted) MFShutdown();
        }
    }

    private static bool ReadFirstFrame(
        IMFSourceReader reader,
        int width,
        int height,
        int absStride,
        bool bottomUp,
        byte[] destination,
        out long firstTs)
    {
        firstTs = 0;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var hr = reader.ReadSample(MfSourceReaderFirstVideoStream, 0, out _, out var streamFlags, out var ts, out var samplePtr);
            if (hr < 0 || (streamFlags & MfSourceReaderfEndOfStream) != 0)
            {
                if (samplePtr != IntPtr.Zero) Marshal.Release(samplePtr);
                return false;
            }

            if (samplePtr == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (CopySampleToBuffer(samplePtr, width, height, absStride, bottomUp, destination))
                {
                    firstTs = ts;
                    return true;
                }
            }
            finally
            {
                Marshal.Release(samplePtr);
            }
        }

        return false;
    }

    private static bool CopySampleToBuffer(
        IntPtr samplePtr,
        int width,
        int height,
        int absStride,
        bool bottomUp,
        byte[] destination)
    {
        // Each wrapper made here holds a reference to a decoded frame of a few megabytes. Left to the
        // garbage collector, which cannot see that memory, they piled up to 10 GB within a minute of
        // playing, so both are released as soon as the frame is copied.
        var sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePtr);
        IMFMediaBuffer? mediaBuffer = null;
        var bufferPtr = IntPtr.Zero;

        try
        {
            if (sample.ConvertToContiguousBuffer(out bufferPtr) < 0 || bufferPtr == IntPtr.Zero)
            {
                return false;
            }

            mediaBuffer = (IMFMediaBuffer)Marshal.GetObjectForIUnknown(bufferPtr);
            if (mediaBuffer.Lock(out var dataPtr, out _, out var currentLength) < 0 || dataPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var rowBytes = width * 4;
                if ((long)absStride * height > currentLength)
                {
                    return false;
                }

                if (!bottomUp && absStride == rowBytes)
                {
                    Marshal.Copy(dataPtr, destination, 0, rowBytes * height);
                    return true;
                }

                for (var y = 0; y < height; y++)
                {
                    var srcRow = bottomUp ? (height - 1 - y) : y;
                    Marshal.Copy(IntPtr.Add(dataPtr, srcRow * absStride), destination, y * rowBytes, rowBytes);
                }

                return true;
            }
            finally
            {
                mediaBuffer.Unlock();
            }
        }
        finally
        {
            if (mediaBuffer is not null)
            {
                Marshal.ReleaseComObject(mediaBuffer);
            }

            if (bufferPtr != IntPtr.Zero)
            {
                Marshal.Release(bufferPtr);
            }

            Marshal.ReleaseComObject(sample);
        }
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IntPtr attributes, uint initialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IntPtr mediaType);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr sourceReader);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
    }

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        int GetItem(ref Guid guidKey, IntPtr pValue);
        int GetItemType(ref Guid guidKey, out int pType);
        int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        int GetUINT32(ref Guid guidKey, out uint punValue);
        int GetUINT64(ref Guid guidKey, out ulong punValue);
        int GetDouble(ref Guid guidKey, out double pfValue);
        int GetGUID(ref Guid guidKey, out Guid pguidValue);
        int GetStringLength(ref Guid guidKey, out uint pcchLength);
        int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        int SetItem(ref Guid guidKey, IntPtr value);
        int DeleteItem(ref Guid guidKey);
        int DeleteAllItems();
        int SetUINT32(ref Guid guidKey, uint unValue);
        int SetUINT64(ref Guid guidKey, ulong unValue);
        int SetDouble(ref Guid guidKey, double fValue);
        int SetGUID(ref Guid guidKey, ref Guid guidValue);
        int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        int LockStore();
        int UnlockStore();
        int GetCount(out uint pcItems);
        int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IntPtr ppMediaType);
        int GetCurrentMediaType(uint dwStreamIndex, out IntPtr ppMediaType);
        int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IntPtr pMediaType);
        int SetCurrentPosition(ref Guid guidTimeFormat, ref PropVariant varPosition);
        int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IntPtr ppSample);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        // IMFAttributes (30 methods)
        int GetItem(ref Guid guidKey, IntPtr pValue);
        int GetItemType(ref Guid guidKey, out int pType);
        int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        int GetUINT32(ref Guid guidKey, out uint punValue);
        int GetUINT64(ref Guid guidKey, out ulong punValue);
        int GetDouble(ref Guid guidKey, out double pfValue);
        int GetGUID(ref Guid guidKey, out Guid pguidValue);
        int GetStringLength(ref Guid guidKey, out uint pcchLength);
        int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        int SetItem(ref Guid guidKey, IntPtr value);
        int DeleteItem(ref Guid guidKey);
        int DeleteAllItems();
        int SetUINT32(ref Guid guidKey, uint unValue);
        int SetUINT64(ref Guid guidKey, ulong unValue);
        int SetDouble(ref Guid guidKey, double fValue);
        int SetGUID(ref Guid guidKey, ref Guid guidValue);
        int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        int LockStore();
        int UnlockStore();
        int GetCount(out uint pcItems);
        int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        int CopyAllItems(IMFAttributes pDest);

        // IMFSample methods
        int GetSampleFlags(out uint pdwSampleFlags);
        int SetSampleFlags(uint dwSampleFlags);
        int GetSampleTime(out long phnsSampleTime);
        int SetSampleTime(long hnsSampleTime);
        int GetSampleDuration(out long phnsSampleDuration);
        int SetSampleDuration(long hnsSampleDuration);
        int GetBufferCount(out uint pdwBufferCount);
        int GetBufferByIndex(uint dwIndex, out IntPtr ppBuffer);
        int ConvertToContiguousBuffer(out IntPtr ppBuffer);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        int Unlock();
        int GetCurrentLength(out uint pcbCurrentLength);
        int SetCurrentLength(uint cbCurrentLength);
        int GetMaxLength(out uint pcbMaxLength);
    }
}
