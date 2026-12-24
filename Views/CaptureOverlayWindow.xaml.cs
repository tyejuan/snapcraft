using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapCraft.Models;
using SnapCraft.Native;
using SnapCraft.Services;

namespace SnapCraft.Views;

public enum CaptureOverlayMode
{
    Normal,
    SelectForScrolling,
    SelectForOcr,
    SelectForRecording
}

public enum CaptureOverlayOutcome
{
    Cancelled,
    Copy,
    Save,
    QuickSave,
    Pin,
    Ocr,
    StartScrolling,
    StartRecording
}

public sealed record CaptureOverlayResult(
    CaptureOverlayOutcome Outcome,
    Bitmap? CapturedBitmap,
    RectI SelectedPhysicalRect);

public partial class CaptureOverlayWindow : Window
{
    private enum DragMode
    {
        None,
        Creating,
        Moving,
        ResizeNW, ResizeN, ResizeNE, ResizeE, ResizeSE, ResizeS, ResizeSW, ResizeW,
        Annotating
    }

    private static readonly System.Windows.Media.Color[] PaletteColors =
    [
        System.Windows.Media.Color.FromRgb(255, 59, 48),   // Red
        System.Windows.Media.Color.FromRgb(255, 149, 0),   // Orange
        System.Windows.Media.Color.FromRgb(255, 204, 0),   // Yellow
        System.Windows.Media.Color.FromRgb(52, 199, 89),   // Green
        System.Windows.Media.Color.FromRgb(56, 189, 248),  // Cyan
        System.Windows.Media.Color.FromRgb(59, 130, 246),  // Blue
        System.Windows.Media.Color.FromRgb(255, 255, 255), // White
        System.Windows.Media.Color.FromRgb(24, 24, 27)     // Black
    ];

    private readonly Bitmap _fullBitmap;
    private readonly byte[] _fullBgraBytes;
    private readonly int _fullStride;
    private readonly Dictionary<(int block, int bx, int by), SolidColorBrush> _mosaicBrushCache = [];
    private readonly RectI _virtualBounds;
    private readonly List<WindowCandidate> _windows;
    private readonly CaptureOverlayMode _mode;
    private readonly WriteableBitmap _magnifierBitmap;
    private readonly byte[] _magnifierPixels = new byte[11 * 11 * 4];
    private readonly DispatcherTimer _toastTimer;

    private readonly List<AnnotationItem> _annotations = [];
    private readonly Stack<AnnotationItem> _redoStack = new();
    private AnnotationTool _activeTool = AnnotationTool.None;
    private System.Windows.Media.Color _activeColor = PaletteColors[0];
    private double _activeThickness = 4.5;
    private int _nextNumberIndex = 1;
    private AnnotationItem? _currentDrawingAnnotation;

    private RectI _selection; // Relative to virtualBounds origin (0..width, 0..height)
    private bool _hasSelection;
    private WindowCandidate? _hoveredWindow;

    private DragMode _dragMode = DragMode.None;
    private System.Windows.Point _dragStartDip;
    private System.Windows.Point _dragStartPx;
    private RectI _selectionAtDragStart;
    private bool _dragMovedSignificantly;

    private System.Drawing.Color _currentPixelColor = System.Drawing.Color.Black;
    private int _currentCursorPxX;
    private int _currentCursorPxY;
    private bool _colorFormatRgb;
    private DateTime _lastClickTime = DateTime.MinValue;

    public CaptureOverlayResult Result { get; private set; } =
        new(CaptureOverlayOutcome.Cancelled, null, default);

    public CaptureOverlayWindow(
        Bitmap fullScreenshot,
        RectI virtualBounds,
        List<WindowCandidate> windows,
        CaptureOverlayMode mode = CaptureOverlayMode.Normal)
    {
        InitializeComponent();

        _fullBitmap = fullScreenshot;
        _fullStride = _fullBitmap.Width * 4;
        _fullBgraBytes = ExtractFullBgraBytes(_fullBitmap);
        _virtualBounds = virtualBounds;
        _windows = windows;
        _mode = mode;

        BackgroundImage.Source = ScreenCaptureService.ToBitmapSource(_fullBitmap);
        _magnifierBitmap = new WriteableBitmap(11, 11, 96, 96, PixelFormats.Bgra32, null);
        MagnifierImage.Source = _magnifierBitmap;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        BuildColorSwatches();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        KeyDown += OnKeyDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        MouseRightButtonUp += OnMouseRightButtonUp;
        Closed += (_, _) => _toastTimer.Stop();
    }

    private static byte[] ExtractFullBgraBytes(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int stride = w * 4;
        byte[] buffer = new byte[h * stride];
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            IntPtr src = data.Scan0;
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(src + y * data.Stride, buffer, y * stride, stride);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return buffer;
    }

    private Rect GetMonitorDipBoundsForPhysicalPoint(int relPxX, int relPxY)
    {
        var mon = ScreenCaptureService.GetMonitorBoundsAt(relPxX + _virtualBounds.X, relPxY + _virtualBounds.Y);
        var relMon = new RectI(mon.X - _virtualBounds.X, mon.Y - _virtualBounds.Y, mon.Width, mon.Height);
        return PhysicalRectToDip(relMon);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        // Position across the entire physical virtual desktop accurately across multi-monitor DPIs
        Win32.MoveWindow(hwnd, _virtualBounds.X, _virtualBounds.Y, _virtualBounds.Width, _virtualBounds.Height, true);
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, _virtualBounds.X, _virtualBounds.Y, _virtualBounds.Width, _virtualBounds.Height, 0);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();
        UpdateDimOverlay();

        if (_mode == CaptureOverlayMode.SelectForScrolling)
        {
            ModeBannerText.Text = "手动滚动长截图：请框选或点击目标窗口区域，松开后自动开始监听滚动";
            ShowModeBanner();
        }
        else if (_mode == CaptureOverlayMode.SelectForOcr)
        {
            ModeBannerText.Text = "本地 OCR 识别：请框选或点击包含文字的区域";
            ShowModeBanner();
        }
        else if (_mode == CaptureOverlayMode.SelectForRecording)
        {
            ModeBannerText.Text = "屏幕录制：请框选或点击目标窗口区域（按 F 选中当前全屏）";
            ShowModeBanner();
        }
        else
        {
            ModeBannerText.Text = "拖拽框选区域 · 单击自动选中窗口 · C 复制色值 · F 当前全屏 · Esc 退出";
            ShowModeBanner();
        }

        // Trigger initial hover update
        if (Win32.GetCursorPos(out var pt))
        {
            var dip = PhysicalToDip(pt.X - _virtualBounds.X, pt.Y - _virtualBounds.Y);
            UpdateHoverAndMagnifier(dip, pt.X - _virtualBounds.X, pt.Y - _virtualBounds.Y);
        }
    }

    private void ShowModeBanner()
    {
        ModeBanner.Visibility = Visibility.Visible;
        ModeBanner.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var mon = ScreenCaptureService.GetCurrentMonitorBounds();
        var monTopLeft = PhysicalToDip(mon.X - _virtualBounds.X, mon.Y - _virtualBounds.Y);
        var monBottomRight = PhysicalToDip(mon.Right - _virtualBounds.X, mon.Bottom - _virtualBounds.Y);
        double monWidth = monBottomRight.X - monTopLeft.X;

        Canvas.SetLeft(ModeBanner, monTopLeft.X + (monWidth - ModeBanner.DesiredSize.Width) / 2.0);
        Canvas.SetTop(ModeBanner, monTopLeft.Y + 18);
    }

    private void BuildColorSwatches()
    {
        ColorSwatchesPanel.Children.Clear();
        foreach (var color in PaletteColors)
        {
            var border = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(color),
                BorderBrush = color == _activeColor ? System.Windows.Media.Brushes.White : new SolidColorBrush(System.Windows.Media.Color.FromRgb(75, 85, 99)),
                BorderThickness = color == _activeColor ? new Thickness(2.2) : new Thickness(1),
                Margin = new Thickness(3, 0, 3, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = color
            };
            border.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                _activeColor = color;
                RefreshColorSwatchBorders();
                InlineTextBox.Foreground = new SolidColorBrush(_activeColor);
            };
            ColorSwatchesPanel.Children.Add(border);
        }
    }

    private void RefreshColorSwatchBorders()
    {
        foreach (Border b in ColorSwatchesPanel.Children)
        {
            var c = (System.Windows.Media.Color)b.Tag;
            bool selected = c == _activeColor;
            b.BorderBrush = selected ? System.Windows.Media.Brushes.White : new SolidColorBrush(System.Windows.Media.Color.FromRgb(75, 85, 99));
            b.BorderThickness = selected ? new Thickness(2.2) : new Thickness(1);
        }
    }

    private double ScaleX => ActualWidth > 0 ? _virtualBounds.Width / ActualWidth : 1.0;
    private double ScaleY => ActualHeight > 0 ? _virtualBounds.Height / ActualHeight : 1.0;

    private (int px, int py) DipToPhysical(System.Windows.Point dip)
    {
        int x = Math.Clamp((int)Math.Round(dip.X * ScaleX), 0, _virtualBounds.Width - 1);
        int y = Math.Clamp((int)Math.Round(dip.Y * ScaleY), 0, _virtualBounds.Height - 1);
        return (x, y);
    }

    private (int px, int py) DipToPhysicalEdge(System.Windows.Point dip)
    {
        int x = Math.Clamp((int)Math.Round(dip.X * ScaleX), 0, _virtualBounds.Width);
        int y = Math.Clamp((int)Math.Round(dip.Y * ScaleY), 0, _virtualBounds.Height);
        return (x, y);
    }

    private System.Windows.Point PhysicalToDip(double px, double py) =>
        new(px / ScaleX, py / ScaleY);

    private Rect PhysicalRectToDip(RectI r) =>
        new(r.X / ScaleX, r.Y / ScaleY, r.Width / ScaleX, r.Height / ScaleY);

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_activeTool != AnnotationTool.None)
            {
                ClearActiveTool();
                e.Handled = true;
                return;
            }
            Finish(CaptureOverlayOutcome.Cancelled);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _hasSelection)
        {
            Finish(CaptureOverlayOutcome.Copy);
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == 0 && !_hasSelection)
        {
            CopyCurrentColor();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _hasSelection)
        {
            Finish(CaptureOverlayOutcome.Copy);
            e.Handled = true;
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _hasSelection)
        {
            Finish(CaptureOverlayOutcome.Save);
            e.Handled = true;
        }
        else if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                RedoLastAnnotation();
            else
                UndoLastAnnotation();
            e.Handled = true;
        }
        else if (e.Key == Key.Y && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            RedoLastAnnotation();
            e.Handled = true;
        }
        else if (_hasSelection && (Keyboard.Modifiers & ModifierKeys.Control) == 0 && _mode == CaptureOverlayMode.Normal && TryHandleToolShortcut(e.Key))
        {
            e.Handled = true;
        }
        else if (e.Key is Key.LeftShift or Key.RightShift && !_hasSelection)
        {
            _colorFormatRgb = !_colorFormatRgb;
            UpdateMagnifierColorText();
            e.Handled = true;
        }
        else if (e.Key == Key.F && !_hasSelection)
        {
            // Select current monitor fullscreen
            var mon = ScreenCaptureService.GetCurrentMonitorBounds();
            _selection = new RectI(mon.X - _virtualBounds.X, mon.Y - _virtualBounds.Y, mon.Width, mon.Height);
            _hasSelection = true;
            HoverBorder.Visibility = Visibility.Collapsed;
            MagnifierPanel.Visibility = Visibility.Collapsed;
            ModeBanner.Visibility = Visibility.Collapsed;
            UpdateSelectionVisuals();
            CheckAutoCompleteModes();
            e.Handled = true;
        }
        else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            // Select entire virtual desktop
            _selection = new RectI(0, 0, _virtualBounds.Width, _virtualBounds.Height);
            _hasSelection = true;
            HoverBorder.Visibility = Visibility.Collapsed;
            MagnifierPanel.Visibility = Visibility.Collapsed;
            ModeBanner.Visibility = Visibility.Collapsed;
            UpdateSelectionVisuals();
            CheckAutoCompleteModes();
            e.Handled = true;
        }
        else if (_hasSelection && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
            int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            int dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            int nx = Math.Clamp(_selection.X + dx, 0, _virtualBounds.Width - _selection.Width);
            int ny = Math.Clamp(_selection.Y + dy, 0, _virtualBounds.Height - _selection.Height);
            _selection = new RectI(nx, ny, _selection.Width, _selection.Height);
            UpdateSelectionVisuals();
            e.Handled = true;
        }
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            return;
        }

        if (_hasSelection)
        {
            // Right-click resets selection back to window/region picking mode
            _hasSelection = false;
            _selection = default;
            _annotations.Clear();
            _redoStack.Clear();
            _nextNumberIndex = 1;
            ClearActiveTool();
            RedrawCommittedAnnotations();
            ActiveAnnotationCanvas.Children.Clear();
            SelectionBorder.Visibility = Visibility.Collapsed;
            ToolbarContainer.Visibility = Visibility.Collapsed;
            HideHandles();
            InfoBadge.Visibility = Visibility.Collapsed;
            ModeBanner.Visibility = Visibility.Visible;
            UpdateDimOverlay();
            Cursor = System.Windows.Input.Cursors.Cross;
        }
        else
        {
            Finish(CaptureOverlayOutcome.Cancelled);
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOverToolbar(e.OriginalSource as DependencyObject))
            return;

        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineText();
            return;
        }

        var dip = e.GetPosition(OverlayCanvas);
        var (px, py) = DipToPhysical(dip);
        _dragStartDip = dip;
        _dragStartPx = new System.Windows.Point(px, py);
        _dragMovedSignificantly = false;

        if (!_hasSelection)
        {
            _dragMode = DragMode.Creating;
            _selectionAtDragStart = new RectI(px, py, 0, 0);
            ModeBanner.Visibility = Visibility.Collapsed;
            CaptureMouse();
            return;
        }

        // If annotation tool is active and click is inside selection, draw annotation
        if (_activeTool != AnnotationTool.None && _selection.Contains(px, py))
        {
            if (_activeTool == AnnotationTool.Text)
            {
                BeginInlineText(dip, px, py);
                return;
            }
            if (_activeTool == AnnotationTool.Number)
            {
                var numItem = new NumberAnnotation
                {
                    StrokeColor = _activeColor,
                    StrokeThickness = _activeThickness,
                    Center = new System.Windows.Point(px, py),
                    Number = _nextNumberIndex++,
                    Radius = Math.Max(12, _activeThickness * 3.1)
                };
                _annotations.Add(numItem);
                _redoStack.Clear();
                RenderAnnotationItem(AnnotationCanvas, numItem, ScaleX, ScaleY);
                return;
            }

            _dragMode = DragMode.Annotating;
            StartAnnotation(px, py);
            CaptureMouse();
            return;
        }

        // Check resize handles first
        var hit = HitTestSelection(dip);
        if (hit != DragMode.None)
        {
            // Check double-click inside selection to confirm quickly
            if (hit == DragMode.Moving)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastClickTime).TotalMilliseconds < 320)
                {
                    Finish(CaptureOverlayOutcome.Copy);
                    return;
                }
                _lastClickTime = now;
            }

            _dragMode = hit;
            _selectionAtDragStart = _selection;
            CaptureMouse();
        }
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var dip = e.GetPosition(OverlayCanvas);
        var (px, py) = DipToPhysical(dip);
        var (edgePx, edgePy) = DipToPhysicalEdge(dip);
        _currentCursorPxX = px;
        _currentCursorPxY = py;

        if (_dragMode == DragMode.None)
        {
            if (!_hasSelection)
            {
                UpdateHoverAndMagnifier(dip, px, py);
            }
            else
            {
                UpdateCursorForSelection(dip);
            }
            return;
        }

        if (Math.Abs(dip.X - _dragStartDip.X) > 4 || Math.Abs(dip.Y - _dragStartDip.Y) > 4)
        {
            _dragMovedSignificantly = true;
        }

        switch (_dragMode)
        {
            case DragMode.Creating:
            {
                HoverBorder.Visibility = Visibility.Collapsed;
                _selection = RectI.FromLTRB((int)_dragStartPx.X, (int)_dragStartPx.Y, edgePx, edgePy);
                _hasSelection = !_selection.IsEmpty;
                UpdateSelectionVisuals(showToolbar: false);
                UpdateMagnifier(dip, px, py);
                break;
            }
            case DragMode.Moving:
            {
                int dx = px - (int)_dragStartPx.X;
                int dy = py - (int)_dragStartPx.Y;
                int nx = Math.Clamp(_selectionAtDragStart.X + dx, 0, _virtualBounds.Width - _selectionAtDragStart.Width);
                int ny = Math.Clamp(_selectionAtDragStart.Y + dy, 0, _virtualBounds.Height - _selectionAtDragStart.Height);
                _selection = new RectI(nx, ny, _selectionAtDragStart.Width, _selectionAtDragStart.Height);
                UpdateSelectionVisuals(showToolbar: false);
                break;
            }
            case DragMode.ResizeNW:
            case DragMode.ResizeN:
            case DragMode.ResizeNE:
            case DragMode.ResizeE:
            case DragMode.ResizeSE:
            case DragMode.ResizeS:
            case DragMode.ResizeSW:
            case DragMode.ResizeW:
            {
                ApplyResize(edgePx, edgePy);
                UpdateSelectionVisuals(showToolbar: false);
                UpdateMagnifier(dip, px, py);
                break;
            }
            case DragMode.Annotating:
            {
                UpdateCurrentAnnotation(px, py);
                break;
            }
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        var prevDrag = _dragMode;
        _dragMode = DragMode.None;
        ReleaseMouseCapture();
        MagnifierPanel.Visibility = Visibility.Collapsed;

        if (prevDrag == DragMode.Creating)
        {
            if (!_dragMovedSignificantly && _hoveredWindow is not null)
            {
                // Single click -> lock onto hovered window!
                var wb = _hoveredWindow.Bounds;
                _selection = new RectI(wb.X - _virtualBounds.X, wb.Y - _virtualBounds.Y, wb.Width, wb.Height);
                _hasSelection = !_selection.IsEmpty;
                HoverBorder.Visibility = Visibility.Collapsed;
            }

            if (_selection.Width < 4 || _selection.Height < 4)
            {
                _hasSelection = false;
                _selection = default;
                SelectionBorder.Visibility = Visibility.Collapsed;
                InfoBadge.Visibility = Visibility.Collapsed;
                UpdateDimOverlay();
                return;
            }

            UpdateSelectionVisuals(showToolbar: true);
            CheckAutoCompleteModes();
        }
        else if (prevDrag == DragMode.Annotating)
        {
            if (_currentDrawingAnnotation is not null)
            {
                _annotations.Add(_currentDrawingAnnotation);
                _redoStack.Clear();
                RenderAnnotationItem(AnnotationCanvas, _currentDrawingAnnotation, ScaleX, ScaleY);
                ActiveAnnotationCanvas.Children.Clear();
                _currentDrawingAnnotation = null;
            }
        }
        else
        {
            UpdateSelectionVisuals(showToolbar: true);
        }
    }

    private void CheckAutoCompleteModes()
    {
        if (!_hasSelection) return;
        if (_mode == CaptureOverlayMode.SelectForScrolling)
        {
            Finish(CaptureOverlayOutcome.StartScrolling);
        }
        else if (_mode == CaptureOverlayMode.SelectForOcr)
        {
            Finish(CaptureOverlayOutcome.Ocr);
        }
        else if (_mode == CaptureOverlayMode.SelectForRecording)
        {
            Finish(CaptureOverlayOutcome.StartRecording);
        }
    }

    private void UpdateHoverAndMagnifier(System.Windows.Point dip, int px, int py)
    {
        int absX = px + _virtualBounds.X;
        int absY = py + _virtualBounds.Y;

        _hoveredWindow = _windows.FirstOrDefault(w => w.Bounds.Contains(absX, absY));
        if (_hoveredWindow is not null)
        {
            var rel = new RectI(
                _hoveredWindow.Bounds.X - _virtualBounds.X,
                _hoveredWindow.Bounds.Y - _virtualBounds.Y,
                _hoveredWindow.Bounds.Width,
                _hoveredWindow.Bounds.Height);
            var rDip = PhysicalRectToDip(rel);
            HoverBorder.Visibility = Visibility.Visible;
            Canvas.SetLeft(HoverBorder, rDip.X);
            Canvas.SetTop(HoverBorder, rDip.Y);
            HoverBorder.Width = rDip.Width;
            HoverBorder.Height = rDip.Height;

            string title = _hoveredWindow.Title.Length > 34
                ? _hoveredWindow.Title[..34] + "..."
                : _hoveredWindow.Title;
            InfoBadgeText.Text = $"{title}  ({rel.Width} × {rel.Height})";
            InfoBadge.Visibility = Visibility.Visible;
            PositionInfoBadge(rDip);
        }
        else
        {
            HoverBorder.Visibility = Visibility.Collapsed;
            InfoBadge.Visibility = Visibility.Collapsed;
        }

        UpdateMagnifier(dip, px, py);
    }

    private void UpdateMagnifier(System.Windows.Point dip, int px, int py)
    {
        const int grid = 11;
        const int half = grid / 2;

        int srcW = _fullBitmap.Width;
        int srcH = _fullBitmap.Height;
        int idx = 0;

        for (int dy = -half; dy <= half; dy++)
        {
            int sy = py + dy;
            int rowOff = sy * _fullStride;
            for (int dx = -half; dx <= half; dx++)
            {
                int sx = px + dx;
                if (sx >= 0 && sx < srcW && sy >= 0 && sy < srcH)
                {
                    int p = rowOff + sx * 4;
                    byte b = _fullBgraBytes[p];
                    byte g = _fullBgraBytes[p + 1];
                    byte r = _fullBgraBytes[p + 2];
                    _magnifierPixels[idx++] = b;
                    _magnifierPixels[idx++] = g;
                    _magnifierPixels[idx++] = r;
                    _magnifierPixels[idx++] = 255;

                    if (dx == 0 && dy == 0)
                    {
                        _currentPixelColor = System.Drawing.Color.FromArgb(255, r, g, b);
                    }
                }
                else
                {
                    _magnifierPixels[idx++] = 20;
                    _magnifierPixels[idx++] = 20;
                    _magnifierPixels[idx++] = 20;
                    _magnifierPixels[idx++] = 255;
                }
            }
        }

        _magnifierBitmap.WritePixels(new Int32Rect(0, 0, grid, grid), _magnifierPixels, grid * 4, 0);
        UpdateMagnifierColorText();
        CursorPosText.Text = $"POS: {px + _virtualBounds.X}, {py + _virtualBounds.Y}";

        MagnifierPanel.Visibility = Visibility.Visible;
        var monDip = GetMonitorDipBoundsForPhysicalPoint(px, py);
        double panelW = 158;
        double panelH = 205;
        double left = dip.X + 20;
        double top = dip.Y + 20;

        if (left + panelW > monDip.Right - 8) left = dip.X - panelW - 18;
        if (top + panelH > monDip.Bottom - 8) top = dip.Y - panelH - 18;
        Canvas.SetLeft(MagnifierPanel, Math.Clamp(left, monDip.Left + 6, Math.Max(monDip.Left + 6, monDip.Right - panelW - 6)));
        Canvas.SetTop(MagnifierPanel, Math.Clamp(top, monDip.Top + 6, Math.Max(monDip.Top + 6, monDip.Bottom - panelH - 6)));
    }

    private void UpdateMagnifierColorText()
    {
        var c = _currentPixelColor;
        ColorSwatchBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(c.R, c.G, c.B));
        ColorValueText.Text = _colorFormatRgb
            ? $"RGB({c.R},{c.G},{c.B})"
            : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    private void CopyCurrentColor()
    {
        var c = _currentPixelColor;
        string value = _colorFormatRgb
            ? $"rgb({c.R}, {c.G}, {c.B})"
            : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        ImageExportService.CopyTextToClipboard(value);
        ShowToast($"已复制色值 {value}");
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.Visibility = Visibility.Visible;
        ToastBorder.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var pt = PhysicalToDip(_currentCursorPxX, _currentCursorPxY);
        var monDip = GetMonitorDipBoundsForPhysicalPoint(_currentCursorPxX, _currentCursorPxY);
        double minLeft = monDip.Left + 10;
        double maxLeft = Math.Max(minLeft, monDip.Right - ToastBorder.DesiredSize.Width - 10);
        Canvas.SetLeft(ToastBorder, Math.Clamp(pt.X - ToastBorder.DesiredSize.Width / 2, minLeft, maxLeft));
        Canvas.SetTop(ToastBorder, Math.Max(monDip.Top + 10, pt.Y - 40));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void UpdateSelectionVisuals(bool showToolbar = true)
    {
        UpdateDimOverlay();
        if (!_hasSelection) return;

        var r = PhysicalRectToDip(_selection);

        SelectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, r.X);
        Canvas.SetTop(SelectionBorder, r.Y);
        SelectionBorder.Width = Math.Max(1, r.Width);
        SelectionBorder.Height = Math.Max(1, r.Height);

        // Clip annotation canvases to selection
        var clipGeom = new RectangleGeometry(r);
        AnnotationCanvas.Clip = clipGeom;
        ActiveAnnotationCanvas.Clip = clipGeom;

        PositionHandle(HandleNW, r.Left, r.Top);
        PositionHandle(HandleN, r.Left + r.Width / 2, r.Top);
        PositionHandle(HandleNE, r.Right, r.Top);
        PositionHandle(HandleE, r.Right, r.Top + r.Height / 2);
        PositionHandle(HandleSE, r.Right, r.Bottom);
        PositionHandle(HandleS, r.Left + r.Width / 2, r.Bottom);
        PositionHandle(HandleSW, r.Left, r.Bottom);
        PositionHandle(HandleW, r.Left, r.Top + r.Height / 2);

        InfoBadgeText.Text = $"{_selection.Width} × {_selection.Height} px";
        InfoBadge.Visibility = Visibility.Visible;
        PositionInfoBadge(r);

        if (showToolbar && _mode == CaptureOverlayMode.Normal)
        {
            ToolbarContainer.Visibility = Visibility.Visible;
            PositionToolbar(r);
        }
        else
        {
            ToolbarContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void PositionHandle(FrameworkElement handle, double cx, double cy)
    {
        handle.Visibility = Visibility.Visible;
        Canvas.SetLeft(handle, cx - handle.Width / 2);
        Canvas.SetTop(handle, cy - handle.Height / 2);
    }

    private void HideHandles()
    {
        HandleNW.Visibility = HandleN.Visibility = HandleNE.Visibility = HandleE.Visibility =
        HandleSE.Visibility = HandleS.Visibility = HandleSW.Visibility = HandleW.Visibility = Visibility.Collapsed;
    }

    private void PositionInfoBadge(Rect selectionDip)
    {
        InfoBadge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = InfoBadge.DesiredSize.Width;
        double bh = InfoBadge.DesiredSize.Height;

        int refX = _hasSelection ? _selection.X + _selection.Width / 2 : _currentCursorPxX;
        int refY = _hasSelection ? _selection.Y + _selection.Height / 2 : _currentCursorPxY;
        var monDip = GetMonitorDipBoundsForPhysicalPoint(refX, refY);

        double left = Math.Clamp(selectionDip.Left, monDip.Left + 6, Math.Max(monDip.Left + 6, monDip.Right - bw - 6));
        double top = selectionDip.Top - bh - 6;
        if (top < monDip.Top + 6) top = selectionDip.Top + 6;
        Canvas.SetLeft(InfoBadge, left);
        Canvas.SetTop(InfoBadge, top);
    }

    private void PositionToolbar(Rect selectionDip)
    {
        ToolbarContainer.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = ToolbarContainer.DesiredSize.Width;
        double th = ToolbarContainer.DesiredSize.Height;

        var monDip = GetMonitorDipBoundsForPhysicalPoint(_selection.X + _selection.Width / 2, _selection.Y + _selection.Height / 2);

        double left = selectionDip.Right - tw;
        if (left < monDip.Left + 8) left = Math.Max(monDip.Left + 8, selectionDip.Left);
        if (left + tw > monDip.Right - 8) left = Math.Max(monDip.Left + 8, monDip.Right - tw - 8);

        double top = selectionDip.Bottom + 8;
        if (top + th > monDip.Bottom - 8)
        {
            top = selectionDip.Top - th - 8;
            if (top < monDip.Top + 8)
            {
                top = Math.Clamp(selectionDip.Bottom - th - 8, monDip.Top + 8, Math.Max(monDip.Top + 8, monDip.Bottom - th - 8));
            }
        }

        Canvas.SetLeft(ToolbarContainer, left);
        Canvas.SetTop(ToolbarContainer, top);
    }

    private void UpdateDimOverlay()
    {
        var fullGeom = new RectangleGeometry(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
        if (_hasSelection && !_selection.IsEmpty)
        {
            var selGeom = new RectangleGeometry(PhysicalRectToDip(_selection));
            DimOverlayPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeom, selGeom);
        }
        else
        {
            DimOverlayPath.Data = fullGeom;
        }
    }

    private DragMode HitTestSelection(System.Windows.Point dip)
    {
        var r = PhysicalRectToDip(_selection);
        const double tol = 8.0;

        bool nearL = Math.Abs(dip.X - r.Left) <= tol;
        bool nearR = Math.Abs(dip.X - r.Right) <= tol;
        bool nearT = Math.Abs(dip.Y - r.Top) <= tol;
        bool nearB = Math.Abs(dip.Y - r.Bottom) <= tol;
        bool withinX = dip.X >= r.Left - tol && dip.X <= r.Right + tol;
        bool withinY = dip.Y >= r.Top - tol && dip.Y <= r.Bottom + tol;

        if (nearL && nearT) return DragMode.ResizeNW;
        if (nearR && nearT) return DragMode.ResizeNE;
        if (nearR && nearB) return DragMode.ResizeSE;
        if (nearL && nearB) return DragMode.ResizeSW;
        if (nearT && withinX) return DragMode.ResizeN;
        if (nearB && withinX) return DragMode.ResizeS;
        if (nearL && withinY) return DragMode.ResizeW;
        if (nearR && withinY) return DragMode.ResizeE;

        if (r.Contains(dip)) return DragMode.Moving;
        return DragMode.None;
    }

    private void UpdateCursorForSelection(System.Windows.Point dip)
    {
        if (_activeTool != AnnotationTool.None)
        {
            var r = PhysicalRectToDip(_selection);
            if (r.Contains(dip))
            {
                Cursor = _activeTool == AnnotationTool.Text
                    ? System.Windows.Input.Cursors.IBeam
                    : System.Windows.Input.Cursors.Cross;
                return;
            }
        }

        Cursor = HitTestSelection(dip) switch
        {
            DragMode.ResizeNW or DragMode.ResizeSE => System.Windows.Input.Cursors.SizeNWSE,
            DragMode.ResizeNE or DragMode.ResizeSW => System.Windows.Input.Cursors.SizeNESW,
            DragMode.ResizeN or DragMode.ResizeS => System.Windows.Input.Cursors.SizeNS,
            DragMode.ResizeW or DragMode.ResizeE => System.Windows.Input.Cursors.SizeWE,
            DragMode.Moving => System.Windows.Input.Cursors.SizeAll,
            _ => System.Windows.Input.Cursors.Arrow
        };
    }

    private void ApplyResize(int px, int py)
    {
        int l = _selectionAtDragStart.Left;
        int t = _selectionAtDragStart.Top;
        int r = _selectionAtDragStart.Right;
        int b = _selectionAtDragStart.Bottom;

        switch (_dragMode)
        {
            case DragMode.ResizeNW: l = px; t = py; break;
            case DragMode.ResizeN:  t = py; break;
            case DragMode.ResizeNE: r = px; t = py; break;
            case DragMode.ResizeE:  r = px; break;
            case DragMode.ResizeSE: r = px; b = py; break;
            case DragMode.ResizeS:  b = py; break;
            case DragMode.ResizeSW: l = px; b = py; break;
            case DragMode.ResizeW:  l = px; break;
        }

        _selection = RectI.FromLTRB(
            Math.Clamp(l, 0, _virtualBounds.Width),
            Math.Clamp(t, 0, _virtualBounds.Height),
            Math.Clamp(r, 0, _virtualBounds.Width),
            Math.Clamp(b, 0, _virtualBounds.Height));
    }

    private bool IsOverToolbar(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source == ToolbarContainer || source == InlineTextBox) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    // ---- Annotation handling ----

    private bool TryHandleToolShortcut(Key key)
    {
        AnnotationTool? target = key switch
        {
            Key.R => AnnotationTool.Rectangle,
            Key.E => AnnotationTool.Ellipse,
            Key.A => AnnotationTool.Arrow,
            Key.B => AnnotationTool.Brush,
            Key.H => AnnotationTool.Highlighter,
            Key.M => AnnotationTool.Mosaic,
            Key.U => AnnotationTool.Blur,
            Key.N => AnnotationTool.Number,
            Key.T => AnnotationTool.Text,
            Key.Q => null,
            _ => null
        };

        if (key == Key.Q)
        {
            Finish(CaptureOverlayOutcome.QuickSave);
            return true;
        }

        if (target is null) return false;
        SelectTool(target.Value);
        return true;
    }

    private void SelectTool(AnnotationTool tool)
    {
        if (_activeTool == tool)
        {
            ClearActiveTool();
            return;
        }

        _activeTool = tool;
        BtnRect.IsChecked = tool == AnnotationTool.Rectangle;
        BtnEllipse.IsChecked = tool == AnnotationTool.Ellipse;
        BtnArrow.IsChecked = tool == AnnotationTool.Arrow;
        BtnBrush.IsChecked = tool == AnnotationTool.Brush;
        BtnHighlighter.IsChecked = tool == AnnotationTool.Highlighter;
        BtnMosaic.IsChecked = tool == AnnotationTool.Mosaic;
        BtnBlur.IsChecked = tool == AnnotationTool.Blur;
        BtnNumber.IsChecked = tool == AnnotationTool.Number;
        BtnText.IsChecked = tool == AnnotationTool.Text;

        // Mosaic & Blur don't use stroke color — hide color swatches for clarity
        bool usesColor = tool is not (AnnotationTool.Mosaic or AnnotationTool.Blur);
        ColorDivider.Visibility = usesColor ? Visibility.Visible : Visibility.Collapsed;
        ColorSwatchesPanel.Visibility = usesColor ? Visibility.Visible : Visibility.Collapsed;

        StyleSubBar.Visibility = Visibility.Visible;
        PositionToolbar(PhysicalRectToDip(_selection));
    }

    private void StartAnnotation(int px, int py)
    {
        AnnotationItem? item = _activeTool switch
        {
            AnnotationTool.Rectangle => new RectAnnotation { StrokeColor = _activeColor, StrokeThickness = _activeThickness, Bounds = new Rect(px, py, 0, 0) },
            AnnotationTool.Ellipse => new EllipseAnnotation { StrokeColor = _activeColor, StrokeThickness = _activeThickness, Bounds = new Rect(px, py, 0, 0) },
            AnnotationTool.Arrow => new ArrowAnnotation { StrokeColor = _activeColor, StrokeThickness = _activeThickness, Start = new System.Windows.Point(px, py), End = new System.Windows.Point(px, py) },
            AnnotationTool.Brush => CreateBrush(px, py),
            AnnotationTool.Highlighter => CreateHighlighter(px, py),
            AnnotationTool.Mosaic => CreateMosaic(px, py),
            AnnotationTool.Blur => new BlurAnnotation { StrokeThickness = _activeThickness, Bounds = new Rect(px, py, 0, 0), BlurRadius = (int)Math.Clamp(_activeThickness * 2.2, 5, 20) },
            _ => null
        };

        if (item is not null)
        {
            _currentDrawingAnnotation = item;
            RedrawActiveAnnotation();
        }
    }

    private BrushAnnotation CreateBrush(int px, int py)
    {
        var b = new BrushAnnotation { StrokeColor = _activeColor, StrokeThickness = _activeThickness };
        b.Points.Add(new System.Windows.Point(px, py));
        return b;
    }

    private HighlighterAnnotation CreateHighlighter(int px, int py)
    {
        var h = new HighlighterAnnotation { StrokeColor = _activeColor, StrokeThickness = _activeThickness };
        h.Points.Add(new System.Windows.Point(px, py));
        return h;
    }

    private MosaicAnnotation CreateMosaic(int px, int py)
    {
        var m = new MosaicAnnotation
        {
            StrokeColor = _activeColor,
            StrokeThickness = _activeThickness,
            BlockSize = (int)Math.Max(8, _activeThickness * 2.5),
            Radius = Math.Max(12, _activeThickness * 3.5)
        };
        m.Points.Add(new System.Windows.Point(px, py));
        return m;
    }

    private void UpdateCurrentAnnotation(int px, int py)
    {
        if (_currentDrawingAnnotation is null) return;
        bool constrain = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (_currentDrawingAnnotation)
        {
            case RectAnnotation rect:
                rect.Bounds = BuildConstrainedRect(_dragStartPx.X, _dragStartPx.Y, px, py, constrain);
                break;
            case EllipseAnnotation ellipse:
                ellipse.Bounds = BuildConstrainedRect(_dragStartPx.X, _dragStartPx.Y, px, py, constrain);
                break;
            case BlurAnnotation blur:
                blur.Bounds = BuildConstrainedRect(_dragStartPx.X, _dragStartPx.Y, px, py, constrain);
                break;
            case ArrowAnnotation arrow:
                if (constrain)
                {
                    double dx = px - _dragStartPx.X;
                    double dy = py - _dragStartPx.Y;
                    double angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4.0)) * (Math.PI / 4.0);
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    arrow.End = new System.Windows.Point(_dragStartPx.X + Math.Cos(angle) * len, _dragStartPx.Y + Math.Sin(angle) * len);
                }
                else
                {
                    arrow.End = new System.Windows.Point(px, py);
                }
                break;
            case BrushAnnotation brush:
                brush.Points.Add(new System.Windows.Point(px, py));
                break;
            case HighlighterAnnotation hl:
                hl.Points.Add(new System.Windows.Point(px, py));
                break;
            case MosaicAnnotation mosaic:
                mosaic.Points.Add(new System.Windows.Point(px, py));
                break;
        }

        RedrawActiveAnnotation();
    }

    private static Rect BuildConstrainedRect(double x0, double y0, double x1, double y1, bool square)
    {
        double dx = x1 - x0;
        double dy = y1 - y0;
        if (square)
        {
            double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            x1 = x0 + (dx >= 0 ? side : -side);
            y1 = y0 + (dy >= 0 ? side : -side);
        }
        return new Rect(Math.Min(x0, x1), Math.Min(y0, y1), Math.Abs(x1 - x0), Math.Abs(y1 - y0));
    }

    private double CurrentTextFontSizePx => Math.Max(16, _activeThickness * 4.8);

    private void BeginInlineText(System.Windows.Point dip, int px, int py)
    {
        InlineTextBox.Text = string.Empty;
        InlineTextBox.Foreground = new SolidColorBrush(_activeColor);
        InlineTextBox.FontSize = CurrentTextFontSizePx / ScaleY;
        InlineTextBox.Tag = new System.Windows.Point(px, py);

        var monDip = GetMonitorDipBoundsForPhysicalPoint(px, py);
        double left = Math.Clamp(dip.X, monDip.Left + 4, Math.Max(monDip.Left + 4, monDip.Right - 110));
        double top = Math.Clamp(dip.Y - 4, monDip.Top + 4, Math.Max(monDip.Top + 4, monDip.Bottom - 40));
        Canvas.SetLeft(InlineTextBox, left);
        Canvas.SetTop(InlineTextBox, top);
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void InlineTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            CommitInlineText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            InlineTextBox.Visibility = Visibility.Collapsed;
            Focus();
            e.Handled = true;
        }
    }

    private void InlineTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineText();
        }
    }

    private void CommitInlineText()
    {
        string text = InlineTextBox.Text.TrimEnd();
        InlineTextBox.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(text) && InlineTextBox.Tag is System.Windows.Point pxPos)
        {
            var item = new TextAnnotation
            {
                StrokeColor = _activeColor,
                StrokeThickness = _activeThickness,
                Position = pxPos,
                Text = text,
                FontSize = CurrentTextFontSizePx
            };
            _annotations.Add(item);
            _redoStack.Clear();
            RenderAnnotationItem(AnnotationCanvas, item, ScaleX, ScaleY);
        }
        Focus();
    }

    private void UndoLastAnnotation()
    {
        if (_annotations.Count > 0)
        {
            var removed = _annotations[^1];
            _annotations.RemoveAt(_annotations.Count - 1);
            _redoStack.Push(removed);
            if (removed is NumberAnnotation)
            {
                _nextNumberIndex = Math.Max(1, _nextNumberIndex - 1);
            }
            RedrawCommittedAnnotations();
        }
    }

    private void RedoLastAnnotation()
    {
        if (_redoStack.Count > 0)
        {
            var item = _redoStack.Pop();
            _annotations.Add(item);
            if (item is NumberAnnotation num)
            {
                _nextNumberIndex = Math.Max(_nextNumberIndex, num.Number + 1);
            }
            RenderAnnotationItem(AnnotationCanvas, item, ScaleX, ScaleY);
        }
    }

    private void RedrawCommittedAnnotations()
    {
        AnnotationCanvas.Children.Clear();
        double sx = ScaleX;
        double sy = ScaleY;
        foreach (var item in _annotations)
        {
            RenderAnnotationItem(AnnotationCanvas, item, sx, sy);
        }
    }

    private void RedrawActiveAnnotation()
    {
        ActiveAnnotationCanvas.Children.Clear();
        if (_currentDrawingAnnotation is not null)
        {
            RenderAnnotationItem(ActiveAnnotationCanvas, _currentDrawingAnnotation, ScaleX, ScaleY);
        }
    }

    private void RenderAnnotationItem(Canvas targetCanvas, AnnotationItem item, double sx, double sy)
    {
        var brush = new SolidColorBrush(item.StrokeColor);
        brush.Freeze();
        double thickness = item.StrokeThickness / ((sx + sy) * 0.5);

        switch (item)
        {
            case RectAnnotation rect:
            {
                var shape = new System.Windows.Shapes.Rectangle
                {
                    Stroke = brush,
                    StrokeThickness = thickness,
                    Width = rect.Bounds.Width / sx,
                    Height = rect.Bounds.Height / sy
                };
                Canvas.SetLeft(shape, rect.Bounds.X / sx);
                Canvas.SetTop(shape, rect.Bounds.Y / sy);
                targetCanvas.Children.Add(shape);
                break;
            }
            case EllipseAnnotation ellipse:
            {
                var shape = new Ellipse
                {
                    Stroke = brush,
                    StrokeThickness = thickness,
                    Width = ellipse.Bounds.Width / sx,
                    Height = ellipse.Bounds.Height / sy
                };
                Canvas.SetLeft(shape, ellipse.Bounds.X / sx);
                Canvas.SetTop(shape, ellipse.Bounds.Y / sy);
                targetCanvas.Children.Add(shape);
                break;
            }
            case ArrowAnnotation arrow:
            {
                DrawArrowPreview(targetCanvas, arrow, brush, thickness, sx, sy);
                break;
            }
            case BrushAnnotation freehand when freehand.Points.Count >= 2:
            {
                var poly = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = thickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                foreach (var p in freehand.Points)
                {
                    poly.Points.Add(new System.Windows.Point(p.X / sx, p.Y / sy));
                }
                targetCanvas.Children.Add(poly);
                break;
            }
            case HighlighterAnnotation hl when hl.Points.Count >= 2:
            {
                var hlBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(105, item.StrokeColor.R, item.StrokeColor.G, item.StrokeColor.B));
                hlBrush.Freeze();
                var poly = new Polyline
                {
                    Stroke = hlBrush,
                    StrokeThickness = Math.Max(14 / ((sx + sy) * 0.5), thickness * 3.8),
                    StrokeStartLineCap = PenLineCap.Flat,
                    StrokeEndLineCap = PenLineCap.Flat,
                    StrokeLineJoin = PenLineJoin.Round
                };
                foreach (var p in hl.Points)
                {
                    poly.Points.Add(new System.Windows.Point(p.X / sx, p.Y / sy));
                }
                targetCanvas.Children.Add(poly);
                break;
            }
            case MosaicAnnotation mosaic when mosaic.Points.Count > 0:
            {
                DrawMosaicPreview(targetCanvas, mosaic, sx, sy);
                break;
            }
            case BlurAnnotation blur when blur.Bounds.Width >= 2 && blur.Bounds.Height >= 2:
            {
                DrawBlurPreview(targetCanvas, blur, sx, sy);
                break;
            }
            case NumberAnnotation num:
            {
                double rDip = Math.Max(11, num.Radius) / ((sx + sy) * 0.5);
                var textColor = (item.StrokeColor.R * 0.299 + item.StrokeColor.G * 0.587 + item.StrokeColor.B * 0.114) > 186
                    ? System.Windows.Media.Color.FromRgb(20, 24, 34)
                    : Colors.White;
                var badge = new Border
                {
                    Width = rDip * 2,
                    Height = rDip * 2,
                    CornerRadius = new CornerRadius(rDip),
                    Background = brush,
                    BorderBrush = System.Windows.Media.Brushes.White,
                    BorderThickness = new Thickness(1.8),
                    Child = new TextBlock
                    {
                        Text = num.Number.ToString(),
                        Foreground = new SolidColorBrush(textColor),
                        FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                        FontWeight = FontWeights.Bold,
                        FontSize = rDip * 1.12,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Canvas.SetLeft(badge, num.Center.X / sx - rDip);
                Canvas.SetTop(badge, num.Center.Y / sy - rDip);
                targetCanvas.Children.Add(badge);
                break;
            }
            case TextAnnotation text when !string.IsNullOrWhiteSpace(text.Text):
            {
                var tb = new TextBlock
                {
                    Text = text.Text,
                    Foreground = brush,
                    FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                    FontWeight = FontWeights.Bold,
                    FontSize = text.FontSize / sy,
                    Effect = new System.Windows.Media.Effects.DropShadowEffect
                    {
                        Color = Colors.Black,
                        BlurRadius = 2,
                        ShadowDepth = 1.5,
                        Opacity = 0.85
                    }
                };
                Canvas.SetLeft(tb, text.Position.X / sx);
                Canvas.SetTop(tb, text.Position.Y / sy);
                targetCanvas.Children.Add(tb);
                break;
            }
        }
    }

    private void DrawBlurPreview(Canvas targetCanvas, BlurAnnotation blur, double sx, double sy)
    {
        int x0 = Math.Clamp((int)Math.Floor(blur.Bounds.X), 0, _fullBitmap.Width - 1);
        int y0 = Math.Clamp((int)Math.Floor(blur.Bounds.Y), 0, _fullBitmap.Height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(blur.Bounds.Right), x0 + 1, _fullBitmap.Width);
        int y1 = Math.Clamp((int)Math.Ceiling(blur.Bounds.Bottom), y0 + 1, _fullBitmap.Height);
        int w = x1 - x0;
        int h = y1 - y0;
        if (w < 2 || h < 2) return;

        // Fast downsampled preview + WPF BlurEffect gives smooth real-time blur preview
        var cropped = new CroppedBitmap((BitmapSource)BackgroundImage.Source, new Int32Rect(x0, y0, w, h));
        var img = new System.Windows.Controls.Image
        {
            Source = cropped,
            Width = w / sx,
            Height = h / sy,
            Stretch = Stretch.Fill,
            Effect = new System.Windows.Media.Effects.BlurEffect { Radius = Math.Clamp(blur.BlurRadius * 1.6, 8, 28) }
        };
        var host = new Border
        {
            Width = w / sx,
            Height = h / sy,
            ClipToBounds = true,
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 56, 189, 248)),
            BorderThickness = new Thickness(1),
            Child = img
        };
        Canvas.SetLeft(host, x0 / sx);
        Canvas.SetTop(host, y0 / sy);
        targetCanvas.Children.Add(host);
    }

    private void DrawArrowPreview(Canvas targetCanvas, ArrowAnnotation arrow, SolidColorBrush brush, double thickness, double sx, double sy)
    {
        var p1 = new System.Windows.Point(arrow.Start.X / sx, arrow.Start.Y / sy);
        var p2 = new System.Windows.Point(arrow.End.X / sx, arrow.End.Y / sy);
        double dx = p2.X - p1.X;
        double dy = p2.Y - p1.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2) return;

        double ux = dx / len;
        double uy = dy / len;
        double headLen = Math.Min(len * 0.7, Math.Max(14, thickness * 4.5));
        double headWidth = Math.Max(9, thickness * 2.8);

        var line = new Line
        {
            X1 = p1.X,
            Y1 = p1.Y,
            X2 = p2.X - ux * (headLen * 0.7),
            Y2 = p2.Y - uy * (headLen * 0.7),
            Stroke = brush,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round
        };
        targetCanvas.Children.Add(line);

        var basePt = new System.Windows.Point(p2.X - ux * headLen, p2.Y - uy * headLen);
        var leftPt = new System.Windows.Point(basePt.X - uy * headWidth * 0.5, basePt.Y + ux * headWidth * 0.5);
        var rightPt = new System.Windows.Point(basePt.X + uy * headWidth * 0.5, basePt.Y - ux * headWidth * 0.5);

        var head = new Polygon
        {
            Fill = brush,
            Points = [p2, leftPt, rightPt]
        };
        targetCanvas.Children.Add(head);
    }

    private void DrawMosaicPreview(Canvas targetCanvas, MosaicAnnotation mosaic, double sx, double sy)
    {
        int block = Math.Clamp(mosaic.BlockSize, 6, 32);
        double radius = Math.Max(block, mosaic.Radius);
        int imgW = _fullBitmap.Width;
        int imgH = _fullBitmap.Height;

        var touched = new HashSet<(int bx, int by)>();
        int minBxAll = int.MaxValue, minByAll = int.MaxValue;
        int maxBxAll = int.MinValue, maxByAll = int.MinValue;

        foreach (var pt in mosaic.Points)
        {
            int minBx = Math.Max(0, (int)Math.Floor((pt.X - radius) / block));
            int maxBx = Math.Min((imgW - 1) / block, (int)Math.Floor((pt.X + radius) / block));
            int minBy = Math.Max(0, (int)Math.Floor((pt.Y - radius) / block));
            int maxBy = Math.Min((imgH - 1) / block, (int)Math.Floor((pt.Y + radius) / block));
            for (int by = minBy; by <= maxBy; by++)
            {
                for (int bx = minBx; bx <= maxBx; bx++)
                {
                    if (touched.Add((bx, by)))
                    {
                        if (bx < minBxAll) minBxAll = bx;
                        if (by < minByAll) minByAll = by;
                        if (bx > maxBxAll) maxBxAll = bx;
                        if (by > maxByAll) maxByAll = by;
                    }
                }
            }
        }

        if (touched.Count == 0) return;

        // Render all mosaic blocks into a single frozen DrawingImage (zero GetPixel, 1 UIElement)
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            double originDipX = (minBxAll * block) / sx;
            double originDipY = (minByAll * block) / sy;
            double bwDip = block / sx;
            double bhDip = block / sy;

            foreach (var (bx, by) in touched)
            {
                var fillBrush = GetOrComputeMosaicBlockBrush(block, bx, by);
                double x = (bx * block) / sx - originDipX;
                double y = (by * block) / sy - originDipY;
                dc.DrawRectangle(fillBrush, null, new Rect(x, y, bwDip + 0.5, bhDip + 0.5));
            }
        }
        group.Freeze();

        var drawingImage = new DrawingImage(group);
        drawingImage.Freeze();

        var img = new System.Windows.Controls.Image
        {
            Source = drawingImage,
            Stretch = Stretch.None,
            SnapsToDevicePixels = true
        };
        Canvas.SetLeft(img, (minBxAll * block) / sx);
        Canvas.SetTop(img, (minByAll * block) / sy);
        targetCanvas.Children.Add(img);
    }

    private SolidColorBrush GetOrComputeMosaicBlockBrush(int block, int bx, int by)
    {
        var key = (block, bx, by);
        if (_mosaicBrushCache.TryGetValue(key, out var cached))
            return cached;

        int x0 = bx * block;
        int y0 = by * block;
        int x1 = Math.Min(_fullBitmap.Width, x0 + block);
        int y1 = Math.Min(_fullBitmap.Height, y0 + block);

        long sumB = 0, sumG = 0, sumR = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            int rowOff = y * _fullStride;
            for (int x = x0; x < x1; x++)
            {
                int p = rowOff + x * 4;
                sumB += _fullBgraBytes[p];
                sumG += _fullBgraBytes[p + 1];
                sumR += _fullBgraBytes[p + 2];
                count++;
            }
        }

        byte r = count > 0 ? (byte)(sumR / count) : (byte)128;
        byte g = count > 0 ? (byte)(sumG / count) : (byte)128;
        byte b = count > 0 ? (byte)(sumB / count) : (byte)128;

        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        _mosaicBrushCache[key] = brush;
        return brush;
    }

    // ---- Toolbar events ----

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag && Enum.TryParse<AnnotationTool>(tag, out var tool))
        {
            SelectTool(tool);
        }
    }

    private void ClearActiveTool()
    {
        _activeTool = AnnotationTool.None;
        BtnRect.IsChecked = BtnEllipse.IsChecked = BtnArrow.IsChecked =
        BtnBrush.IsChecked = BtnHighlighter.IsChecked = BtnMosaic.IsChecked =
        BtnBlur.IsChecked = BtnNumber.IsChecked = BtnText.IsChecked = false;
        StyleSubBar.Visibility = Visibility.Collapsed;
    }

    private void SizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string s && double.TryParse(s, out double val))
        {
            _activeThickness = val;
            SizeSmallBtn.Background = btn == SizeSmallBtn ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)) : System.Windows.Media.Brushes.Transparent;
            SizeMedBtn.Background = btn == SizeMedBtn ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)) : System.Windows.Media.Brushes.Transparent;
            SizeLargeBtn.Background = btn == SizeLargeBtn ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)) : System.Windows.Media.Brushes.Transparent;
        }
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e) => UndoLastAnnotation();
    private void RedoButton_Click(object sender, RoutedEventArgs e) => RedoLastAnnotation();
    private void RecordButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.StartRecording);
    private void ScrollCaptureButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.StartScrolling);
    private void OcrButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.Ocr);
    private void PinButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.Pin);
    private void QuickSaveButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.QuickSave);
    private void SaveButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.Save);
    private void CancelButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.Cancelled);
    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => Finish(CaptureOverlayOutcome.Copy);

    private void Finish(CaptureOverlayOutcome outcome)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineText();
        }

        RectI absSelection = _hasSelection
            ? new RectI(_selection.X + _virtualBounds.X, _selection.Y + _virtualBounds.Y, _selection.Width, _selection.Height)
            : default;

        Bitmap? output = null;
        if (outcome is CaptureOverlayOutcome.Copy or CaptureOverlayOutcome.Save or CaptureOverlayOutcome.QuickSave or CaptureOverlayOutcome.Pin or CaptureOverlayOutcome.Ocr
            && _hasSelection && !_selection.IsEmpty)
        {
            output = ImageExportService.RenderAnnotatedRegion(_fullBitmap, _selection, _annotations);
        }

        Result = new CaptureOverlayResult(outcome, output, absSelection);
        Close();
    }
}
