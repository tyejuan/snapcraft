using System.Data;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using SnapCraft.Models;
using SnapCraft.Services;
using SnapCraft.Services.Ai;

namespace SnapCraft.Views;

public partial class OcrResultWindow : Window
{
    private readonly Bitmap _bitmap;
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private CancellationTokenSource? _ocrCts;
    private bool _isInitializing = true;
    private bool _isClosed;
    private bool _bitmapDisposed;

    private AiConversionMode? _activeAiMode;
    private readonly Dictionary<AiConversionMode, AiConversionResult> _aiCache = [];
    private DataTable? _previewDataTable;
    private AiTableDocument? _lastTableDoc;
    private AiSlideDocument? _lastSlideDoc;
    private AiWordDocument? _lastWordDoc;

    public OcrResultWindow(Bitmap bitmap, AppSettings? settings = null)
    {
        InitializeComponent();
        _bitmap = bitmap;
        _settings = settings ?? new AppSettings();
        SourcePreviewImage.Source = ScreenCaptureService.ToBitmapSource(_bitmap);

        ThemeService.ApplyNativeBackdrop(this, preferAcrylic: false);

        Loaded += async (_, _) =>
        {
            var langs = OcrService.GetAvailableLanguages();
            LanguageCombo.ItemsSource = langs;
            await RunOfflineOcrAsync(null);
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

    private async Task<Bitmap?> CloneBitmapSafelyAsync(CancellationToken ct)
    {
        await _ocrLock.WaitAsync(ct);
        try
        {
            if (_isClosed || _bitmapDisposed || ct.IsCancellationRequested) return null;
            return (Bitmap)_bitmap.Clone();
        }
        finally
        {
            _ocrLock.Release();
        }
    }

    private CancellationToken ResetCts()
    {
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = new CancellationTokenSource();
        return _ocrCts.Token;
    }

    private async Task RunOfflineOcrAsync(string? languageTag)
    {
        if (_isClosed) return;
        _activeAiMode = null;
        UpdateActionButtonsForMode();
        var ct = ResetCts();

        StatusText.Text = "正在调用 Windows 本地 OCR...";
        ResultTextBox.IsReadOnly = true;

        try
        {
            using var snapshot = await CloneBitmapSafelyAsync(ct);
            if (snapshot is null) return;

            var result = await OcrService.RecognizeAsync(snapshot, languageTag);
            if (_isClosed || ct.IsCancellationRequested) return;

            ResultTextBox.Text = string.IsNullOrWhiteSpace(result.Text)
                ? "（未检测到清晰文字，可尝试切换识别语言或点击上方 AI 模式转换）"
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

            StatusText.Text = $"离线识别完成 ({result.ElapsedMs} ms)";
            MetaText.Text = $"共 {result.LineCount} 行 · {result.Text.Length} 字符 · 语言: {result.LanguageTag}";
        }
        catch (OperationCanceledException) { }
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
            if (!_isClosed) ResultTextBox.IsReadOnly = false;
        }
    }

    private async Task RunAiConversionAsync(AiConversionMode mode, bool forceRefresh = false)
    {
        if (_isClosed) return;
        _activeAiMode = mode;
        UpdateActionButtonsForMode();

        if (!forceRefresh && _aiCache.TryGetValue(mode, out var cached))
        {
            ApplyAiResult(mode, cached, fromCache: true);
            return;
        }

        var ct = ResetCts();

        StatusText.Text = $"正在调用 {_settings.AiModel} 进行解析...";
        MetaText.Text = "正在上传压缩图像并等待结构化结果...";
        ResultTextBox.IsReadOnly = true;

        try
        {
            using var snapshot = await CloneBitmapSafelyAsync(ct);
            if (snapshot is null) return;

            var res = await AiVisionService.ConvertImageAsync(snapshot, mode, _settings, ct);
            if (_isClosed || ct.IsCancellationRequested) return;

            _aiCache[mode] = res;
            ApplyAiResult(mode, res, fromCache: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                TableResultHost.Visibility = Visibility.Collapsed;
                TextResultHost.Visibility = Visibility.Visible;
                StatusText.Text = "AI 转换失败";
                ResultTextBox.Text = ex.Message;
                MetaText.Text = "可在「设置 -> AI 与 OCR 引擎」中检查 API 地址、模型与 Key";
            }
        }
        finally
        {
            if (!_isClosed) ResultTextBox.IsReadOnly = false;
        }
    }

    private void ApplyAiResult(AiConversionMode mode, AiConversionResult res, bool fromCache)
    {
        string suffix = fromCache ? "（已缓存）" : $"({res.ElapsedMs} ms)";
        if (mode == AiConversionMode.ExcelTable && res.TableDoc is not null)
        {
            _lastTableDoc = res.TableDoc;
            BindTablePreview(res.TableDoc);
            StatusText.Text = $"AI 表格还原完成 {suffix}";
            MetaText.Text = $"表名: {res.TableDoc.SheetName} · {res.TableDoc.Rows.Count} 行 · {res.TableDoc.Merges.Count} 处合并单元格（可直接双击修改单元格）";
        }
        else if (mode == AiConversionMode.EditablePpt && res.SlideDoc is not null)
        {
            _lastSlideDoc = res.SlideDoc;
            var sb = new StringBuilder();
            sb.AppendLine($"PPT 标题：{res.SlideDoc.Title}");
            sb.AppendLine($"页面背景：{res.SlideDoc.BackgroundColor}");
            sb.AppendLine($"共拆解 {res.SlideDoc.Elements.Count} 个可编辑图层：");
            sb.AppendLine();
            foreach (var el in res.SlideDoc.Elements)
            {
                string desc = el.Kind switch
                {
                    "text_box" => $"[文本框] \"{el.Text.Replace("\n", " ")}\"",
                    "shape" => $"[矢量形状] 填充={el.FillColor} 边框={el.BorderColor}",
                    "table" => $"[原生表格] {el.Table?.Rows.Count ?? 0} 行",
                    "image_region" => "[原图高清裁剪配图] 导出时自动无损裁剪嵌入",
                    _ => $"[{el.Kind}]"
                };
                sb.AppendLine($"• {desc}  (x={el.X:F2}, y={el.Y:F2}, w={el.W:F2}, h={el.H:F2})");
            }
            ResultTextBox.Text = sb.ToString();
            StatusText.Text = $"AI 版面拆解完成 {suffix}";
            MetaText.Text = $"{res.SlideDoc.Elements.Count} 个图层 · 点击「导出 .pptx」生成可编辑幻灯片";
        }
        else if (mode == AiConversionMode.WordDoc && res.WordDoc is not null)
        {
            _lastWordDoc = res.WordDoc;
            var sb = new StringBuilder();
            foreach (var b in res.WordDoc.Blocks)
            {
                sb.AppendLine(b.Kind switch
                {
                    "heading1" => $"# {b.Text}",
                    "heading2" => $"## {b.Text}",
                    "bullet" => $"• {b.Text}",
                    "table" => $"[表格: {b.Table?.Rows.Count ?? 0} 行]",
                    "image_region" => "[原图高清裁剪插图]",
                    _ => b.Text
                });
            }
            ResultTextBox.Text = sb.ToString();
            StatusText.Text = $"AI Word 结构提取完成 {suffix}";
            MetaText.Text = $"共 {res.WordDoc.Blocks.Count} 个文档块 · 点击「导出 .docx」保存";
        }
        else
        {
            ResultTextBox.Text = res.RawText;
            StatusText.Text = $"AI Markdown 提取完成 {suffix}";
            MetaText.Text = $"{res.RawText.Length} 字符 · 模型: {_settings.AiModel}";
        }
    }

    private void BindTablePreview(AiTableDocument doc)
    {
        var dt = new DataTable();
        int maxCols = doc.Rows.Count > 0 ? doc.Rows.Max(r => r.Cells.Count) : 0;
        for (int c = 0; c < maxCols; c++)
        {
            dt.Columns.Add($"列 {(char)('A' + (c % 26))}{(c >= 26 ? (c / 26).ToString() : "")}");
        }
        foreach (var row in doc.Rows)
        {
            var dr = dt.NewRow();
            for (int c = 0; c < Math.Min(maxCols, row.Cells.Count); c++)
            {
                dr[c] = row.Cells[c].Value;
            }
            dt.Rows.Add(dr);
        }
        _previewDataTable = dt;
        TablePreviewGrid.ItemsSource = dt.DefaultView;
    }

    private void SyncTableEditsBack()
    {
        if (_lastTableDoc is null || _previewDataTable is null) return;
        TablePreviewGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        TablePreviewGrid.CommitEdit(DataGridEditingUnit.Row, true);

        int rowCount = Math.Min(_lastTableDoc.Rows.Count, _previewDataTable.Rows.Count);
        for (int r = 0; r < rowCount; r++)
        {
            var row = _lastTableDoc.Rows[r];
            var dr = _previewDataTable.Rows[r];
            for (int c = 0; c < _previewDataTable.Columns.Count; c++)
            {
                string edited = dr[c]?.ToString() ?? string.Empty;
                while (row.Cells.Count <= c) row.Cells.Add(new AiTableCell());
                row.Cells[c].Value = edited;
            }
        }
    }

    private void UpdateActionButtonsForMode()
    {
        bool isOffline = _activeAiMode is null;
        bool isExcel = _activeAiMode == AiConversionMode.ExcelTable;
        bool isPpt = _activeAiMode == AiConversionMode.EditablePpt;
        bool isWord = _activeAiMode == AiConversionMode.WordDoc;
        bool isMd = _activeAiMode == AiConversionMode.MarkdownDoc;

        LanguageCombo.Visibility = isOffline ? Visibility.Visible : Visibility.Collapsed;
        TableResultHost.Visibility = isExcel ? Visibility.Visible : Visibility.Collapsed;
        TextResultHost.Visibility = isExcel ? Visibility.Collapsed : Visibility.Visible;

        BtnReRunAi.Visibility = isOffline ? Visibility.Collapsed : Visibility.Visible;
        BtnMergeLines.Visibility = isOffline ? Visibility.Visible : Visibility.Collapsed;
        BtnCopyHtmlTable.Visibility = isExcel ? Visibility.Visible : Visibility.Collapsed;
        BtnExportOffice.Visibility = (isExcel || isPpt || isWord) ? Visibility.Visible : Visibility.Collapsed;
        BtnExportOffice.Content = isExcel ? "导出 .xlsx" : isPpt ? "导出 .pptx" : "导出 .docx";
        BtnExportTxt.Content = isMd ? "导出 .md" : "导出 .txt";
        BtnExportTxt.Visibility = (isOffline || isMd) ? Visibility.Visible : Visibility.Collapsed;
        BtnCopyAll.Visibility = isExcel ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ModeOffline_Click(object sender, RoutedEventArgs e) => await RunOfflineOcrAsync((LanguageCombo.SelectedItem as OcrLanguageOption)?.Tag);
    private async void ModeExcel_Click(object sender, RoutedEventArgs e) => await RunAiConversionAsync(AiConversionMode.ExcelTable);
    private async void ModePpt_Click(object sender, RoutedEventArgs e) => await RunAiConversionAsync(AiConversionMode.EditablePpt);
    private async void ModeWord_Click(object sender, RoutedEventArgs e) => await RunAiConversionAsync(AiConversionMode.WordDoc);
    private async void ModeMarkdown_Click(object sender, RoutedEventArgs e) => await RunAiConversionAsync(AiConversionMode.MarkdownDoc);

    private async void ReRunAiButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeAiMode is { } mode)
        {
            await RunAiConversionAsync(mode, forceRefresh: true);
        }
    }

    private async void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _activeAiMode is not null) return;
        if (LanguageCombo.SelectedItem is OcrLanguageOption opt)
        {
            await RunOfflineOcrAsync(opt.Tag);
        }
    }

    private void CopyHtmlTableButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastTableDoc is null) return;
        SyncTableEditsBack();
        bool ok = OfficeDocumentExporter.CopyTableAsHtmlToClipboard(_lastTableDoc);
        StatusText.Text = ok ? "已复制表格（可直接 Ctrl+V 粘贴到 Excel/WPS）" : "剪贴板被占用，请重试";
    }

    private async void ExportOfficeButton_Click(object sender, RoutedEventArgs e)
    {
        string ext, filter, title;
        if (_activeAiMode == AiConversionMode.ExcelTable && _lastTableDoc is not null)
        {
            SyncTableEditsBack();
            ext = "xlsx"; filter = "Excel 工作簿 (*.xlsx)|*.xlsx"; title = "导出 Excel 工作簿";
        }
        else if (_activeAiMode == AiConversionMode.EditablePpt && _lastSlideDoc is not null)
        {
            ext = "pptx"; filter = "PowerPoint 演示文稿 (*.pptx)|*.pptx"; title = "导出可编辑 PPT";
        }
        else if (_activeAiMode == AiConversionMode.WordDoc && _lastWordDoc is not null)
        {
            ext = "docx"; filter = "Word 文档 (*.docx)|*.docx"; title = "导出 Word 文档";
        }
        else return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = title,
            FileName = $"SnapCraft_AI_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}",
            Filter = filter,
            AddExtension = true
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            if (ext == "xlsx" && _lastTableDoc is not null)
            {
                OfficeDocumentExporter.ExportToXlsx(_lastTableDoc, dlg.FileName);
            }
            else if (ext == "pptx" && _lastSlideDoc is not null)
            {
                using var snap = await CloneBitmapSafelyAsync(CancellationToken.None);
                if (snap is not null) OfficeDocumentExporter.ExportToPptx(_lastSlideDoc, snap, dlg.FileName);
            }
            else if (ext == "docx" && _lastWordDoc is not null)
            {
                using var snap = await CloneBitmapSafelyAsync(CancellationToken.None);
                if (snap is not null) OfficeDocumentExporter.ExportToDocx(_lastWordDoc, snap, dlg.FileName);
            }

            StatusText.Text = $"已导出 {Path.GetFileName(dlg.FileName)}";
            ToastNotificationWindow.ShowToast($"AI 导出成功 (.{ext})", Path.GetFileName(dlg.FileName), filePath: dlg.FileName, openFolder: true);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"导出失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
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
        bool isMd = _activeAiMode == AiConversionMode.MarkdownDoc;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = isMd ? "导出 Markdown" : "导出 OCR 文本",
            FileName = $"SnapCraft_OCR_{DateTime.Now:yyyyMMdd_HHmmss}.{(isMd ? "md" : "txt")}",
            Filter = isMd ? "Markdown (*.md)|*.md|文本文件 (*.txt)|*.txt" : "文本文件 (*.txt)|*.txt",
            AddExtension = true
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.WriteAllText(dlg.FileName, ResultTextBox.Text, Encoding.UTF8);
                StatusText.Text = "已导出文件";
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
