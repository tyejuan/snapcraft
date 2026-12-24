using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using SnapCraft.Services;

namespace SnapCraft.Views;

public partial class OcrResultWindow : Window
{
    private readonly Bitmap _bitmap;
    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private CancellationTokenSource? _ocrCts;
    private bool _isInitializing = true;
    private bool _isClosed;
    private bool _bitmapDisposed;

    public OcrResultWindow(Bitmap bitmap)
    {
        InitializeComponent();
        _bitmap = bitmap;
        SourcePreviewImage.Source = ScreenCaptureService.ToBitmapSource(_bitmap);

        Loaded += async (_, _) =>
        {
            var langs = OcrService.GetAvailableLanguages();
            LanguageCombo.ItemsSource = langs;
            await RunOcrAsync(null);
            _isInitializing = false;
        };

        Closed += async (_, _) =>
        {
            _isClosed = true;
            _ocrCts?.Cancel();
            await _ocrLock.WaitAsync();
            try
            {
                if (!_bitmapDisposed)
                {
                    _bitmapDisposed = true;
                    _bitmap.Dispose();
                }
            }
            finally
            {
                _ocrLock.Release();
                _ocrLock.Dispose();
            }
        };
    }

    private async Task RunOcrAsync(string? languageTag)
    {
        if (_isClosed) return;

        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = new CancellationTokenSource();
        var ct = _ocrCts.Token;

        StatusText.Text = "正在调用 Windows 本地 OCR...";
        ResultTextBox.IsReadOnly = true;

        bool entered = false;
        try
        {
            await _ocrLock.WaitAsync(ct);
            entered = true;
            if (_isClosed || _bitmapDisposed || ct.IsCancellationRequested) return;

            // Clone for this pass so the underlying GDI+ Bitmap is never touched concurrently
            using var snapshot = (Bitmap)_bitmap.Clone();
            _ocrLock.Release();
            entered = false;

            var result = await OcrService.RecognizeAsync(snapshot, languageTag);
            if (_isClosed || ct.IsCancellationRequested) return;

            ResultTextBox.Text = string.IsNullOrWhiteSpace(result.Text)
                ? "（未检测到清晰文字，可尝试切换识别语言或放大区域重截）"
                : result.Text;

            if (LanguageCombo.ItemsSource is List<OcrLanguageOption> opts)
            {
                var match = opts.FirstOrDefault(o => string.Equals(o.Tag, result.LanguageTag, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    _isInitializing = true;
                    LanguageCombo.SelectedItem = match;
                    _isInitializing = false;
                }
            }

            StatusText.Text = $"识别完成 ({result.ElapsedMs} ms)";
            MetaText.Text = $"共 {result.LineCount} 行 · {result.Text.Length} 字符 · 语言: {result.LanguageTag}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer language selection or window close
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                StatusText.Text = "识别失败";
                ResultTextBox.Text = ex.Message;
                MetaText.Text = string.Empty;
            }
        }
        finally
        {
            if (entered)
            {
                try { _ocrLock.Release(); } catch { }
            }
            if (!_isClosed)
            {
                ResultTextBox.IsReadOnly = false;
            }
        }
    }

    private async void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (LanguageCombo.SelectedItem is OcrLanguageOption opt)
        {
            await RunOcrAsync(opt.Tag);
        }
    }

    private void MergeLinesButton_Click(object sender, RoutedEventArgs e)
    {
        string raw = ResultTextBox.Text;
        if (string.IsNullOrWhiteSpace(raw)) return;

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    sb.Append("\r\n\r\n");
                continue;
            }

            if (sb.Length > 0 && !sb.ToString().EndsWith("\n", StringComparison.Ordinal))
            {
                char prev = sb[^1];
                char next = line[0];
                bool bothCjk = prev >= '\u4E00' && prev <= '\u9FFF' && next >= '\u4E00' && next <= '\u9FFF';
                if (!bothCjk) sb.Append(' ');
            }
            sb.Append(line);
        }

        ResultTextBox.Text = sb.ToString().Trim();
        StatusText.Text = "已合并换行";
    }

    private void ExportTxtButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ResultTextBox.Text)) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 OCR 文本",
            FileName = $"SnapCraft_OCR_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            Filter = "文本文件 (*.txt)|*.txt",
            AddExtension = true
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.WriteAllText(dlg.FileName, ResultTextBox.Text, Encoding.UTF8);
                StatusText.Text = "已导出 TXT";
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"导出失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void CopyAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ResultTextBox.Text))
        {
            bool ok = ImageExportService.CopyTextToClipboard(ResultTextBox.Text);
            StatusText.Text = ok ? "已复制到剪贴板" : "剪贴板被占用，请重试";
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
