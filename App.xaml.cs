using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SnapCraft.Models;
using SnapCraft.Services;
using SnapCraft.Views;

namespace SnapCraft;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private SettingsService? _settingsService;
    private CaptureHistoryService? _historyService;
    private HotkeyService? _hotkeyService;
    private TrayIconService? _trayService;
    private SettingsWindow? _settingsWindow;
    private TrayFlyoutWindow? _trayFlyout;

    private bool _isCapturing;
    private ScrollingControlWindow? _activeScrollingWindow;
    private RecordingControlBar? _activeRecordingBar;
    private readonly List<PinWindow> _openPins = [];
    private bool _cleanedUp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            int code = SelfVerifier.Run(e.Args[1]);
            Shutdown(code);
            return;
        }

        // Local\ scope avoids blocking other Windows user sessions on the same machine
        _singleInstanceMutex = new Mutex(true, "Local\\SnapCraft_Screenshot_Utility_SingleInstance", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("SnapCraft 已经在系统托盘中运行。", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsService = new SettingsService();
        ThemeService.ApplyAppTheme(_settingsService.Settings);
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        _historyService = new CaptureHistoryService();
        _hotkeyService = new HotkeyService();
        _trayService = new TrayIconService(_settingsService.Settings, _historyService);

        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        _trayService.FlyoutRequested += ToggleTrayFlyout;
        _trayService.RegionCaptureRequested += () => BeginOverlayCapture(CaptureOverlayMode.Normal);
        _trayService.DelayedCaptureRequested += sec => _ = StartDelayedCaptureAsync(sec);
        _trayService.ScrollingCaptureRequested += () => BeginOverlayCapture(CaptureOverlayMode.SelectForScrolling);
        _trayService.ScreenRecordRequested += ToggleOrBeginRecording;
        _trayService.FullscreenMonitorRequested += () => CaptureFullscreen(allMonitors: false);
        _trayService.FullscreenAllMonitorsRequested += () => CaptureFullscreen(allMonitors: true);
        _trayService.PinClipboardRequested += PinFromClipboard;
        _trayService.OcrCaptureRequested += () => BeginOverlayCapture(CaptureOverlayMode.SelectForOcr);

        _trayService.HistoryCopyRequested += item =>
        {
            using var bmp = CaptureHistoryService.DecodeBitmap(item);
            CopyWithNotification(bmp, "历史截图已复制");
        };
        _trayService.HistoryPinRequested += item =>
        {
            var bmp = CaptureHistoryService.DecodeBitmap(item);
            ShowPinWindow(bmp);
        };
        _trayService.HistoryOcrRequested += item =>
        {
            var bmp = CaptureHistoryService.DecodeBitmap(item);
            ShowOcrWindow(bmp);
        };

        _trayService.ShowAllPinsRequested += () =>
        {
            foreach (var p in _openPins.ToList()) p.Show();
        };
        _trayService.HideAllPinsRequested += () =>
        {
            foreach (var p in _openPins.ToList()) p.Hide();
        };
        _trayService.RestorePinClickThroughRequested += () =>
        {
            foreach (var p in _openPins.ToList()) p.SetClickThrough(false);
        };
        _trayService.CloseAllPinsRequested += () =>
        {
            foreach (var p in _openPins.ToList()) p.Close();
        };

        _trayService.SettingsRequested += OpenSettings;
        _trayService.ExitRequested += ExitApplication;

        var failed = _hotkeyService.ApplyBindings(_settingsService.Settings);
        if (failed.Count > 0)
        {
            ShowNotification("SnapCraft 已启动（部分快捷键冲突）", "以下快捷键已被占用：" + string.Join("、", failed), isWarning: true);
        }
        else
        {
            var s = _settingsService.Settings;
            ShowNotification(
                "SnapCraft 已在后台运行",
                $"截图: {s.RegionCaptureHotkey.DisplayText} | 长图: {s.ScrollingCaptureHotkey.DisplayText} | 录屏: {s.ScreenRecordHotkey.DisplayText}");
        }
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.RegionCapture:
                BeginOverlayCapture(CaptureOverlayMode.Normal);
                break;
            case HotkeyAction.ScrollingCapture:
                if (_activeScrollingWindow is not null)
                {
                    _activeScrollingWindow.FinishCopyFromGlobalHotkey();
                }
                else
                {
                    BeginOverlayCapture(CaptureOverlayMode.SelectForScrolling);
                }
                break;
            case HotkeyAction.ScreenRecord:
                ToggleOrBeginRecording();
                break;
            case HotkeyAction.FullscreenCapture:
                CaptureFullscreen(allMonitors: false);
                break;
            case HotkeyAction.PinClipboard:
                PinFromClipboard();
                break;
            case HotkeyAction.OcrCapture:
                BeginOverlayCapture(CaptureOverlayMode.SelectForOcr);
                break;
        }
    }

    private void ToggleOrBeginRecording()
    {
        if (_activeRecordingBar is not null)
        {
            _activeRecordingBar.StopFromGlobalHotkey();
            return;
        }
        BeginOverlayCapture(CaptureOverlayMode.SelectForRecording);
    }

    private async Task StartDelayedCaptureAsync(int seconds)
    {
        if (_isCapturing || _activeScrollingWindow is not null || _activeRecordingBar is not null) return;
        ShowNotification("延时截图已启动", $"将在 {seconds} 秒后冻结屏幕，请展开需要截取的菜单或界面...");
        await Task.Delay(seconds * 1000);
        BeginOverlayCapture(CaptureOverlayMode.Normal);
    }

    private void BeginOverlayCapture(CaptureOverlayMode mode)
    {
        if (_isCapturing || _activeScrollingWindow is not null || _activeRecordingBar is not null || _settingsService is null)
            return;

        _isCapturing = true;
        Bitmap? fullScreen = null;
        try
        {
            var (bmp, virtualBounds) = ScreenCaptureService.CaptureVirtualScreen();
            fullScreen = bmp;
            var windows = ScreenCaptureService.EnumerateVisibleWindows(virtualBounds);

            var overlay = new CaptureOverlayWindow(fullScreen, virtualBounds, windows, mode);
            overlay.ShowDialog();
            var result = overlay.Result;

            HandleOverlayResult(result);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"截图失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            fullScreen?.Dispose();
            _isCapturing = false;
        }
    }

    private void HandleOverlayResult(CaptureOverlayResult result)
    {
        if (_settingsService is null) return;

        switch (result.Outcome)
        {
            case CaptureOverlayOutcome.Copy when result.CapturedBitmap is not null:
                using (result.CapturedBitmap)
                {
                    _historyService?.Add(result.CapturedBitmap, "区域截图");
                    CopyWithNotification(result.CapturedBitmap, "截图已复制");
                }
                break;

            case CaptureOverlayOutcome.QuickSave when result.CapturedBitmap is not null:
                using (result.CapturedBitmap)
                {
                    string? saved = ImageExportService.QuickSaveBitmap(result.CapturedBitmap, _settingsService.Settings);
                    if (saved is not null)
                    {
                        _historyService?.Add(result.CapturedBitmap, "快速保存", saved);
                        var thumb = ScreenCaptureService.ToBitmapSource(result.CapturedBitmap);
                        ShowNotification("已快速保存截图", Path.GetFileName(saved), thumb, saved);
                    }
                }
                break;

            case CaptureOverlayOutcome.Save when result.CapturedBitmap is not null:
                using (result.CapturedBitmap)
                {
                    string? saved = ImageExportService.SaveBitmapWithDialog(result.CapturedBitmap, _settingsService.Settings);
                    if (saved is not null)
                    {
                        _historyService?.Add(result.CapturedBitmap, "区域保存", saved);
                        var thumb = ScreenCaptureService.ToBitmapSource(result.CapturedBitmap);
                        ShowNotification("截图已保存", Path.GetFileName(saved), thumb, saved);
                    }
                }
                break;

            case CaptureOverlayOutcome.Pin when result.CapturedBitmap is not null:
                _historyService?.Add(result.CapturedBitmap, "贴图");
                ShowPinWindow(result.CapturedBitmap, result.SelectedPhysicalRect);
                break;

            case CaptureOverlayOutcome.Ocr when result.CapturedBitmap is not null:
                _historyService?.Add(result.CapturedBitmap, "OCR");
                ShowOcrWindow(result.CapturedBitmap);
                break;

            case CaptureOverlayOutcome.StartScrolling when !result.SelectedPhysicalRect.IsEmpty:
                StartScrollingCapture(result.SelectedPhysicalRect);
                break;

            case CaptureOverlayOutcome.StartRecording when !result.SelectedPhysicalRect.IsEmpty:
                StartScreenRecording(result.SelectedPhysicalRect);
                break;
        }
    }

    private void StartScreenRecording(RectI captureRect)
    {
        if (_activeRecordingBar is not null || _settingsService is null) return;

        _activeRecordingBar = new RecordingControlBar(captureRect, _settingsService.Settings, savedPath =>
        {
            _activeRecordingBar = null;
            if (!string.IsNullOrEmpty(savedPath))
            {
                ShowNotification("录屏已保存", Path.GetFileName(savedPath), filePath: savedPath, openFolder: true);
            }
        });
        _activeRecordingBar.Show();
    }

    private void StartScrollingCapture(RectI captureRect)
    {
        if (_activeScrollingWindow is not null) return;

        _activeScrollingWindow = new ScrollingControlWindow(captureRect, (action, bitmap) =>
        {
            _activeScrollingWindow = null;
            if (_settingsService is null || bitmap is null) return;

            switch (action)
            {
                case ScrollingCaptureAction.Copy:
                    using (bitmap)
                    {
                        _historyService?.Add(bitmap, "长截图");
                        CopyWithNotification(bitmap, "长截图已复制");
                    }
                    break;
                case ScrollingCaptureAction.Save:
                    using (bitmap)
                    {
                        string? saved = ImageExportService.SaveBitmapWithDialog(bitmap, _settingsService.Settings, "SnapCraft_Long");
                        if (saved is not null)
                        {
                            _historyService?.Add(bitmap, "长截图", saved);
                            var thumb = ScreenCaptureService.ToBitmapSource(bitmap);
                            ShowNotification("长截图已保存", Path.GetFileName(saved), thumb, saved);
                        }
                    }
                    break;
                case ScrollingCaptureAction.Pin:
                    _historyService?.Add(bitmap, "长截图贴图");
                    ShowPinWindow(bitmap);
                    break;
                case ScrollingCaptureAction.Ocr:
                    _historyService?.Add(bitmap, "长截图OCR");
                    ShowOcrWindow(bitmap);
                    break;
                default:
                    bitmap.Dispose();
                    break;
            }
        });
        _activeScrollingWindow.Show();
    }

    private void CaptureFullscreen(bool allMonitors)
    {
        if (_settingsService is null) return;
        try
        {
            RectI rect = allMonitors
                ? ScreenCaptureService.GetVirtualScreenBounds()
                : ScreenCaptureService.GetCurrentMonitorBounds();

            using var bmp = ScreenCaptureService.CaptureRect(rect);
            _historyService?.Add(bmp, allMonitors ? "全屏(多屏)" : "全屏截图");
            CopyWithNotification(bmp, "全屏截图已复制到剪贴板");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"全屏截图失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyWithNotification(Bitmap bitmap, string successTitle)
    {
        bool ok = ImageExportService.CopyBitmapToClipboard(bitmap);
        if (ok)
        {
            var thumb = ScreenCaptureService.ToBitmapSource(bitmap);
            ShowNotification(successTitle, $"尺寸 {bitmap.Width} × {bitmap.Height} px", thumb);
        }
        else
        {
            ShowNotification("剪贴板写入失败", "剪贴板当前被其他程序占用，请稍后重试。", isWarning: true);
        }
    }

    private void ShowNotification(
        string title,
        string message,
        BitmapSource? thumbnail = null,
        string? filePath = null,
        bool openFolder = true,
        bool isWarning = false)
    {
        if (_settingsService is null || !_settingsService.Settings.ShowNotifications) return;
        ToastNotificationWindow.ShowToast(title, message, thumbnail, filePath, openFolder, isWarning);
    }

    private void PinFromClipboard()
    {
        var bmp = ImageExportService.GetClipboardBitmap();
        if (bmp is null)
        {
            ShowNotification("剪贴板无图像", "请先截图或复制图片后再按贴图快捷键。", isWarning: true);
            return;
        }
        ShowPinWindow(bmp);
    }

    private void ShowPinWindow(Bitmap bitmap, RectI? initialRect = null)
    {
        if (_settingsService is null)
        {
            bitmap.Dispose();
            return;
        }

        var pin = new PinWindow(bitmap, _settingsService.Settings, ShowOcrWindow, initialRect);
        _openPins.Add(pin);
        pin.Closed += (_, _) => _openPins.Remove(pin);
        pin.Show();
    }

    private void ShowOcrWindow(Bitmap bitmap)
    {
        var ocr = new OcrResultWindow(bitmap, _settingsService?.Settings);
        ocr.Show();
        ocr.Activate();
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _settingsService is not null &&
            string.Equals(_settingsService.Settings.ThemeMode, "System", StringComparison.OrdinalIgnoreCase))
        {
            Dispatcher.BeginInvoke(() => ThemeService.ApplyAppTheme(_settingsService.Settings));
        }
    }

    private void ToggleTrayFlyout()
    {
        if (_settingsService is null || _historyService is null) return;
        if (_trayFlyout is { IsLoaded: true })
        {
            _trayFlyout.Close();
            _trayFlyout = null;
            return;
        }

        var callbacks = new TrayFlyoutCallbacks(
            RegionCapture: () => BeginOverlayCapture(CaptureOverlayMode.Normal),
            DelayedCapture: sec => _ = StartDelayedCaptureAsync(sec),
            ScrollingCapture: () => BeginOverlayCapture(CaptureOverlayMode.SelectForScrolling),
            ScreenRecord: ToggleOrBeginRecording,
            FullscreenMonitor: () => CaptureFullscreen(allMonitors: false),
            FullscreenAllMonitors: () => CaptureFullscreen(allMonitors: true),
            PinClipboard: PinFromClipboard,
            OcrCapture: () => BeginOverlayCapture(CaptureOverlayMode.SelectForOcr),
            HistoryCopy: item => { using var bmp = CaptureHistoryService.DecodeBitmap(item); CopyWithNotification(bmp, "历史截图已复制"); },
            HistoryPin: item => ShowPinWindow(CaptureHistoryService.DecodeBitmap(item)),
            HistoryOcr: item => ShowOcrWindow(CaptureHistoryService.DecodeBitmap(item)),
            RestorePinClickThrough: () => { foreach (var p in _openPins.ToList()) p.SetClickThrough(false); },
            CloseAllPins: () => { foreach (var p in _openPins.ToList()) p.Close(); },
            OpenSettings: OpenSettings,
            ExitApp: ExitApplication);

        _trayFlyout = new TrayFlyoutWindow(_settingsService.Settings, _historyService, _openPins.Count, callbacks);
        _trayFlyout.Closed += (_, _) => _trayFlyout = null;
        _trayFlyout.Show();
    }

    private void OpenSettings()
    {
        if (_settingsService is null || _hotkeyService is null) return;

        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _hotkeyService.UnregisterAll();

        bool appliedOnSave = false;
        _settingsWindow = new SettingsWindow(_settingsService.Settings, () =>
        {
            var (ok, err) = _settingsService.Save();
            if (!ok) return (new List<string>(), err);

            ThemeService.ApplyAppTheme(_settingsService.Settings);
            var failed = _hotkeyService.ApplyBindings(_settingsService.Settings);
            _trayService?.RebuildMenu();
            appliedOnSave = true;
            return (failed, null);
        });
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            if (!appliedOnSave)
            {
                _hotkeyService.ApplyBindings(_settingsService.Settings);
            }
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ExitApplication()
    {
        CleanupResources();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupResources();
        base.OnExit(e);
    }

    private void CleanupResources()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        try { _trayFlyout?.Close(); } catch { }
        try { _activeRecordingBar?.Close(); } catch { }
        try { _activeScrollingWindow?.Close(); } catch { }
        foreach (var pin in _openPins.ToList())
        {
            try { pin.Close(); } catch { }
        }
        _openPins.Clear();

        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        if (_ownsMutex && _singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
    }
}
