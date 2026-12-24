using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly AppSettings _settings;
    private readonly CaptureHistoryService _historyService;
    private readonly Font _menuFont = new("Microsoft YaHei UI", 9.2f, FontStyle.Regular);
    private readonly DarkFluentMenuRenderer _menuRenderer = new();
    private readonly List<Bitmap> _menuIcons = [];

    public event Action? FlyoutRequested;
    public event Action? RegionCaptureRequested;
    public event Action<int>? DelayedCaptureRequested;
    public event Action? ScrollingCaptureRequested;
    public event Action? ScreenRecordRequested;
    public event Action? FullscreenMonitorRequested;
    public event Action? FullscreenAllMonitorsRequested;
    public event Action? PinClipboardRequested;
    public event Action? OcrCaptureRequested;
    public event Action<CaptureHistoryItem>? HistoryCopyRequested;
    public event Action<CaptureHistoryItem>? HistoryPinRequested;
    public event Action<CaptureHistoryItem>? HistoryOcrRequested;
    public event Action? ShowAllPinsRequested;
    public event Action? HideAllPinsRequested;
    public event Action? RestorePinClickThroughRequested;
    public event Action? CloseAllPinsRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayIconService(AppSettings settings, CaptureHistoryService historyService)
    {
        _settings = settings;
        _historyService = historyService;
        _trayIcon = LoadAppIcon();

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "SnapCraft 截图与录屏工具",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                FlyoutRequested?.Invoke();
            }
        };

        _historyService.HistoryChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(RebuildMenu);
        };

        RebuildMenu();
    }

    public void RebuildMenu()
    {
        DisposeMenuIcons();

        var menu = new ContextMenuStrip
        {
            Renderer = _menuRenderer,
            ShowImageMargin = true,
            ShowCheckMargin = false,
            Font = _menuFont,
            BackColor = Color.FromArgb(20, 25, 37),
            ForeColor = Color.FromArgb(241, 245, 249),
            Padding = new Padding(4, 6, 4, 6)
        };

        menu.Items.Add(CreateItem("区域 / 窗口截图", _settings.RegionCaptureHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(56, 189, 248), DrawRegionGlyph), () => RegionCaptureRequested?.Invoke()));

        var delayMenu = CreateParentItem("延时截图", DrawMenuIcon(Color.FromArgb(96, 165, 250), DrawClockGlyph));
        delayMenu.DropDownItems.Add(CreateItem("延时 3 秒截图", string.Empty,
            DrawMenuIcon(Color.FromArgb(96, 165, 250), DrawClockGlyph), () => DelayedCaptureRequested?.Invoke(3)));
        delayMenu.DropDownItems.Add(CreateItem("延时 5 秒截图", string.Empty,
            DrawMenuIcon(Color.FromArgb(96, 165, 250), DrawClockGlyph), () => DelayedCaptureRequested?.Invoke(5)));
        menu.Items.Add(delayMenu);

        menu.Items.Add(CreateItem("手动滚动长截图", _settings.ScrollingCaptureHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(34, 211, 238), DrawScrollGlyph), () => ScrollingCaptureRequested?.Invoke()));

        menu.Items.Add(CreateItem("区域 / 全屏录屏", _settings.ScreenRecordHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(244, 63, 94), DrawRecordGlyph), () => ScreenRecordRequested?.Invoke()));

        menu.Items.Add(CreateItem("全屏截图 (当前屏)", _settings.FullscreenCaptureHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(52, 211, 153), DrawFullscreenGlyph), () => FullscreenMonitorRequested?.Invoke()));

        menu.Items.Add(CreateItem("全屏截图 (所有显示器)", string.Empty,
            DrawMenuIcon(Color.FromArgb(45, 212, 191), DrawMultiMonitorGlyph), () => FullscreenAllMonitorsRequested?.Invoke()));

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(CreateItem("贴图剪贴板", _settings.PinClipboardHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(251, 191, 36), DrawPinGlyph), () => PinClipboardRequested?.Invoke()));

        var pinManageMenu = CreateParentItem("贴图管理", DrawMenuIcon(Color.FromArgb(251, 191, 36), DrawPinGlyph));
        pinManageMenu.DropDownItems.Add(CreateItem("显示全部贴图", string.Empty,
            DrawMenuIcon(Color.FromArgb(56, 189, 248), DrawRegionGlyph), () => ShowAllPinsRequested?.Invoke()));
        pinManageMenu.DropDownItems.Add(CreateItem("隐藏全部贴图", string.Empty,
            DrawMenuIcon(Color.FromArgb(148, 163, 184), DrawRegionGlyph), () => HideAllPinsRequested?.Invoke()));
        pinManageMenu.DropDownItems.Add(CreateItem("取消全部鼠标穿透", string.Empty,
            DrawMenuIcon(Color.FromArgb(244, 114, 182), DrawPinGlyph), () => RestorePinClickThroughRequested?.Invoke()));
        pinManageMenu.DropDownItems.Add(new ToolStripSeparator());
        pinManageMenu.DropDownItems.Add(CreateItem("关闭全部贴图", string.Empty,
            DrawMenuIcon(Color.FromArgb(248, 113, 113), DrawExitGlyph), () => CloseAllPinsRequested?.Invoke()));
        menu.Items.Add(pinManageMenu);

        menu.Items.Add(CreateItem("框选 OCR 识别", _settings.OcrCaptureHotkey.DisplayText,
            DrawMenuIcon(Color.FromArgb(167, 139, 250), DrawOcrGlyph), () => OcrCaptureRequested?.Invoke()));

        // Recent screenshot history submenu
        var historyMenu = CreateParentItem("最近截图历史", DrawMenuIcon(Color.FromArgb(148, 163, 184), DrawHistoryGlyph));
        var items = _historyService.GetItems();
        if (items.Count == 0)
        {
            var empty = new ToolStripMenuItem("（暂无截图记录）") { Enabled = false, ForeColor = Color.FromArgb(100, 116, 139) };
            historyMenu.DropDownItems.Add(empty);
        }
        else
        {
            foreach (var h in items)
            {
                var sub = CreateParentItem(h.DisplayTitle, DrawMenuIcon(Color.FromArgb(56, 189, 248), DrawRegionGlyph));
                sub.DropDownItems.Add(CreateItem("复制到剪贴板", string.Empty,
                    DrawMenuIcon(Color.FromArgb(56, 189, 248), DrawRegionGlyph), () => HistoryCopyRequested?.Invoke(h)));
                sub.DropDownItems.Add(CreateItem("置顶贴图", string.Empty,
                    DrawMenuIcon(Color.FromArgb(251, 191, 36), DrawPinGlyph), () => HistoryPinRequested?.Invoke(h)));
                sub.DropDownItems.Add(CreateItem("OCR 识别文字", string.Empty,
                    DrawMenuIcon(Color.FromArgb(167, 139, 250), DrawOcrGlyph), () => HistoryOcrRequested?.Invoke(h)));
                historyMenu.DropDownItems.Add(sub);
            }
            historyMenu.DropDownItems.Add(new ToolStripSeparator());
            historyMenu.DropDownItems.Add(CreateItem("清空历史记录", string.Empty,
                DrawMenuIcon(Color.FromArgb(248, 113, 113), DrawExitGlyph), () => _historyService.Clear()));
        }
        menu.Items.Add(historyMenu);

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(CreateItem("偏好设置...", string.Empty,
            DrawMenuIcon(Color.FromArgb(148, 163, 184), DrawSettingsGlyph), () => SettingsRequested?.Invoke()));

        menu.Items.Add(CreateItem("退出 SnapCraft", string.Empty,
            DrawMenuIcon(Color.FromArgb(248, 113, 113), DrawExitGlyph), () => ExitRequested?.Invoke()));

        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.ContextMenuStrip = menu;
    }

    private ToolStripMenuItem CreateParentItem(string title, Bitmap icon)
    {
        var item = new ToolStripMenuItem
        {
            Text = title,
            Image = icon,
            ForeColor = Color.FromArgb(236, 242, 250),
            Padding = new Padding(4, 5, 10, 5),
            ImageScaling = ToolStripItemImageScaling.None
        };
        if (item.DropDown is ToolStripDropDownMenu dd)
        {
            dd.Renderer = _menuRenderer;
            dd.BackColor = Color.FromArgb(20, 25, 37);
            dd.ForeColor = Color.FromArgb(241, 245, 249);
            dd.Font = _menuFont;
            dd.ShowImageMargin = true;
            dd.ShowCheckMargin = false;
        }
        return item;
    }

    private ToolStripMenuItem CreateItem(string title, string shortcut, Bitmap icon, Action onClick)
    {
        var item = new ToolStripMenuItem
        {
            Text = title,
            ShortcutKeyDisplayString = shortcut,
            Image = icon,
            ForeColor = Color.FromArgb(236, 242, 250),
            Padding = new Padding(4, 5, 10, 5),
            ImageScaling = ToolStripItemImageScaling.None
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    public void ShowBalloon(string title, string message)
    {
        if (!_settings.ShowNotifications) return;
        _notifyIcon.ShowBalloonTip(2000, title, message, ToolTipIcon.Info);
    }

    private Bitmap DrawMenuIcon(Color accent, Action<Graphics, Pen> drawGlyph)
    {
        var bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var pen = new Pen(accent, 1.65f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        drawGlyph(g, pen);
        _menuIcons.Add(bmp);
        return bmp;
    }

    private static void DrawRegionGlyph(Graphics g, Pen pen)
    {
        g.DrawRectangle(pen, 2.5f, 3.5f, 11f, 9f);
        g.DrawLine(pen, 5f, 8f, 11f, 8f);
        g.DrawLine(pen, 8f, 5.5f, 8f, 10.5f);
    }

    private static void DrawClockGlyph(Graphics g, Pen pen)
    {
        g.DrawEllipse(pen, 2.2f, 2.2f, 11.6f, 11.6f);
        g.DrawLine(pen, 8f, 4.8f, 8f, 8.2f);
        g.DrawLine(pen, 8f, 8.2f, 10.8f, 9.6f);
    }

    private static void DrawScrollGlyph(Graphics g, Pen pen)
    {
        g.DrawRectangle(pen, 3.5f, 1.8f, 9f, 12.4f);
        g.DrawLine(pen, 8f, 4.5f, 8f, 11.5f);
        g.DrawLines(pen, new[] { new PointF(6f, 9.5f), new PointF(8f, 11.7f), new PointF(10f, 9.5f) });
    }

    private static void DrawRecordGlyph(Graphics g, Pen pen)
    {
        g.DrawEllipse(pen, 2.2f, 2.2f, 11.6f, 11.6f);
        using var b = new SolidBrush(pen.Color);
        g.FillEllipse(b, 5.5f, 5.5f, 5f, 5f);
    }

    private static void DrawFullscreenGlyph(Graphics g, Pen pen)
    {
        g.DrawLines(pen, new[] { new PointF(2.5f, 6f), new PointF(2.5f, 2.5f), new PointF(6f, 2.5f) });
        g.DrawLines(pen, new[] { new PointF(10f, 2.5f), new PointF(13.5f, 2.5f), new PointF(13.5f, 6f) });
        g.DrawLines(pen, new[] { new PointF(2.5f, 10f), new PointF(2.5f, 13.5f), new PointF(6f, 13.5f) });
        g.DrawLines(pen, new[] { new PointF(10f, 13.5f), new PointF(13.5f, 13.5f), new PointF(13.5f, 10f) });
    }

    private static void DrawMultiMonitorGlyph(Graphics g, Pen pen)
    {
        g.DrawRectangle(pen, 1.8f, 3.5f, 6.2f, 6.5f);
        g.DrawRectangle(pen, 8.2f, 5.2f, 6f, 6.5f);
    }

    private static void DrawPinGlyph(Graphics g, Pen pen)
    {
        g.DrawLine(pen, 5.5f, 3.5f, 12.5f, 10.5f);
        g.DrawLine(pen, 9f, 7f, 3f, 13f);
        g.DrawLine(pen, 9f, 2.5f, 13.5f, 7f);
    }

    private static void DrawOcrGlyph(Graphics g, Pen pen)
    {
        g.DrawLines(pen, new[] { new PointF(2.5f, 5.5f), new PointF(2.5f, 2.5f), new PointF(5.5f, 2.5f) });
        g.DrawLines(pen, new[] { new PointF(10.5f, 2.5f), new PointF(13.5f, 2.5f), new PointF(13.5f, 5.5f) });
        g.DrawLines(pen, new[] { new PointF(2.5f, 10.5f), new PointF(2.5f, 13.5f), new PointF(5.5f, 13.5f) });
        g.DrawLines(pen, new[] { new PointF(10.5f, 13.5f), new PointF(13.5f, 13.5f), new PointF(13.5f, 10.5f) });
        g.DrawLine(pen, 5f, 6.5f, 11f, 6.5f);
        g.DrawLine(pen, 5f, 9.5f, 9.5f, 9.5f);
    }

    private static void DrawHistoryGlyph(Graphics g, Pen pen)
    {
        g.DrawArc(pen, 2.5f, 2.5f, 11f, 11f, 45, 290);
        g.DrawLine(pen, 8f, 5f, 8f, 8.2f);
        g.DrawLine(pen, 8f, 8.2f, 10.5f, 9.5f);
    }

    private static void DrawSettingsGlyph(Graphics g, Pen pen)
    {
        g.DrawEllipse(pen, 5.2f, 5.2f, 5.6f, 5.6f);
        g.DrawLine(pen, 8f, 2f, 8f, 3.5f);
        g.DrawLine(pen, 8f, 12.5f, 8f, 14f);
        g.DrawLine(pen, 2f, 8f, 3.5f, 8f);
        g.DrawLine(pen, 12.5f, 8f, 14f, 8f);
    }

    private static void DrawExitGlyph(Graphics g, Pen pen)
    {
        g.DrawLine(pen, 4f, 4f, 12f, 12f);
        g.DrawLine(pen, 12f, 4f, 4f, 12f);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/SnapCraft.ico"));
            if (streamInfo is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, new Size(32, 32));
            }
        }
        catch { }

        return CreateFallbackIcon();
    }

    private static Icon CreateFallbackIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgPath = CreateRoundedRect(new Rectangle(2, 2, 28, 28), 8);
        using var bgBrush = new LinearGradientBrush(new Point(0, 0), new Point(32, 32), Color.FromArgb(56, 189, 248), Color.FromArgb(79, 70, 229));
        g.FillPath(bgBrush, bgPath);

        using var pen = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen, new[] { new PointF(8, 13), new PointF(8, 8), new PointF(13, 8) });
        g.DrawLines(pen, new[] { new PointF(19, 8), new PointF(24, 8), new PointF(24, 13) });
        g.DrawLines(pen, new[] { new PointF(8, 19), new PointF(8, 24), new PointF(13, 24) });
        g.DrawLines(pen, new[] { new PointF(19, 24), new PointF(24, 24), new PointF(24, 19) });

        using var dotBrush = new SolidBrush(Color.White);
        g.FillEllipse(dotBrush, 13.5f, 13.5f, 5f, 5f);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            Win32.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void DisposeMenuIcons()
    {
        foreach (var bmp in _menuIcons)
        {
            bmp.Dispose();
        }
        _menuIcons.Clear();
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        DisposeMenuIcons();
        _menuFont.Dispose();
        _trayIcon.Dispose();
    }

    private sealed class DarkFluentMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkFluentMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Color.FromArgb(44, 56, 78), 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            using var path = CreateRoundedRect(rect, 6);
            using var brush = new SolidBrush(Color.FromArgb(40, 52, 74));
            e.Graphics.FillPath(brush, path);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(38, 49, 68), 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected
                ? Color.White
                : (e.Text == (e.Item as ToolStripMenuItem)?.ShortcutKeyDisplayString
                    ? Color.FromArgb(120, 140, 170)
                    : Color.FromArgb(232, 240, 250));
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(20, 25, 37);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Color.FromArgb(44, 56, 78);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Color.FromArgb(40, 52, 74);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(40, 52, 74);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(40, 52, 74);
    }
}
