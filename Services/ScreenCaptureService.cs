using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services;

public static class ScreenCaptureService
{
    public static RectI GetVirtualScreenBounds()
    {
        int x = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int y = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int w = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int h = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
        return new RectI(x, y, w, h);
    }

    public static RectI GetMonitorBoundsAt(int physX, int physY)
    {
        var pt = new Win32.POINT { X = physX, Y = physY };
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var info = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
        if (Win32.GetMonitorInfo(hMon, ref info))
        {
            return new RectI(
                info.rcMonitor.Left,
                info.rcMonitor.Top,
                info.rcMonitor.Width,
                info.rcMonitor.Height);
        }
        return GetVirtualScreenBounds();
    }

    public static RectI GetCurrentMonitorBounds()
    {
        Win32.GetCursorPos(out var pt);
        return GetMonitorBoundsAt(pt.X, pt.Y);
    }

    public static (Bitmap Bitmap, RectI Bounds) CaptureVirtualScreen()
    {
        var bounds = GetVirtualScreenBounds();
        return (CaptureRect(bounds), bounds);
    }

    public static Bitmap CaptureRect(RectI rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            throw new ArgumentException("Capture rectangle must have positive dimensions.", nameof(rect));
        }

        IntPtr hdcScreen = Win32.GetDC(IntPtr.Zero);
        IntPtr hdcMem = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;

        try
        {
            hdcMem = Win32.CreateCompatibleDC(hdcScreen);
            hBitmap = Win32.CreateCompatibleBitmap(hdcScreen, rect.Width, rect.Height);
            hOld = Win32.SelectObject(hdcMem, hBitmap);

            Win32.BitBlt(
                hdcMem, 0, 0, rect.Width, rect.Height,
                hdcScreen, rect.X, rect.Y,
                Win32.SRCCOPY | Win32.CAPTUREBLT);

            using var raw = Image.FromHbitmap(hBitmap);
            // Clone into 32bppArgb so GDI handle can be freed cleanly and pixel format is predictable
            var clone = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(clone);
            g.DrawImageUnscaled(raw, 0, 0);
            return clone;
        }
        finally
        {
            if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) Win32.SelectObject(hdcMem, hOld);
            if (hBitmap != IntPtr.Zero) Win32.DeleteObject(hBitmap);
            if (hdcMem != IntPtr.Zero) Win32.DeleteDC(hdcMem);
            if (hdcScreen != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    public static List<WindowCandidate> EnumerateVisibleWindows(RectI virtualBounds)
    {
        var result = new List<WindowCandidate>();
        uint currentPid = (uint)Environment.ProcessId;
        var titleBuf = new StringBuilder(256);
        var classBuf = new StringBuilder(128);

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
                return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == currentPid)
                return true;

            // Skip cloaked UWP / virtual desktop windows
            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            // Skip click-through transparent overlays (e.g. game overlays, desktop widgets)
            long exStyle = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32.WS_EX_TRANSPARENT) != 0)
                return true;

            // Skip shell desktop windows
            classBuf.Clear();
            Win32.GetClassName(hWnd, classBuf, classBuf.Capacity);
            string cls = classBuf.ToString();
            if (cls is "Progman" or "WorkerW" or "EdgeUiInputTopWndClass" or "DummyDWMListenerWindow")
                return true;

            Win32.RECT rawRect;
            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out rawRect, Marshal.SizeOf<Win32.RECT>()) != 0)
            {
                if (!Win32.GetWindowRect(hWnd, out rawRect))
                    return true;
            }

            var bounds = new RectI(rawRect.Left, rawRect.Top, rawRect.Width, rawRect.Height).Intersect(virtualBounds);
            if (bounds.Width < 16 || bounds.Height < 16)
                return true;

            // Skip full-virtual-screen invisible overlays without title
            titleBuf.Clear();
            Win32.GetWindowText(hWnd, titleBuf, titleBuf.Capacity);
            string title = titleBuf.ToString().Trim();
            if (string.IsNullOrEmpty(title) && bounds.Width >= virtualBounds.Width && bounds.Height >= virtualBounds.Height)
                return true;

            result.Add(new WindowCandidate(hWnd, string.IsNullOrEmpty(title) ? cls : title, bounds));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        IntPtr hBitmap = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            Win32.DeleteObject(hBitmap);
        }
    }

    public static Bitmap FromBitmapSource(BitmapSource source)
    {
        var formatted = source.Format == System.Windows.Media.PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgra32, null, 0);

        int width = formatted.PixelWidth;
        int height = formatted.PixelHeight;
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            formatted.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * height, data.Stride);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    public static Bitmap CropBitmap(Bitmap source, RectI relativeRect)
    {
        var clamped = relativeRect.Intersect(new RectI(0, 0, source.Width, source.Height));
        if (clamped.IsEmpty)
        {
            throw new ArgumentException("Crop rectangle is empty.");
        }

        var result = new Bitmap(clamped.Width, clamped.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(result);
        g.DrawImage(
            source,
            new Rectangle(0, 0, clamped.Width, clamped.Height),
            new Rectangle(clamped.X, clamped.Y, clamped.Width, clamped.Height),
            GraphicsUnit.Pixel);
        return result;
    }
}
