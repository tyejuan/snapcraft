using System.Runtime.InteropServices;

namespace SnapCraft.Services.Recording;

/// <summary>
/// Zero-dependency Windows Media Foundation MP4 (H.264 + optional AAC) writer using IMFSinkWriter.
/// Automatically uses hardware H.264 encoders (NVENC/QSV/AMF) when available and falls back to software.
/// </summary>
public sealed class MediaFoundationMp4Writer : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 1;

    // Media Foundation GUIDs
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly object _sync = new();
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly long _frameDurationHns;
    private readonly bool _hasAudio;

    private IMFSinkWriter? _writer;
    private int _videoStreamIndex;
    private int _audioStreamIndex = -1;
    private bool _mfStarted;
    private bool _finalized;
    private bool _disposed;

    public int EncodedWidth => _width;
    public int EncodedHeight => _height;

    public MediaFoundationMp4Writer(string outputPath, int width, int height, int fps, int videoBitrateBps, bool enableAudio)
    {
        // H.264 requires even dimensions
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _stride = _width * 4;
        _frameDurationHns = 10_000_000L / Math.Clamp(fps, 1, 120);
        _hasAudio = enableAudio;

        CheckHr(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET), "MFStartup");
        _mfStarted = true;

        try
        {
            CheckHr(MFCreateAttributes(out var attrs, 1), "MFCreateAttributes");
            try
            {
                attrs.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                CheckHr(MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attrs, out _writer), "MFCreateSinkWriterFromURL");
            }
            finally
            {
                Marshal.ReleaseComObject(attrs);
            }

            ConfigureVideoStream(fps, videoBitrateBps);
            if (_hasAudio)
            {
                ConfigureAudioStream();
            }

            CheckHr(_writer!.BeginWriting(), "IMFSinkWriter.BeginWriting");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ConfigureVideoStream(int fps, int bitrateBps)
    {
        // Output: H.264
        CheckHr(MFCreateMediaType(out var outType), "MFCreateMediaType(videoOut)");
        try
        {
            CheckHr(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "videoOut.MajorType");
            CheckHr(outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264), "videoOut.SubType");
            CheckHr(outType.SetUINT32(MF_MT_AVG_BITRATE, (uint)bitrateBps), "videoOut.Bitrate");
            CheckHr(outType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "videoOut.InterlaceMode"); // Progressive
            CheckHr(outType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)_width, (uint)_height)), "videoOut.FrameSize");
            CheckHr(outType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64((uint)fps, 1)), "videoOut.FrameRate");
            CheckHr(outType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1)), "videoOut.PAR");

            CheckHr(_writer!.AddStream(outType, out _videoStreamIndex), "AddStream(video)");
        }
        finally
        {
            Marshal.ReleaseComObject(outType);
        }

        // Input: RGB32 (top-down via positive default stride)
        CheckHr(MFCreateMediaType(out var inType), "MFCreateMediaType(videoIn)");
        try
        {
            CheckHr(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "videoIn.MajorType");
            CheckHr(inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32), "videoIn.SubType");
            CheckHr(inType.SetUINT32(MF_MT_INTERLACE_MODE, 2), "videoIn.InterlaceMode");
            CheckHr(inType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)_width, (uint)_height)), "videoIn.FrameSize");
            CheckHr(inType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64((uint)fps, 1)), "videoIn.FrameRate");
            CheckHr(inType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1)), "videoIn.PAR");
            CheckHr(inType.SetUINT32(MF_MT_DEFAULT_STRIDE, (uint)_stride), "videoIn.Stride");

            CheckHr(_writer!.SetInputMediaType(_videoStreamIndex, inType, null), "SetInputMediaType(video)");
        }
        finally
        {
            Marshal.ReleaseComObject(inType);
        }
    }

    private void ConfigureAudioStream()
    {
        const uint sampleRate = 48000;
        const uint channels = 2;
        const uint bitsPerSample = 16;
        const uint blockAlign = channels * (bitsPerSample / 8);

        // Output: AAC 192 kbps
        CheckHr(MFCreateMediaType(out var outType), "MFCreateMediaType(audioOut)");
        try
        {
            CheckHr(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "audioOut.MajorType");
            CheckHr(outType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC), "audioOut.SubType");
            CheckHr(outType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bitsPerSample), "audioOut.Bits");
            CheckHr(outType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "audioOut.SampleRate");
            CheckHr(outType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "audioOut.Channels");
            CheckHr(outType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000), "audioOut.AvgBytesPerSec"); // 192 kbps
            CheckHr(outType.SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0), "audioOut.PayloadType"); // Raw AAC frames

            CheckHr(_writer!.AddStream(outType, out _audioStreamIndex), "AddStream(audio)");
        }
        finally
        {
            Marshal.ReleaseComObject(outType);
        }

        // Input: PCM 48kHz stereo 16-bit
        CheckHr(MFCreateMediaType(out var inType), "MFCreateMediaType(audioIn)");
        try
        {
            CheckHr(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio), "audioIn.MajorType");
            CheckHr(inType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM), "audioIn.SubType");
            CheckHr(inType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, bitsPerSample), "audioIn.Bits");
            CheckHr(inType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "audioIn.SampleRate");
            CheckHr(inType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, channels), "audioIn.Channels");
            CheckHr(inType.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign), "audioIn.BlockAlign");
            CheckHr(inType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * blockAlign), "audioIn.AvgBytesPerSec");

            CheckHr(_writer!.SetInputMediaType(_audioStreamIndex, inType, null), "SetInputMediaType(audio)");
        }
        finally
        {
            Marshal.ReleaseComObject(inType);
        }
    }

    /// <summary>
    /// Writes a top-down 32bpp BGRA frame to the H.264 stream.
    /// </summary>
    public void WriteVideoFrame(byte[] bgraTopDown, int srcStride, long timestampHns, long durationHns = 0)
    {
        lock (_sync)
        {
            if (_disposed || _finalized || _writer is null) return;

            int cbBuffer = _stride * _height;
            CheckHr(MFCreateMemoryBuffer((uint)cbBuffer, out var buffer), "MFCreateMemoryBuffer(video)");
            try
            {
                CheckHr(buffer.Lock(out IntPtr dstPtr, out _, out _), "IMFMediaBuffer.Lock");
                try
                {
                    if (srcStride == _stride)
                    {
                        Marshal.Copy(bgraTopDown, 0, dstPtr, cbBuffer);
                    }
                    else
                    {
                        for (int y = 0; y < _height; y++)
                        {
                            Marshal.Copy(bgraTopDown, y * srcStride, dstPtr + y * _stride, _stride);
                        }
                    }
                }
                finally
                {
                    buffer.Unlock();
                }

                CheckHr(buffer.SetCurrentLength((uint)cbBuffer), "SetCurrentLength(video)");
                CheckHr(MFCreateSample(out var sample), "MFCreateSample(video)");
                try
                {
                    CheckHr(sample.AddBuffer(buffer), "AddBuffer(video)");
                    CheckHr(sample.SetSampleTime(timestampHns), "SetSampleTime(video)");
                    CheckHr(sample.SetSampleDuration(durationHns > 0 ? durationHns : _frameDurationHns), "SetSampleDuration(video)");
                    CheckHr(_writer.WriteSample(_videoStreamIndex, sample), "WriteSample(video)");
                }
                finally
                {
                    Marshal.ReleaseComObject(sample);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }
        }
    }

    /// <summary>
    /// Writes 48kHz stereo 16-bit PCM audio bytes to the AAC stream.
    /// </summary>
    public void WriteAudioPcm(byte[] pcmBytes, int byteCount, long timestampHns)
    {
        if (!_hasAudio || byteCount <= 0) return;

        lock (_sync)
        {
            if (_disposed || _finalized || _writer is null || _audioStreamIndex < 0) return;

            // 48000 Hz * 2 ch * 2 bytes = 192000 bytes/sec
            long durationHns = (long)byteCount * 10_000_000L / 192_000L;

            CheckHr(MFCreateMemoryBuffer((uint)byteCount, out var buffer), "MFCreateMemoryBuffer(audio)");
            try
            {
                CheckHr(buffer.Lock(out IntPtr dstPtr, out _, out _), "IMFMediaBuffer.Lock(audio)");
                try
                {
                    Marshal.Copy(pcmBytes, 0, dstPtr, byteCount);
                }
                finally
                {
                    buffer.Unlock();
                }

                CheckHr(buffer.SetCurrentLength((uint)byteCount), "SetCurrentLength(audio)");
                CheckHr(MFCreateSample(out var sample), "MFCreateSample(audio)");
                try
                {
                    CheckHr(sample.AddBuffer(buffer), "AddBuffer(audio)");
                    CheckHr(sample.SetSampleTime(timestampHns), "SetSampleTime(audio)");
                    CheckHr(sample.SetSampleDuration(durationHns), "SetSampleDuration(audio)");
                    CheckHr(_writer.WriteSample(_audioStreamIndex, sample), "WriteSample(audio)");
                }
                finally
                {
                    Marshal.ReleaseComObject(sample);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }
        }
    }

    public void FinalizeFile()
    {
        lock (_sync)
        {
            if (_finalized || _disposed || _writer is null) return;
            _finalized = true;
            _writer.Finalize_();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            if (_writer is not null)
            {
                if (!_finalized)
                {
                    try { _writer.Finalize_(); } catch { }
                    _finalized = true;
                }
                Marshal.ReleaseComObject(_writer);
                _writer = null;
            }

            if (_mfStarted)
            {
                _mfStarted = false;
                try { MFShutdown(); } catch { }
            }
        }
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private static void CheckHr(int hr, string op)
    {
        if (hr < 0)
        {
            throw new COMException($"Media Foundation {op} 失败 (0x{hr:X8})", hr);
        }
    }

    // ---- Native Media Foundation P/Invoke & COM Interfaces ----

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes? pAttributes,
        out IMFSinkWriter ppSinkWriter);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045FA593-8799-42b8-BC8D-8968C6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out int pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(int dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(int dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(int dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfSegment(int dwStreamIndex);
        [PreserveSig] int Flush(int dwStreamIndex);
        [PreserveSig] int Finalize_();
        [PreserveSig] int GetServiceForStream(int dwStreamIndex, in Guid guidService, in Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetStatistics(int dwStreamIndex, IntPtr pStats);
    }
}
