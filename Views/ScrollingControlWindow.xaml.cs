using System.Drawing;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnapCraft.Models;
using SnapCraft.Native;
using SnapCraft.Services;

namespace SnapCraft.Views;

public enum ScrollingCaptureAction
{
    Cancel,
    Copy,
    Save,
    Pin,
    Ocr
}

public partial class ScrollingControlWindow : Window
{
    private readonly RectI _captureRect;
    private readonly LongScreenshotStitcher _stitcher;
    private readonly ScrollingFrameWindow _frameWindow;
    private readonly DispatcherTimer _captureTimer;
    private readonly Action<ScrollingCaptureAction, Bitmap?> _onCompleted;

    private bool _isPaused;
    private bool _isClosed;
    private bool _isProcessingFrame;
    private int _sessionGeneration;
    private int _consecutiveMisses;
    private DateTime _lastPreviewRefreshUtc = DateTime.MinValue;

    public ScrollingControlWindow(
        RectI captureRect,
        Action<ScrollingCaptureAction, Bitmap?> onCompleted)
    {
        InitializeComponent();

        _captureRect = captureRect;
        _onCompleted = onCompleted;
        _stitcher = new LongScreenshotStitcher(captureRect.Width, captureRect.Height);
        _frameWindow = new ScrollingFrameWindow(captureRect);

        _captureTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _captureTimer.Tick += CaptureTimer_Tick;

        ThemeService.ApplyNativeBackdrop(this, preferAcrylic: true);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        KeyDown += OnKeyDown;
        Closed += OnClosed;
    }

    public void FinishCopyFromGlobalHotkey()
    {
        CompleteAndClose(ScrollingCaptureAction.Copy);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
        PositionNearCaptureRect(hwnd);
    }

    private void PositionNearCaptureRect(IntPtr hwnd)
    {
        uint dpi = Win32.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int panelPhysW = (int)Math.Round(Width * scale);
        int panelPhysH = (int)Math.Round(Height * scale);

        // Clamp within the monitor containing the capture area so mixed-resolution multi-monitor layouts stay visible
        var monBounds = ScreenCaptureService.GetMonitorBoundsAt(
            _captureRect.X + _captureRect.Width / 2,
            _captureRect.Y + _captureRect.Height / 2);

        int targetX = _captureRect.Right + 14;
        if (targetX + panelPhysW > monBounds.Right - 8)
        {
            targetX = _captureRect.Left - panelPhysW - 14;
        }
        if (targetX < monBounds.Left + 8)
        {
            targetX = monBounds.Right - panelPhysW - 16;
        }

        int targetY = Math.Clamp(_captureRect.Top, monBounds.Top + 10, Math.Max(monBounds.Top + 10, monBounds.Bottom - panelPhysH - 10));
        Win32.MoveWindow(hwnd, targetX, targetY, panelPhysW, panelPhysH, true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _frameWindow.Show();
        _ = CaptureStepAsync(forcePreview: true);
        _captureTimer.Start();
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CompleteAndClose(ScrollingCaptureAction.Cancel);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            CompleteAndClose(ScrollingCaptureAction.Copy);
            e.Handled = true;
        }
    }

    private void CaptureTimer_Tick(object? sender, EventArgs e)
    {
        if (_isPaused || _isClosed || _isProcessingFrame) return;
        _ = CaptureStepAsync(forcePreview: false);
    }

    private async Task CaptureStepAsync(bool forcePreview)
    {
        if (_isClosed || _isProcessingFrame) return;
        _isProcessingFrame = true;
        int gen = Volatile.Read(ref _sessionGeneration);

        try
        {
            bool shouldBuildPreview = forcePreview || (DateTime.UtcNow - _lastPreviewRefreshUtc).TotalMilliseconds >= 160;

            var outcome = await Task.Run(() =>
            {
                using var frame = ScreenCaptureService.CaptureRect(_captureRect);
                if (Volatile.Read(ref _sessionGeneration) != gen)
                    return (result: StitchFeedResult.Unchanged, preview: (BitmapSource?)null, CurrentHeight: 0, StitchedFrameCount: 0, LastDeltaY: 0, stale: true);

                var result = _stitcher.FeedFrame(frame);
                BitmapSource? preview = null;
                if ((result == StitchFeedResult.Initialized || result == StitchFeedResult.Stitched) && shouldBuildPreview)
                {
                    preview = _stitcher.BuildPreviewBitmapSource(210);
                }
                return (result, preview, _stitcher.CurrentHeight, _stitcher.StitchedFrameCount, _stitcher.LastDeltaY, stale: false);
            });

            if (_isClosed || outcome.stale || Volatile.Read(ref _sessionGeneration) != gen) return;

            switch (outcome.result)
            {
                case StitchFeedResult.Initialized:
                    _consecutiveMisses = 0;
                    StatusText.Text = "已捕获首帧，请手动缓慢向下滚动...";
                    StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153));
                    StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                    _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(16, 185, 129));
                    ApplyPreviewUpdate(outcome.preview, outcome.CurrentHeight, outcome.StitchedFrameCount);
                    break;

                case StitchFeedResult.Stitched:
                    _consecutiveMisses = 0;
                    StatusText.Text = $"拼接成功 (+{outcome.LastDeltaY}px)，可继续向下滚动";
                    StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153));
                    StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                    _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(16, 185, 129));
                    ApplyPreviewUpdate(outcome.preview, outcome.CurrentHeight, outcome.StitchedFrameCount);
                    break;

                case StitchFeedResult.ScrollTooFastOrUnmatched:
                    _consecutiveMisses++;
                    if (_consecutiveMisses >= 2)
                    {
                        StatusText.Text = "未找到重叠区：请稍回滚一点再缓慢向下滚动";
                        StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 191, 36));
                        StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
                        _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(245, 158, 11));
                    }
                    break;

                case StitchFeedResult.MaxHeightReached:
                    _isPaused = true;
                    UpdatePauseButtonVisual();
                    StatusText.Text = "已达到最大拼接高度上限 (30000px)";
                    StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
                    break;
            }
        }
        catch
        {
            // Ignore transient capture errors
        }
        finally
        {
            _isProcessingFrame = false;
        }
    }

    private void ApplyPreviewUpdate(BitmapSource? preview, int height, int frameCount)
    {
        MetricsText.Text = $"尺寸: {_stitcher.Width} × {height} px · 已拼接 {frameCount} 帧";
        if (preview is not null)
        {
            _lastPreviewRefreshUtc = DateTime.UtcNow;
            PreviewImage.Source = preview;
            PreviewScrollViewer.ScrollToEnd();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void UpdatePauseButtonVisual()
    {
        PauseResumeLabel.Text = _isPaused ? "继续监听" : "暂停监听";
        PauseResumeIcon.Data = (Geometry)FindResource(_isPaused ? "IconPlay" : "IconPause");
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _isPaused = !_isPaused;
        UpdatePauseButtonVisual();
        if (_isPaused)
        {
            StatusText.Text = "已暂停监听，点击继续或导出长图";
            StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
            _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(148, 163, 184));
        }
        else
        {
            StatusText.Text = "已恢复监听，请继续向下滚动...";
            StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153));
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
            _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(16, 185, 129));
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _sessionGeneration);
        _stitcher.Reset();
        _isPaused = false;
        _consecutiveMisses = 0;
        UpdatePauseButtonVisual();
        _ = CaptureStepAsync(forcePreview: true);
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => CompleteAndClose(ScrollingCaptureAction.Copy);
    private void SaveButton_Click(object sender, RoutedEventArgs e) => CompleteAndClose(ScrollingCaptureAction.Save);
    private void PinButton_Click(object sender, RoutedEventArgs e) => CompleteAndClose(ScrollingCaptureAction.Pin);
    private void OcrButton_Click(object sender, RoutedEventArgs e) => CompleteAndClose(ScrollingCaptureAction.Ocr);
    private void CancelButton_Click(object sender, RoutedEventArgs e) => CompleteAndClose(ScrollingCaptureAction.Cancel);

    private void CompleteAndClose(ScrollingCaptureAction action)
    {
        if (_isClosed) return;
        _isClosed = true;
        _captureTimer.Stop();

        Bitmap? finalBmp = action == ScrollingCaptureAction.Cancel ? null : _stitcher.BuildFinalBitmap();
        if (_frameWindow.IsLoaded)
        {
            _frameWindow.Close();
        }
        Close();
        _onCompleted(action, finalBmp);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _captureTimer.Stop();
        if (_frameWindow.IsLoaded)
        {
            _frameWindow.Close();
        }

        // Guard against Alt+F4 / external close leaving App._activeScrollingWindow stuck
        if (!_isClosed)
        {
            _isClosed = true;
            _onCompleted(ScrollingCaptureAction.Cancel, null);
        }
    }
}
