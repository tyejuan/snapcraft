using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnapCraft.Native;

namespace SnapCraft.Views;

public partial class ToastNotificationWindow : Window
{
    private static ToastNotificationWindow? _current;
    private readonly DispatcherTimer _timer;
    private readonly string? _openFilePath;
    private readonly bool _openFolder;

    private ToastNotificationWindow(
        string title,
        string message,
        BitmapSource? thumbnail,
        string? filePath,
        bool openFolder,
        bool isWarning)
    {
        InitializeComponent();
        _openFilePath = filePath;
        _openFolder = openFolder;

        TitleText.Text = title;
        MessageText.Text = message;

        if (isWarning)
        {
            AccentBar.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
        }

        if (thumbnail is not null)
        {
            ThumbImage.Source = thumbnail;
            ThumbContainer.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            ActionHintText.Text = openFolder ? "点击在资源管理器中定位文件" : "点击打开文件";
            ActionHintText.Visibility = Visibility.Visible;
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _timer.Tick += (_, _) => Close();

        Services.ThemeService.ApplyNativeBackdrop(this, preferAcrylic: true);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        MouseEnter += (_, _) => _timer.Stop();
        MouseLeave += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_current == this) _current = null;
        };
    }

    public static void ShowToast(
        string title,
        string message,
        BitmapSource? thumbnail = null,
        string? filePath = null,
        bool openFolder = true,
        bool isWarning = false)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                _current?.Close();
                var toast = new ToastNotificationWindow(title, message, thumbnail, filePath, openFolder, isWarning);
                _current = toast;
                toast.Show();
            }
            catch
            {
                // Non-fatal UI notification
            }
        });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 8;
        Top = workArea.Bottom - ActualHeight - 8;
        _timer.Start();
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_openFilePath)) return;
        try
        {
            if (_openFolder && File.Exists(_openFilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_openFilePath}\"") { UseShellExecute = true });
            }
            else if (File.Exists(_openFilePath) || Directory.Exists(_openFilePath))
            {
                Process.Start(new ProcessStartInfo(_openFilePath) { UseShellExecute = true });
            }
        }
        catch
        {
            // Ignore shell open error
        }
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }
}
