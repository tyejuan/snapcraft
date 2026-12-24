using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SnapCraft.Models;
using SnapCraft.Native;
using SnapCraft.Services;

namespace SnapCraft.Views;

public partial class PinWindow : Window
{
    private readonly Bitmap _bitmap;
    private readonly AppSettings _settings;
    private readonly Action<Bitmap> _onOcrRequested;
    private readonly RectI? _initialPhysicalRect;
    private readonly DispatcherTimer _hudTimer;
    private double _zoom = 1.0;
    private double _baseDipWidth;
    private double _baseDipHeight;
    private bool _isClickThrough;
    private MenuItem? _clickThroughItem;
    private const double MarginPad = 23.0; // 10*2 margin + border

    public PinWindow(Bitmap bitmap, AppSettings settings, Action<Bitmap> onOcrRequested, RectI? initialPhysicalRect = null)
    {
        InitializeComponent();

        _bitmap = bitmap;
        _settings = settings;
        _onOcrRequested = onOcrRequested;
        _initialPhysicalRect = initialPhysicalRect;

        PinnedImage.Source = ScreenCaptureService.ToBitmapSource(_bitmap);

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _hudTimer.Tick += (_, _) =>
        {
            _hudTimer.Stop();
            HudBadge.Visibility = Visibility.Collapsed;
        };

        BuildContextMenu();

        SourceInitialized += OnSourceInitialized;

        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseDoubleClick += (_, _) => Close();
        MouseWheel += OnMouseWheel;
        MouseEnter += (_, _) => OuterBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
        MouseLeave += (_, _) => OuterBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 148, 163, 184));
        KeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            _hudTimer.Stop();
            _bitmap.Dispose();
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        // First position near target physical point so Windows assigns the target monitor's DPI
        int anchorX, anchorY;
        if (_initialPhysicalRect is { IsEmpty: false } r0)
        {
            anchorX = r0.X;
            anchorY = r0.Y;
        }
        else if (Win32.GetCursorPos(out var pt))
        {
            anchorX = pt.X;
            anchorY = pt.Y;
        }
        else
        {
            anchorX = 100;
            anchorY = 100;
        }

        Win32.MoveWindow(hwnd, anchorX, anchorY, 100, 100, false);

        uint dpi = Win32.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        _baseDipWidth = _bitmap.Width / scale;
        _baseDipHeight = _bitmap.Height / scale;

        var mon = ScreenCaptureService.GetMonitorBoundsAt(anchorX, anchorY);
        double maxInitialW = (mon.Width / scale) * 0.82;
        double maxInitialH = (mon.Height / scale) * 0.82;
        if (_baseDipWidth > maxInitialW || _baseDipHeight > maxInitialH)
        {
            _zoom = Math.Min(maxInitialW / _baseDipWidth, maxInitialH / _baseDipHeight);
        }

        double dipW = Math.Max(36, _baseDipWidth * _zoom) + MarginPad;
        double dipH = Math.Max(36, _baseDipHeight * _zoom) + MarginPad;
        int physW = (int)Math.Round(dipW * scale);
        int physH = (int)Math.Round(dipH * scale);
        int padPhys = (int)Math.Round((MarginPad / 2.0) * scale);

        int targetX, targetY;
        if (_initialPhysicalRect is { IsEmpty: false } r)
        {
            targetX = r.X - padPhys;
            targetY = r.Y - padPhys;
        }
        else
        {
            targetX = anchorX - physW / 2;
            targetY = anchorY - physH / 2;
        }

        targetX = Math.Clamp(targetX, mon.Left - padPhys, Math.Max(mon.Left - padPhys, mon.Right - Math.Min(physW, 80)));
        targetY = Math.Clamp(targetY, mon.Top - padPhys, Math.Max(mon.Top - padPhys, mon.Bottom - Math.Min(physH, 80)));

        Win32.MoveWindow(hwnd, targetX, targetY, physW, physH, true);
    }

    private System.Windows.Shapes.Path CreateMenuIcon(string resourceKey, string hexColor)
    {
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor);
        return new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(resourceKey),
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform
        };
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "复制图像", InputGestureText = "Ctrl+C", Icon = CreateMenuIcon("IconCopy", "#38BDF8") };
        copyItem.Click += (_, _) =>
        {
            bool ok = ImageExportService.CopyBitmapToClipboard(_bitmap);
            ShowHud(ok ? "已复制" : "剪贴板被占用");
        };

        var saveItem = new MenuItem { Header = "保存图像...", InputGestureText = "Ctrl+S", Icon = CreateMenuIcon("IconSave", "#CBD5E1") };
        saveItem.Click += (_, _) => ImageExportService.SaveBitmapWithDialog(_bitmap, _settings, "SnapCraft_Pin");

        var ocrItem = new MenuItem { Header = "OCR 提取文字", Icon = CreateMenuIcon("IconOcr", "#A78BFA") };
        ocrItem.Click += (_, _) => _onOcrRequested((Bitmap)_bitmap.Clone());

        var rotateItem = new MenuItem { Header = "顺时针旋转 90°", InputGestureText = "R", Icon = CreateMenuIcon("IconRotate", "#38BDF8") };
        rotateItem.Click += (_, _) => Rotate90();

        var resetItem = new MenuItem { Header = "重置缩放 100%", Icon = CreateMenuIcon("IconZoomReset", "#34D399") };
        resetItem.Click += (_, _) =>
        {
            _zoom = 1.0;
            ApplyZoom(keepCenter: true);
            ShowHud("100%");
        };

        var topmostItem = new MenuItem { Header = "保持窗口置顶", IsCheckable = true, IsChecked = true, Icon = CreateMenuIcon("IconPin", "#FBBF24") };
        topmostItem.Click += (_, _) => Topmost = topmostItem.IsChecked;

        _clickThroughItem = new MenuItem { Header = "鼠标穿透（可从托盘恢复）", IsCheckable = true, IsChecked = false, Icon = CreateMenuIcon("IconClickThrough", "#F472B6") };
        _clickThroughItem.Click += (_, _) => SetClickThrough(_clickThroughItem.IsChecked);

        var opacityMenu = new MenuItem { Header = "透明度", Icon = CreateMenuIcon("IconOpacity", "#60A5FA") };
        foreach (int pct in new[] { 100, 85, 70, 50, 30 })
        {
            var opItem = new MenuItem { Header = $"{pct}%" };
            opItem.Click += (_, _) =>
            {
                Opacity = pct / 100.0;
                ShowHud($"透明度 {pct}%");
            };
            opacityMenu.Items.Add(opItem);
        }

        var closeItem = new MenuItem { Header = "关闭贴图", InputGestureText = "Esc", Icon = CreateMenuIcon("IconClose", "#F87171") };
        closeItem.Click += (_, _) => Close();

        menu.Items.Add(copyItem);
        menu.Items.Add(saveItem);
        menu.Items.Add(ocrItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(rotateItem);
        menu.Items.Add(resetItem);
        menu.Items.Add(topmostItem);
        menu.Items.Add(_clickThroughItem);
        menu.Items.Add(opacityMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeItem);

        ContextMenu = menu;
    }

    public void SetClickThrough(bool enabled)
    {
        _isClickThrough = enabled;
        if (_clickThroughItem is not null) _clickThroughItem.IsChecked = enabled;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        if (enabled)
        {
            exStyle |= Win32.WS_EX_TRANSPARENT;
            if (Opacity > 0.85) Opacity = 0.72;
            ShowHud("已开启鼠标穿透");
        }
        else
        {
            exStyle &= ~Win32.WS_EX_TRANSPARENT;
            ShowHud("已取消鼠标穿透");
        }
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    private void Rotate90()
    {
        _bitmap.RotateFlip(RotateFlipType.Rotate90FlipNone);
        PinnedImage.Source = ScreenCaptureService.ToBitmapSource(_bitmap);
        (_baseDipWidth, _baseDipHeight) = (_baseDipHeight, _baseDipWidth);
        ApplyZoom(keepCenter: true);
        ShowHud("已旋转 90°");
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double delta = e.Delta > 0 ? 0.08 : -0.08;
            Opacity = Math.Clamp(Opacity + delta, 0.2, 1.0);
            ShowHud($"透明度 {(int)Math.Round(Opacity * 100)}%");
        }
        else
        {
            double factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
            _zoom = Math.Clamp(_zoom * factor, 0.1, 5.0);
            ApplyZoom(keepCenter: true);
            ShowHud($"{(int)Math.Round(_zoom * 100)}%");
        }
    }

    private void ApplyZoom(bool keepCenter)
    {
        double oldCenterX = Left + Width / 2;
        double oldCenterY = Top + Height / 2;

        double imgW = Math.Max(36, _baseDipWidth * _zoom);
        double imgH = Math.Max(36, _baseDipHeight * _zoom);

        Width = imgW + MarginPad;
        Height = imgH + MarginPad;

        if (keepCenter)
        {
            Left = oldCenterX - Width / 2;
            Top = oldCenterY - Height / 2;
        }
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            bool ok = ImageExportService.CopyBitmapToClipboard(_bitmap);
            ShowHud(ok ? "已复制" : "剪贴板被占用");
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ImageExportService.SaveBitmapWithDialog(_bitmap, _settings, "SnapCraft_Pin");
        }
        else if (e.Key == Key.R && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            Rotate90();
        }
    }

    private void ShowHud(string text)
    {
        HudText.Text = text;
        HudBadge.Visibility = Visibility.Visible;
        _hudTimer.Stop();
        _hudTimer.Start();
    }
}
