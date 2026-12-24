using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services.Recording;

public sealed record RecordingProgress(TimeSpan Elapsed, int FrameCount, long EstimatedBytes, float AudioPeak);

/// <summary>
/// Manages an active screen recording session (MP4 H.264+AAC or GIF89a) using a pre-allocated
/// top-down DIBSection (zero per-frame Bitmap GC) + Media Foundation / GifWriter + WASAPI audio.
/// </summary>
public sealed class ScreenRecordingSession : IDisposable
{
    private readonly RecordingOptions _options;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;

    private readonly Stopwatch _activeClock = new();
    private Thread? _videoThread;
    private MediaFoundationMp4Writer? _mp4Writer;
    private GifWriter? _gifWriter;
    private WasapiAudioMixer? _audioMixer;

    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private volatile bool _cancelled;
    private int _frameCount;
    private bool _disposed;

    public string OutputPath => _options.OutputPath;
    public bool IsPaused => _isPaused;
    public bool HasAudio => _audioMixer?.HasActiveAudio == true;

    public event Action<RecordingProgress>? ProgressUpdated;
    public event Action<Exception>? RecordingFailed;

    public ScreenRecordingSession(RecordingOptions options)
    {
        _options = options;
        _width = options.Format == RecordingFormat.Mp4
            ? Math.Max(2, options.CaptureRect.Width & ~1)
            : Math.Max(2, options.CaptureRect.Width);
        _height = options.Format == RecordingFormat.Mp4
            ? Math.Max(2, options.CaptureRect.Height & ~1)
            : Math.Max(2, options.CaptureRect.Height);
        _stride = _width * 4;
    }

    public void Start()
    {
        if (_isRunning) return;

        Directory.CreateDirectory(Path.GetDirectoryName(_options.OutputPath)!);

        using var initDone = new ManualResetEventSlim(false);
        Exception? initError = null;

        _isRunning = true;
        _isPaused = false;

        _videoThread = new Thread(() => CaptureLoop(initDone, ex => initError = ex))
        {
            IsBackground = true,
            Name = "SnapCraft.ScreenRecorder",
            Priority = ThreadPriority.AboveNormal
        };
        _videoThread.SetApartmentState(ApartmentState.MTA);
        _videoThread.Start();

        initDone.Wait();
        if (initError is not null)
        {
            _isRunning = false;
            _videoThread.Join(2000);
            _videoThread = null;
            throw initError;
        }
    }

    public void Pause()
    {
        if (!_isRunning || _isPaused) return;
        _isPaused = true;
        _activeClock.Stop();
    }

    public void Resume()
    {
        if (!_isRunning || !_isPaused) return;
        _activeClock.Start();
        _isPaused = false;
    }

    public string? StopAndFinalize(bool discard = false)
    {
        _cancelled = discard;
        _isRunning = false;
        _activeClock.Stop();

        _videoThread?.Join(5000);
        _videoThread = null;

        if (discard)
        {
            try { if (File.Exists(_options.OutputPath)) File.Delete(_options.OutputPath); } catch { }
            return null;
        }

        return File.Exists(_options.OutputPath) ? _options.OutputPath : null;
    }

    private void CaptureLoop(ManualResetEventSlim initDone, Action<Exception> setInitError)
    {
        IntPtr hdcScreen = IntPtr.Zero;
        IntPtr hdcMem = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;
        IntPtr pBits = IntPtr.Zero;
        bool initialized = false;

        try
        {
            // Create all COM objects (WASAPI + Media Foundation) strictly inside MTA
            if (_options.Format == RecordingFormat.Mp4)
            {
                if (_options.CaptureSystemAudio || _options.CaptureMicrophone)
                {
                    _audioMixer = new WasapiAudioMixer(
                        _options.CaptureSystemAudio,
                        _options.CaptureMicrophone,
                        () => _activeClock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency,
                        () => _isPaused,
                        (pcm, count, tsHns) => _mp4Writer?.WriteAudioPcm(pcm, count, tsHns));
                }

                int bitrate = _options.ComputeTargetBitrateBps(_width, _height);
                _mp4Writer = new MediaFoundationMp4Writer(
                    _options.OutputPath,
                    _width,
                    _height,
                    Math.Clamp(_options.Fps, 10, 60),
                    bitrate,
                    enableAudio: _audioMixer?.HasActiveAudio == true);
            }
            else
            {
                _gifWriter = new GifWriter(_options.OutputPath, _width, _height, maxWidth: 960);
            }

            hdcScreen = Win32.GetDC(IntPtr.Zero);
            hdcMem = Win32.CreateCompatibleDC(hdcScreen);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = _width,
                    biHeight = -_height, // Negative height => top-down 32bpp BGRA DIBSection
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32.BI_RGB,
                    biSizeImage = (uint)(_stride * _height)
                }
            };

            hDib = CreateDIBSection(hdcMem, ref bmi, 0 /* DIB_RGB_COLORS */, out pBits, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || pBits == IntPtr.Zero)
                throw new InvalidOperationException("无法创建录屏 DIB 缓冲区。");

            hOld = Win32.SelectObject(hdcMem, hDib);

            _activeClock.Restart();
            _audioMixer?.Start();
            initialized = true;
            initDone.Set();

            byte[] frameBuffer = new byte[_stride * _height];
            int fps = _options.Format == RecordingFormat.Gif
                ? Math.Clamp(_options.Fps, 5, 20)
                : Math.Clamp(_options.Fps, 10, 60);
            double frameIntervalMs = 1000.0 / fps;
            long frameDurationHns = 10_000_000L / fps;
            int gifDelayCs = Math.Max(2, (int)Math.Round(100.0 / fps));

            long nextFrameTargetMs = 0;
            long lastProgressReportMs = -500;
            int srcX = _options.CaptureRect.X;
            int srcY = _options.CaptureRect.Y;

            while (_isRunning)
            {
                if (_isPaused)
                {
                    Thread.Sleep(25);
                    continue;
                }

                long elapsedMs = _activeClock.ElapsedMilliseconds;
                if (elapsedMs < nextFrameTargetMs)
                {
                    int wait = (int)Math.Min(15, nextFrameTargetMs - elapsedMs);
                    if (wait > 0) Thread.Sleep(wait);
                    continue;
                }

                long tsHns = _activeClock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;

                Win32.BitBlt(
                    hdcMem, 0, 0, _width, _height,
                    hdcScreen, srcX, srcY,
                    Win32.SRCCOPY | Win32.CAPTUREBLT);

                if (_options.CaptureCursor)
                {
                    DrawCursorOntoDc(hdcMem, srcX, srcY);
                }

                Marshal.Copy(pBits, frameBuffer, 0, frameBuffer.Length);

                if (_mp4Writer is not null)
                {
                    _mp4Writer.WriteVideoFrame(frameBuffer, _stride, tsHns, frameDurationHns);
                }
                else if (_gifWriter is not null)
                {
                    _gifWriter.WriteFrame(frameBuffer, gifDelayCs);
                }

                _frameCount++;
                nextFrameTargetMs = (long)Math.Round(_frameCount * frameIntervalMs);
                if (elapsedMs - nextFrameTargetMs > 200)
                {
                    // Catch up gracefully if system lagged momentarily
                    nextFrameTargetMs = elapsedMs + (long)frameIntervalMs;
                }

                if (elapsedMs - lastProgressReportMs >= 200)
                {
                    lastProgressReportMs = elapsedMs;
                    long estBytes = 0;
                    try { estBytes = new FileInfo(_options.OutputPath).Length; } catch { }
                    ProgressUpdated?.Invoke(new RecordingProgress(
                        _activeClock.Elapsed,
                        _frameCount,
                        estBytes,
                        _audioMixer?.CurrentPeakLevel ?? 0f));
                }
            }
        }
        catch (Exception ex)
        {
            if (!initialized)
            {
                setInitError(ex);
                initDone.Set();
            }
            else if (!_cancelled)
            {
                RecordingFailed?.Invoke(ex);
            }
        }
        finally
        {
            if (!initDone.IsSet) initDone.Set();

            // Finalize & release all COM objects on the same MTA thread they were created on
            _audioMixer?.Stop();
            _audioMixer?.Dispose();
            _audioMixer = null;

            if (_mp4Writer is not null)
            {
                try { _mp4Writer.FinalizeFile(); } catch { }
                _mp4Writer.Dispose();
                _mp4Writer = null;
            }

            if (_gifWriter is not null)
            {
                _gifWriter.Dispose();
                _gifWriter = null;
            }

            if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) Win32.SelectObject(hdcMem, hOld);
            if (hDib != IntPtr.Zero) Win32.DeleteObject(hDib);
            if (hdcMem != IntPtr.Zero) Win32.DeleteDC(hdcMem);
            if (hdcScreen != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private void DrawCursorOntoDc(IntPtr hdc, int originX, int originY)
    {
        var ci = new Win32.CURSORINFO { cbSize = Marshal.SizeOf<Win32.CURSORINFO>() };
        if (!Win32.GetCursorInfo(ref ci) || (ci.flags & Win32.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
            return;

        int cx = ci.ptScreenPos.X - originX;
        int cy = ci.ptScreenPos.Y - originY;
        if (cx < -64 || cy < -64 || cx > _width + 64 || cy > _height + 64)
            return;

        if (Win32.GetIconInfo(ci.hCursor, out var ii))
        {
            try
            {
                Win32.DrawIconEx(hdc, cx - ii.xHotspot, cy - ii.yHotspot, ci.hCursor, 0, 0, 0, IntPtr.Zero, Win32.DI_NORMAL);
            }
            finally
            {
                if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
            }
        }
        else
        {
            Win32.DrawIconEx(hdc, cx, cy, ci.hCursor, 0, 0, 0, IntPtr.Zero, Win32.DI_NORMAL);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndFinalize(discard: false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public Win32.BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);
}
