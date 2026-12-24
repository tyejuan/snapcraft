using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SnapCraft.Models;
using SnapCraft.Native;
using SnapCraft.Services;
using SnapCraft.Services.Ai;

namespace SnapCraft.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Func<(List<string> FailedHotkeys, string? SaveError)> _onSaved;
    private bool _loadingUi;

    private HotkeyBinding _region;
    private HotkeyBinding _scrolling;
    private HotkeyBinding _fullscreen;
    private HotkeyBinding _pin;
    private HotkeyBinding _ocr;
    private HotkeyBinding _record;

    public SettingsWindow(AppSettings settings, Func<(List<string> FailedHotkeys, string? SaveError)> onSaved)
    {
        InitializeComponent();
        _settings = settings;
        _onSaved = onSaved;

        ThemeService.ApplyNativeBackdrop(this, preferAcrylic: false);

        _region = Clone(settings.RegionCaptureHotkey);
        _scrolling = Clone(settings.ScrollingCaptureHotkey);
        _fullscreen = Clone(settings.FullscreenCaptureHotkey);
        _pin = Clone(settings.PinClipboardHotkey);
        _ocr = Clone(settings.OcrCaptureHotkey);
        _record = Clone(settings.ScreenRecordHotkey);

        AiProviderCombo.ItemsSource = AiVisionService.Presets;
        LoadUi();
    }

    private static HotkeyBinding Clone(HotkeyBinding? b) => b is null ? new HotkeyBinding(0, 0) : new(b.Modifiers, b.VirtualKey);

    private void LoadUi()
    {
        _loadingUi = true;
        try
        {
            ThemeModeCombo.SelectedIndex = _settings.ThemeMode switch
            {
                "Dark" => 1,
                "Light" => 2,
                _ => 0
            };
            BackdropCombo.SelectedIndex = _settings.BackdropStyle switch
            {
                "MicaAlt" => 1,
                "Acrylic" => 2,
                _ => 0
            };

            HkRegion.Text = _region.DisplayText;
            HkScrolling.Text = _scrolling.DisplayText;
            HkFullscreen.Text = _fullscreen.DisplayText;
            HkPin.Text = _pin.DisplayText;
            HkOcr.Text = _ocr.DisplayText;
            HkRecord.Text = _record.DisplayText;

            SaveDirBox.Text = _settings.DefaultSaveDirectory;
            FilePrefixBox.Text = string.IsNullOrWhiteSpace(_settings.FileNamePrefix) ? "SnapCraft" : _settings.FileNamePrefix;
            FormatCombo.SelectedIndex = string.Equals(_settings.ImageFormat, "JPEG", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            JpegQualitySlider.Value = Math.Clamp(_settings.JpegQuality, 40, 100);
            JpegQualityText.Text = $"{(int)JpegQualitySlider.Value}%";
            ChkStartup.IsChecked = _settings.LaunchOnStartup;
            ChkCopyOnSave.IsChecked = _settings.CopyToClipboardOnSave;
            ChkNotifications.IsChecked = _settings.ShowNotifications;

            VideoDirBox.Text = _settings.DefaultVideoDirectory;
            RecFormatCombo.SelectedIndex = string.Equals(_settings.RecordingFormat, "GIF", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            RecFpsCombo.SelectedIndex = _settings.RecordingFps switch { 15 => 0, 60 => 2, _ => 1 };
            RecQualityCombo.SelectedIndex = _settings.RecordingQuality switch
            {
                "Standard" => 0,
                "Ultra" => 2,
                _ => 1
            };
            ChkRecSystemAudio.IsChecked = _settings.RecordSystemAudio;
            ChkRecMic.IsChecked = _settings.RecordMicrophone;
            ChkRecCursor.IsChecked = _settings.RecordCursor;
            ChkRecCountdown.IsChecked = _settings.RecordingCountdown;

            var preset = AiVisionService.GetPreset(_settings.AiProvider);
            AiProviderCombo.SelectedItem = preset;
            AiBaseUrlBox.Text = string.IsNullOrWhiteSpace(_settings.AiBaseUrl) ? preset.DefaultBaseUrl : _settings.AiBaseUrl;
            string currentModel = string.IsNullOrWhiteSpace(_settings.AiModel) ? preset.DefaultModel : _settings.AiModel;
            PopulateModelPresets(preset, currentModel);
            AiApiKeyBox.Password = ThemeService.UnprotectSecret(_settings.AiApiKeyEncrypted);
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        if (PageGeneral is null) return;

        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHotkeys.Visibility = NavHotkeys.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageCapture.Visibility = NavCapture.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageRecord.Visibility = NavRecord.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAi.Visibility = NavAi.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        SectionTitleText.Text = sender switch
        {
            var s when s == NavHotkeys => "全局快捷键",
            var s when s == NavCapture => "截图与导出",
            var s when s == NavRecord => "屏幕录制",
            var s when s == NavAi => "AI 与 OCR 引擎",
            _ => "常规与外观"
        };
    }

    private void PopulateModelPresets(AiProviderPreset preset, string selectedModel)
    {
        AiModelPresetCombo.ItemsSource = preset.SuggestedModels;
        AiModelBox.Text = selectedModel;
        var match = preset.SuggestedModels.FirstOrDefault(m => string.Equals(m, selectedModel, StringComparison.OrdinalIgnoreCase));
        AiModelPresetCombo.SelectedItem = match;
    }

    private void AiProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        if (AiProviderCombo.SelectedItem is AiProviderPreset preset)
        {
            _loadingUi = true;
            AiBaseUrlBox.Text = preset.DefaultBaseUrl;
            PopulateModelPresets(preset, preset.DefaultModel);
            _loadingUi = false;
            AiTestStatusText.Text = string.Empty;
        }
    }

    private void AiModelPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        if (AiModelPresetCombo.SelectedItem is string model && !string.IsNullOrWhiteSpace(model))
        {
            AiModelBox.Text = model;
        }
    }

    private async void AiTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (AiProviderCombo.SelectedItem is not AiProviderPreset preset) return;
        AiTestBtn.IsEnabled = false;
        AiTestStatusText.Text = "正在测试连接...";
        try
        {
            var (ok, msg) = await AiVisionService.TestConnectionAsync(
                preset.Id,
                AiBaseUrlBox.Text.Trim(),
                AiModelBox.Text.Trim(),
                AiApiKeyBox.Password.Trim());
            AiTestStatusText.Text = msg;
            AiTestStatusText.SetResourceReference(TextBlock.ForegroundProperty, ok ? "AccentEmeraldBrush" : "AccentRoseBrush");
        }
        finally
        {
            AiTestBtn.IsEnabled = true;
        }
    }

    private void JpegQualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (JpegQualityText is not null)
        {
            JpegQualityText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.TextBox tb) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.Back or Key.Delete)
        {
            SetBindingForTextBox(tb, new HotkeyBinding(0, 0));
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        uint mods = 0;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= Win32.MOD_CONTROL;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= Win32.MOD_ALT;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= Win32.MOD_SHIFT;
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= Win32.MOD_WIN;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        if (mods == 0 && !IsAllowedStandaloneHotkey(key))
        {
            HintText.Text = "普通字母/数字键需搭配 Ctrl / Alt / Shift / Win 使用（F1~F12、PrintScreen 可单键）";
            return;
        }

        HintText.Text = string.Empty;
        SetBindingForTextBox(tb, new HotkeyBinding(mods, vk));
    }

    private static bool IsAllowedStandaloneHotkey(Key key) =>
        (key >= Key.F1 && key <= Key.F24) ||
        key is Key.Snapshot or Key.Pause or Key.Insert;

    private void SetBindingForTextBox(System.Windows.Controls.TextBox tb, HotkeyBinding binding)
    {
        if (tb == HkRegion) _region = binding;
        else if (tb == HkScrolling) _scrolling = binding;
        else if (tb == HkFullscreen) _fullscreen = binding;
        else if (tb == HkPin) _pin = binding;
        else if (tb == HkOcr) _ocr = binding;
        else if (tb == HkRecord) _record = binding;

        tb.Text = binding.DisplayText;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择截图默认保存文件夹",
            SelectedPath = SaveDirBox.Text
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SaveDirBox.Text = dialog.SelectedPath;
        }
    }

    private void BrowseVideoFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择录屏默认保存文件夹",
            SelectedPath = VideoDirBox.Text
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            VideoDirBox.Text = dialog.SelectedPath;
        }
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        _region = defaults.RegionCaptureHotkey;
        _scrolling = defaults.ScrollingCaptureHotkey;
        _fullscreen = defaults.FullscreenCaptureHotkey;
        _pin = defaults.PinClipboardHotkey;
        _ocr = defaults.OcrCaptureHotkey;
        _record = defaults.ScreenRecordHotkey;

        _loadingUi = true;
        ThemeModeCombo.SelectedIndex = 0;
        BackdropCombo.SelectedIndex = 0;
        SaveDirBox.Text = defaults.DefaultSaveDirectory;
        FilePrefixBox.Text = defaults.FileNamePrefix;
        FormatCombo.SelectedIndex = 0;
        JpegQualitySlider.Value = defaults.JpegQuality;
        ChkStartup.IsChecked = defaults.LaunchOnStartup;
        ChkCopyOnSave.IsChecked = defaults.CopyToClipboardOnSave;
        ChkNotifications.IsChecked = defaults.ShowNotifications;

        VideoDirBox.Text = defaults.DefaultVideoDirectory;
        RecFormatCombo.SelectedIndex = 0;
        RecFpsCombo.SelectedIndex = 1;
        RecQualityCombo.SelectedIndex = 1;
        ChkRecSystemAudio.IsChecked = defaults.RecordSystemAudio;
        ChkRecMic.IsChecked = defaults.RecordMicrophone;
        ChkRecCursor.IsChecked = defaults.RecordCursor;
        ChkRecCountdown.IsChecked = defaults.RecordingCountdown;

        var defaultPreset = AiVisionService.GetPreset(defaults.AiProvider);
        AiProviderCombo.SelectedItem = defaultPreset;
        AiBaseUrlBox.Text = defaults.AiBaseUrl;
        PopulateModelPresets(defaultPreset, defaults.AiModel);
        _loadingUi = false;

        HkRegion.Text = _region.DisplayText;
        HkScrolling.Text = _scrolling.DisplayText;
        HkFullscreen.Text = _fullscreen.DisplayText;
        HkPin.Text = _pin.DisplayText;
        HkOcr.Text = _ocr.DisplayText;
        HkRecord.Text = _record.DisplayText;
        HintText.Text = "已恢复默认配置，请点击“保存并生效”";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var slots = new (string Name, HotkeyBinding Binding)[]
        {
            ("区域/窗口截图", _region),
            ("手动滚动长截图", _scrolling),
            ("全屏截图", _fullscreen),
            ("剪贴板贴图", _pin),
            ("框选 OCR 识别", _ocr),
            ("区域/全屏录屏", _record)
        };

        var seen = new Dictionary<(uint, uint), string>();
        foreach (var (name, binding) in slots)
        {
            if (binding.VirtualKey == 0) continue;
            var key = (binding.Modifiers, binding.VirtualKey);
            if (seen.TryGetValue(key, out string? existing))
            {
                HintText.Text = $"热键冲突：「{existing}」与「{name}」使用了相同的 {binding.DisplayText}";
                return;
            }
            seen[key] = name;
        }

        var defaults = new AppSettings();
        _settings.ThemeMode = ThemeModeCombo.SelectedIndex switch { 1 => "Dark", 2 => "Light", _ => "System" };
        _settings.BackdropStyle = BackdropCombo.SelectedIndex switch { 1 => "MicaAlt", 2 => "Acrylic", _ => "Mica" };

        _settings.RegionCaptureHotkey = _region;
        _settings.ScrollingCaptureHotkey = _scrolling;
        _settings.FullscreenCaptureHotkey = _fullscreen;
        _settings.PinClipboardHotkey = _pin;
        _settings.OcrCaptureHotkey = _ocr;
        _settings.ScreenRecordHotkey = _record;
        _settings.DefaultSaveDirectory = string.IsNullOrWhiteSpace(SaveDirBox.Text)
            ? defaults.DefaultSaveDirectory
            : SaveDirBox.Text.Trim();
        _settings.FileNamePrefix = string.IsNullOrWhiteSpace(FilePrefixBox.Text)
            ? defaults.FileNamePrefix
            : FilePrefixBox.Text.Trim();
        _settings.ImageFormat = FormatCombo.SelectedIndex == 1 ? "JPEG" : "PNG";
        _settings.JpegQuality = (int)Math.Round(JpegQualitySlider.Value);
        _settings.LaunchOnStartup = ChkStartup.IsChecked == true;
        _settings.CopyToClipboardOnSave = ChkCopyOnSave.IsChecked == true;
        _settings.ShowNotifications = ChkNotifications.IsChecked == true;

        _settings.DefaultVideoDirectory = string.IsNullOrWhiteSpace(VideoDirBox.Text)
            ? defaults.DefaultVideoDirectory
            : VideoDirBox.Text.Trim();
        _settings.RecordingFormat = RecFormatCombo.SelectedIndex == 1 ? "GIF" : "MP4";
        _settings.RecordingFps = RecFpsCombo.SelectedIndex switch { 0 => 15, 2 => 60, _ => 30 };
        _settings.RecordingQuality = RecQualityCombo.SelectedIndex switch { 0 => "Standard", 2 => "Ultra", _ => "High" };
        _settings.RecordSystemAudio = ChkRecSystemAudio.IsChecked == true;
        _settings.RecordMicrophone = ChkRecMic.IsChecked == true;
        _settings.RecordCursor = ChkRecCursor.IsChecked == true;
        _settings.RecordingCountdown = ChkRecCountdown.IsChecked == true;

        if (AiProviderCombo.SelectedItem is AiProviderPreset preset)
        {
            _settings.AiProvider = preset.Id;
        }
        _settings.AiBaseUrl = AiBaseUrlBox.Text.Trim();
        _settings.AiModel = AiModelBox.Text.Trim();
        _settings.AiApiKeyEncrypted = ThemeService.ProtectSecret(AiApiKeyBox.Password.Trim());

        var (failed, saveError) = _onSaved();
        if (!string.IsNullOrEmpty(saveError))
        {
            System.Windows.MessageBox.Show($"保存配置文件失败：{saveError}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (failed.Count > 0)
        {
            System.Windows.MessageBox.Show(
                "部分快捷键已被其他程序占用，请更换：\n" + string.Join("\n", failed),
                "SnapCraft 快捷键提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            Close();
        }
    }
}
