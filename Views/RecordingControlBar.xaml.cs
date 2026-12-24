using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SnapCraft.Models;
using SnapCraft.Native;
using SnapCraft.Services;
using SnapCraft.Services.Recording;

namespace SnapCraft.Views;

public partial class RecordingControlBar : Window
{
    private readonly RectI _captureRect;
    private readonly AppSettings _settings;
    private readonly Action<string?> _onCompleted;
    private readonly RecordingFrameWindow _frameWindow;
    private readonly DispatcherTimer _blinkTimer;

    private ScreenRecordingSession? _session;
    private bool _isCountdown;
    private bool _isRecording;
    private bool _isClosed;
    private bool _dotBright = true;

    public RecordingControlBar(RectI captureRect, AppSettings settings, Action<string?> onCompleted)
    {
        InitializeComponent();

        _captureRect = captureRect;
        _settings = settings;
        _onCompleted = onCompleted;
        _frameWindow = new RecordingFrameWindow(captureRect);

        SizeLabel.Text = $"{captureRect.Width}×{captureRect.Height}";

        // Load defaults from settings
        FormatPicker.SelectedIndex = string.Equals(settings.RecordingFormat, "GIF", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        FpsPicker.SelectedIndex = settings.RecordingFps switch { 15 => 0, 60 => 2, _ => 1 };
        BtnSysAudio.IsChecked = settings.RecordSystemAudio;
        BtnMicAudio.IsChecked = settings.RecordMicrophone;
        BtnCursor.IsChecked = settings.RecordCursor;
        UpdateAudioTogglesForFormat();

        _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _blinkTimer.Tick += (_, _) =>
        {
            if (!_isRecording || _session?.IsPaused == true) return;
            _dotBright = !_dotBright;
            RecDot.Opacity = _dotBright ? 1.0 : 0.35;
        };

        ThemeService.ApplyNativeBackdrop(this, preferAcrylic: true);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        KeyDown += OnKeyDown;
        Closed += OnClosed;
    }

    public void StopFromGlobalHotkey()
    {
        if (_isRecording)
        {
            FinishRecording(discard: false);
        }
        else if (!_isCountdown)
        {
            FinishRecording(discard: true);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _frameWindow.Show();
        PositionBelowOrAboveRect();
    }

    private void PositionBelowOrAboveRect()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        uint dpi = Win32.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int barW = (int)Math.Round(ActualWidth * scale);
        int barH = (int)Math.Round(ActualHeight * scale);
        var mon = ScreenCaptureService.GetMonitorBoundsAt(
            _captureRect.X + _captureRect.Width / 2,
            _captureRect.Y + _captureRect.Height / 2);

        int x = _captureRect.X + (_captureRect.Width - barW) / 2;
        x = Math.Clamp(x, mon.Left + 8, Math.Max(mon.Left + 8, mon.Right - barW - 8));

        int y = _captureRect.Bottom + 12;
        if (y + barH > mon.Bottom - 8)
        {
            y = _captureRect.Top - barH - 12;
        }
        if (y < mon.Top + 8)
        {
            y = mon.Top + 14;
        }

        Win32.MoveWindow(hwnd, x, y, barW, barH, true);
    }

    private void FormatPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateAudioTogglesForFormat();
    }

    private void UpdateAudioTogglesForFormat()
    {
        bool isGif = FormatPicker.SelectedIndex == 1;
        BtnSysAudio.IsEnabled = !isGif;
        BtnMicAudio.IsEnabled = !isGif;
        BtnSysAudio.Opacity = isGif ? 0.45 : 1.0;
        BtnMicAudio.Opacity = isGif ? 0.45 : 1.0;
        if (isGif && FpsPicker.SelectedIndex == 2)
        {
            FpsPicker.SelectedIndex = 0; // Default 15 fps for GIF
        }
    }

    private void DragGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRecording)
        {
            FinishRecording(discard: true);
            e.Handled = true;
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecording || _isCountdown) return;

        bool isGif = FormatPicker.SelectedIndex == 1;
        int fps = FpsPicker.SelectedIndex switch { 0 => 15, 2 => 60, _ => 30 };
        var quality = _settings.RecordingQuality switch
        {
            "Standard" => RecordingQuality.Standard,
            "Ultra" => RecordingQuality.Ultra,
            _ => RecordingQuality.High
        };

        string saveDir = ResolveVideoDir(_settings.DefaultVideoDirectory);
        string ext = isGif ? "gif" : "mp4";
        string prefix = string.IsNullOrWhiteSpace(_settings.FileNamePrefix) ? "SnapCraft" : _settings.FileNamePrefix.Trim();
        string outputPath = Path.Combine(saveDir, $"{prefix}_Rec_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}");

        var options = new RecordingOptions
        {
            CaptureRect = _captureRect,
            Format = isGif ? RecordingFormat.Gif : RecordingFormat.Mp4,
            Fps = fps,
            Quality = quality,
            CaptureSystemAudio = !isGif && BtnSysAudio.IsChecked == true,
            CaptureMicrophone = !isGif && BtnMicAudio.IsChecked == true,
            CaptureCursor = BtnCursor.IsChecked == true,
            OutputPath = outputPath
        };

        ReadyPanel.Visibility = Visibility.Collapsed;
        ActivePanel.Visibility = Visibility.Visible;
        TimerText.Text = _settings.RecordingCountdown ? "准备中" : "00:00";

        if (_settings.RecordingCountdown)
        {
            _isCountdown = true;
            for (int n = 3; n >= 1; n--)
            {
                if (_isClosed) return;
                _frameWindow.ShowCountdown(n);
                TimerText.Text = $"倒计时 {n}";
                await Task.Delay(850);
            }
            _frameWindow.HideCountdown();
            _isCountdown = false;
            if (_isClosed) return;
        }

        try
        {
            _session = new ScreenRecordingSession(options);
            _session.ProgressUpdated += OnSessionProgress;
            _session.RecordingFailed += OnSessionFailed;
            _session.Start();

            _isRecording = true;
            TimerText.Text = "00:00";
            AudioMeterBorder.Visibility = _session.HasAudio ? Visibility.Visible : Visibility.Collapsed;
            _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(244, 63, 94));
            _blinkTimer.Start();
        }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            System.Windows.MessageBox.Show($"启动录屏失败：{ex.Message}", "SnapCraft 录屏", MessageBoxButton.OK, MessageBoxImage.Error);
            FinishRecording(discard: true);
        }
    }

    private void OnSessionProgress(RecordingProgress p)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;
            TimerText.Text = p.Elapsed.TotalHours >= 1
                ? p.Elapsed.ToString(@"hh\:mm\:ss")
                : p.Elapsed.ToString(@"mm\:ss");

            double mb = p.EstimatedBytes / (1024.0 * 1024.0);
            FileSizeText.Text = mb >= 0.1 ? $"{mb:F1} MB" : $"{p.FrameCount} 帧";

            if (AudioMeterBorder.Visibility == Visibility.Visible)
            {
                AudioMeterFill.Width = Math.Max(2, Math.Clamp(p.AudioPeak * 1.4, 0, 1) * 46);
            }
        });
    }

    private void OnSessionFailed(Exception ex)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;
            System.Windows.MessageBox.Show($"录屏过程发生错误：{ex.Message}", "SnapCraft 录屏", MessageBoxButton.OK, MessageBoxImage.Error);
            FinishRecording(discard: true);
        });
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_isRecording) return;

        if (_session.IsPaused)
        {
            _session.Resume();
            PauseLabel.Text = "暂停";
            PauseIcon.Data = (Geometry)FindResource("IconPause");
            RecDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 63, 94));
            RecDot.Opacity = 1.0;
            _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(244, 63, 94));
        }
        else
        {
            _session.Pause();
            PauseLabel.Text = "继续";
            PauseIcon.Data = (Geometry)FindResource("IconPlay");
            RecDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
            RecDot.Opacity = 1.0;
            _frameWindow.SetStateColor(System.Windows.Media.Color.FromRgb(245, 158, 11));
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => FinishRecording(discard: false);
    private void DiscardButton_Click(object sender, RoutedEventArgs e) => FinishRecording(discard: true);
    private void CancelButton_Click(object sender, RoutedEventArgs e) => FinishRecording(discard: true);

    private void FinishRecording(bool discard)
    {
        if (_isClosed) return;
        _isClosed = true;
        _isRecording = false;
        _isCountdown = false;
        _blinkTimer.Stop();

        string? savedPath = null;
        if (_session is not null)
        {
            savedPath = _session.StopAndFinalize(discard);
            _session.Dispose();
            _session = null;
        }

        if (_frameWindow.IsLoaded)
        {
            _frameWindow.Close();
        }
        Close();
        _onCompleted(savedPath);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _blinkTimer.Stop();
        if (_frameWindow.IsLoaded) _frameWindow.Close();
        if (!_isClosed)
        {
            _isClosed = true;
            string? path = _session?.StopAndFinalize(discard: true);
            _session?.Dispose();
            _session = null;
            _onCompleted(path);
        }
    }

    private static string ResolveVideoDir(string configured)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                Directory.CreateDirectory(configured);
                return configured;
            }
        }
        catch { }

        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "SnapCraft");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }
}
