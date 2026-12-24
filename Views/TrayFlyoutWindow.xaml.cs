using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SnapCraft.Models;
using SnapCraft.Services;

namespace SnapCraft.Views;

public sealed record TrayFlyoutCallbacks(
    Action RegionCapture,
    Action<int> DelayedCapture,
    Action ScrollingCapture,
    Action ScreenRecord,
    Action FullscreenMonitor,
    Action FullscreenAllMonitors,
    Action PinClipboard,
    Action OcrCapture,
    Action<CaptureHistoryItem> HistoryCopy,
    Action<CaptureHistoryItem> HistoryPin,
    Action<CaptureHistoryItem> HistoryOcr,
    Action RestorePinClickThrough,
    Action CloseAllPins,
    Action OpenSettings,
    Action ExitApp);

public partial class TrayFlyoutWindow : Window
{
    private readonly AppSettings _settings;
    private readonly CaptureHistoryService _historyService;
    private readonly TrayFlyoutCallbacks _callbacks;
    private readonly int _openPinCount;
    private bool _closing;

    public TrayFlyoutWindow(
        AppSettings settings,
        CaptureHistoryService historyService,
        int openPinCount,
        TrayFlyoutCallbacks callbacks)
    {
        InitializeComponent();
        _settings = settings;
        _historyService = historyService;
        _openPinCount = openPinCount;
        _callbacks = callbacks;

        ThemeService.ApplyNativeBackdrop(this, preferAcrylic: true);

        LoadContent();

        Loaded += OnLoaded;
        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
    }

    private void LoadContent()
    {
        HkRegionBadge.Text = ShortenHotkey(_settings.RegionCaptureHotkey.DisplayText);
        HkScrollBadge.Text = ShortenHotkey(_settings.ScrollingCaptureHotkey.DisplayText);
        HkRecordBadge.Text = ShortenHotkey(_settings.ScreenRecordHotkey.DisplayText);
        HkOcrBadge.Text = ShortenHotkey(_settings.OcrCaptureHotkey.DisplayText);
        HkPinBadge.Text = ShortenHotkey(_settings.PinClipboardHotkey.DisplayText);
        PinStatusText.Text = $"贴图：{_openPinCount} 个置顶中";

        var items = _historyService.GetItems();
        HistoryCountText.Text = items.Count > 0 ? $"最近 {Math.Min(items.Count, 3)} / {items.Count} 条" : "暂无记录";

        if (items.Count == 0)
        {
            EmptyHistoryHint.Visibility = Visibility.Visible;
            return;
        }

        HistoryListPanel.Children.Clear();
        foreach (var item in items.Take(3))
        {
            HistoryListPanel.Children.Add(BuildHistoryRow(item));
        }
    }

    private UIElement BuildHistoryRow(CaptureHistoryItem item)
    {
        var grid = new Grid { Margin = new Thickness(2, 3, 2, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbBorder = new Border
        {
            Width = 44,
            Height = 32,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 8, 0),
            BorderThickness = new Thickness(1)
        };
        thumbBorder.SetResourceReference(Border.BorderBrushProperty, "SubtleBorderBrush");
        try
        {
            using var bmp = CaptureHistoryService.DecodeBitmap(item);
            thumbBorder.Child = new System.Windows.Controls.Image
            {
                Source = ScreenCaptureService.ToBitmapSource(bmp),
                Stretch = Stretch.UniformToFill
            };
        }
        catch { }
        Grid.SetColumn(thumbBorder, 0);
        grid.Children.Add(thumbBorder);

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleTb = new TextBlock
        {
            Text = item.SourceLabel,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var metaTb = new TextBlock
        {
            Text = $"{item.CapturedAt:HH:mm:ss} · {item.Width}×{item.Height}",
            FontSize = 10.5,
            FontFamily = new System.Windows.Media.FontFamily("Consolas")
        };
        metaTb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        infoStack.Children.Add(titleTb);
        infoStack.Children.Add(metaTb);
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(CreateMiniBtn("复制", () => RunAndClose(() => _callbacks.HistoryCopy(item))));
        actions.Children.Add(CreateMiniBtn("贴图", () => RunAndClose(() => _callbacks.HistoryPin(item))));
        actions.Children.Add(CreateMiniBtn("AI/OCR", () => RunAndClose(() => _callbacks.HistoryOcr(item))));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return grid;
    }

    private System.Windows.Controls.Button CreateMiniBtn(string text, Action onClick)
    {
        var btn = new System.Windows.Controls.Button
        {
            Content = text,
            Style = (Style)FindResource("MiniActionPillStyle"),
            Margin = new Thickness(3, 0, 0, 0)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static string ShortenHotkey(string display)
    {
        if (string.IsNullOrWhiteSpace(display) || display == "未设置") return "--";
        return display
            .Replace("Ctrl + Shift + ", "⌃⇧")
            .Replace("Ctrl + Alt + ", "⌃⌥")
            .Replace("Ctrl + ", "⌃")
            .Replace("Shift + ", "⇧")
            .Replace("Alt + ", "⌥")
            .Replace("Win + ", "⊞");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 10;
        Top = wa.Bottom - ActualHeight - 10;
        Activate();
    }

    private void RunAndClose(Action action)
    {
        SafeClose();
        Dispatcher.BeginInvoke(action);
    }

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }

    private void Region_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.RegionCapture);
    private void Scrolling_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.ScrollingCapture);
    private void Record_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.ScreenRecord);
    private void Ocr_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.OcrCapture);
    private void Pin_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.PinClipboard);
    private void Delay3s_Click(object sender, RoutedEventArgs e) => RunAndClose(() => _callbacks.DelayedCapture(3));
    private void FullscreenOne_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.FullscreenMonitor);
    private void FullscreenAll_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.FullscreenAllMonitors);
    private void RestoreClickThrough_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.RestorePinClickThrough);
    private void ClosePins_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.CloseAllPins);
    private void Settings_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.OpenSettings);
    private void Exit_Click(object sender, RoutedEventArgs e) => RunAndClose(_callbacks.ExitApp);
}
