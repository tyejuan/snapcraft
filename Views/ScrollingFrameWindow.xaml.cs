using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Views;

public partial class ScrollingFrameWindow : Window
{
    private readonly RectI _captureRect;

    public ScrollingFrameWindow(RectI captureRect)
    {
        InitializeComponent();
        _captureRect = captureRect;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        // Make fully click-through and non-activating so mouse wheel scrolls pass directly underneath
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));

        // Exclude this frame window from BitBlt screen capture so it never pollutes the stitched image
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);

        // Compute DPI-aware physical padding so high-DPI borders never intrude into the capture area
        var pt = new Win32.POINT { X = _captureRect.X + _captureRect.Width / 2, Y = _captureRect.Y + _captureRect.Height / 2 };
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        double scale = 1.0;
        if (Win32.GetDpiForMonitor(hMon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }
        int borderPad = Math.Max(4, (int)Math.Ceiling(4.5 * scale));

        // Place border strictly outside the physical capture rectangle
        Win32.MoveWindow(
            hwnd,
            _captureRect.X - borderPad,
            _captureRect.Y - borderPad,
            _captureRect.Width + borderPad * 2,
            _captureRect.Height + borderPad * 2,
            true);
        Win32.SetWindowPos(
            hwnd,
            Win32.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    public void SetStateColor(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        FrameBorder.BorderBrush = brush;
        CornerTL.BorderBrush = brush;
        CornerTR.BorderBrush = brush;
        CornerBL.BorderBrush = brush;
        CornerBR.BorderBrush = brush;
    }
}
