using System.Runtime.InteropServices;

namespace SnapCraft.Services.Recording;

/// <summary>
/// Zero-dependency WASAPI audio capturer &amp; real-time mixer.
/// Supports System Loopback (eRender + AUDCLNT_STREAMFLAGS_LOOPBACK) and Microphone (eCapture),
/// converting both to 48kHz stereo 16-bit signed PCM synchronized to the recording clock.
/// </summary>
public sealed class WasapiAudioMixer : IDisposable
{
    private const int TargetSampleRate = 48000;
    private const int TargetChannels = 2;
    private const int ChunkFrames = 960; // 20 ms at 48kHz -> 3840 bytes per mixed chunk

    private readonly Func<long> _getActiveTimestampHns;
    private readonly Func<bool> _isPaused;
    private readonly Action<byte[], int, long> _onPcmChunk;

    private CaptureSource? _systemSource;
    private CaptureSource? _micSource;
    private Thread? _mixThread;
    private volatile bool _running;
    private bool _disposed;

    public bool HasActiveAudio { get; private set; }
    public float CurrentPeakLevel { get; private set; }

    public WasapiAudioMixer(
        bool captureSystemAudio,
        bool captureMicrophone,
        Func<long> getActiveTimestampHns,
        Func<bool> isPaused,
        Action<byte[], int, long> onPcmChunk)
    {
        _getActiveTimestampHns = getActiveTimestampHns;
        _isPaused = isPaused;
        _onPcmChunk = onPcmChunk;

        if (captureSystemAudio)
        {
            _systemSource = TryCreateSource(EDataFlow.eRender, loopback: true);
        }
        if (captureMicrophone)
        {
            _micSource = TryCreateSource(EDataFlow.eCapture, loopback: false);
        }

        HasActiveAudio = _systemSource is not null || _micSource is not null;
    }

    public void Start()
    {
        if (!HasActiveAudio || _running) return;
        _running = true;
        _systemSource?.Start();
        _micSource?.Start();

        _mixThread = new Thread(MixLoop)
        {
            IsBackground = true,
            Name = "SnapCraft.WasapiAudioMixer",
            Priority = ThreadPriority.AboveNormal
        };
        _mixThread.SetApartmentState(ApartmentState.MTA);
        _mixThread.Start();
    }

    public void Stop()
    {
        _running = false;
        _mixThread?.Join(1500);
        _mixThread = null;
        _systemSource?.Stop();
        _micSource?.Stop();
    }

    private void MixLoop()
    {
        float[] sysBuf = new float[ChunkFrames * TargetChannels];
        float[] micBuf = new float[ChunkFrames * TargetChannels];
        byte[] outBytes = new byte[ChunkFrames * TargetChannels * 2];

        long nextChunkTimeHns = 0;
        const long chunkDurationHns = 200_000; // 20 ms

        while (_running)
        {
            // Always drain WASAPI ring buffers even while paused so no stale audio builds up
            int sysCount = _systemSource?.ReadStereo48k(sysBuf, ChunkFrames) ?? 0;
            int micCount = _micSource?.ReadStereo48k(micBuf, ChunkFrames) ?? 0;

            if (_isPaused())
            {
                CurrentPeakLevel = 0f;
                Thread.Sleep(15);
                continue;
            }

            long nowHns = _getActiveTimestampHns();
            if (nowHns < nextChunkTimeHns)
            {
                Thread.Sleep(5);
                continue;
            }

            // Produce a 20ms mixed stereo 16-bit PCM chunk
            float peak = 0f;
            int samples = ChunkFrames * TargetChannels;
            for (int i = 0; i < samples; i++)
            {
                float s = (i < sysCount * 2 ? sysBuf[i] : 0f) + (i < micCount * 2 ? micBuf[i] : 0f);
                if (s > 1f) s = 1f;
                else if (s < -1f) s = -1f;

                float abs = s < 0 ? -s : s;
                if (abs > peak) peak = abs;

                short pcm = (short)(s * 32767f);
                outBytes[i * 2] = (byte)(pcm & 0xFF);
                outBytes[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
            }

            CurrentPeakLevel = peak;

            try
            {
                _onPcmChunk(outBytes, outBytes.Length, nextChunkTimeHns);
            }
            catch
            {
                // Writer may have finalized during stop
            }

            nextChunkTimeHns += chunkDurationHns;
            if (nowHns - nextChunkTimeHns > 2_000_000) // Re-sync if drifted >200ms
            {
                nextChunkTimeHns = nowHns;
            }
        }
    }

    private static CaptureSource? TryCreateSource(EDataFlow flow, bool loopback)
    {
        try
        {
            return new CaptureSource(flow, loopback);
        }
        catch
        {
            // Device unavailable (e.g. no microphone plugged in or RDP virtual audio disabled)
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _systemSource?.Dispose();
        _micSource?.Dispose();
        _systemSource = null;
        _micSource = null;
    }

    // ---- Individual WASAPI Capture Source ----

    private sealed class CaptureSource : IDisposable
    {
        private const uint AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private const ushort WAVE_FORMAT_PCM = 1;
        private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
        private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

        private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

        private readonly IMMDevice _device;
        private readonly IAudioClient _audioClient;
        private readonly IAudioCaptureClient _captureClient;
        private readonly int _srcSampleRate;
        private readonly int _srcChannels;
        private readonly int _srcBitsPerSample;
        private readonly bool _isFloat;

        // Ring buffer of resampled stereo 48kHz floats
        private readonly float[] _ring = new float[TargetSampleRate * TargetChannels]; // 1 sec capacity
        private int _ringHead;
        private int _ringTail;
        private int _ringCount;
        private bool _started;
        private bool _disposed;

        public CaptureSource(EDataFlow flow, bool loopback)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            try
            {
                CheckHr(enumerator.GetDefaultAudioEndpoint(flow, ERole.eConsole, out _device));
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }

            CheckHr(_device.Activate(IID_IAudioClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj));
            _audioClient = (IAudioClient)clientObj;

            CheckHr(_audioClient.GetMixFormat(out IntPtr mixFormatPtr));
            try
            {
                var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(mixFormatPtr);
                _srcSampleRate = (int)fmt.nSamplesPerSec;
                _srcChannels = fmt.nChannels;
                _srcBitsPerSample = fmt.wBitsPerSample;

                if (fmt.wFormatTag == WAVE_FORMAT_IEEE_FLOAT)
                {
                    _isFloat = true;
                }
                else if (fmt.wFormatTag == WAVE_FORMAT_EXTENSIBLE && fmt.cbSize >= 22)
                {
                    var subFormat = Marshal.PtrToStructure<Guid>(mixFormatPtr + Marshal.SizeOf<WAVEFORMATEX>() + 6);
                    _isFloat = subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }
                else
                {
                    _isFloat = false;
                }

                uint flags = loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
                CheckHr(_audioClient.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 500_000 /* 50ms */, 0, mixFormatPtr, IntPtr.Zero));
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixFormatPtr);
            }

            CheckHr(_audioClient.GetService(IID_IAudioCaptureClient, out object capObj));
            _captureClient = (IAudioCaptureClient)capObj;
        }

        public void Start()
        {
            if (_started || _disposed) return;
            if (_audioClient.Start() >= 0) _started = true;
        }

        public void Stop()
        {
            if (!_started || _disposed) return;
            _started = false;
            try { _audioClient.Stop(); } catch { }
        }

        public int ReadStereo48k(float[] dstInterleaved, int maxFrames)
        {
            PumpDeviceBuffers();

            int availableFrames = _ringCount / 2;
            int takeFrames = Math.Min(maxFrames, availableFrames);
            for (int i = 0; i < takeFrames * 2; i++)
            {
                dstInterleaved[i] = _ring[_ringHead];
                _ringHead = (_ringHead + 1) % _ring.Length;
                _ringCount--;
            }
            return takeFrames;
        }

        private unsafe void PumpDeviceBuffers()
        {
            if (!_started || _disposed) return;

            while (_captureClient.GetNextPacketSize(out uint packetFrames) >= 0 && packetFrames > 0)
            {
                if (_captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _) < 0)
                    break;

                try
                {
                    bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                    int inFrames = (int)numFrames;
                    int outFrames = _srcSampleRate == TargetSampleRate
                        ? inFrames
                        : Math.Max(1, (int)Math.Round((double)inFrames * TargetSampleRate / _srcSampleRate));

                    for (int o = 0; o < outFrames; o++)
                    {
                        float l = 0f, r = 0f;
                        if (!silent)
                        {
                            int srcIdx = _srcSampleRate == TargetSampleRate
                                ? o
                                : Math.Min(inFrames - 1, (int)((long)o * _srcSampleRate / TargetSampleRate));

                            ReadStereoSample(dataPtr, srcIdx, out l, out r);
                        }
                        PushStereoSample(l, r);
                    }
                }
                finally
                {
                    _captureClient.ReleaseBuffer(numFrames);
                }
            }
        }

        private unsafe void ReadStereoSample(IntPtr dataPtr, int frameIndex, out float left, out float right)
        {
            if (_isFloat && _srcBitsPerSample == 32)
            {
                float* fptr = (float*)dataPtr + frameIndex * _srcChannels;
                left = fptr[0];
                right = _srcChannels >= 2 ? fptr[1] : left;
            }
            else if (_srcBitsPerSample == 16)
            {
                short* sptr = (short*)dataPtr + frameIndex * _srcChannels;
                left = sptr[0] / 32768f;
                right = _srcChannels >= 2 ? sptr[1] / 32768f : left;
            }
            else
            {
                left = 0f;
                right = 0f;
            }
        }

        private void PushStereoSample(float l, float r)
        {
            if (_ringCount + 2 > _ring.Length)
            {
                // Drop oldest frame on overflow
                _ringHead = (_ringHead + 2) % _ring.Length;
                _ringCount -= 2;
            }
            _ring[_ringTail] = l;
            _ringTail = (_ringTail + 1) % _ring.Length;
            _ring[_ringTail] = r;
            _ringTail = (_ringTail + 1) % _ring.Length;
            _ringCount += 2;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            Marshal.ReleaseComObject(_captureClient);
            Marshal.ReleaseComObject(_audioClient);
            Marshal.ReleaseComObject(_device);
        }

        private static void CheckHr(int hr)
        {
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }
    }

    // ---- Native Core Audio COM Declarations ----

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(uint shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(uint shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(in Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
