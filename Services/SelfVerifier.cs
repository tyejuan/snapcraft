using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using SnapCraft.Models;

namespace SnapCraft.Services;

internal static class SelfVerifier
{
    public static int Run(string reportPath)
    {
        var sb = new StringBuilder();
        bool allPassed = true;

        void Assert(bool cond, string label, string detail = "")
        {
            sb.AppendLine($"[{(cond ? "PASS" : "FAIL")}] {label}{(string.IsNullOrEmpty(detail) ? "" : " - " + detail)}");
            if (!cond) allPassed = false;
        }

        try
        {
            // Test 1: Pure downward scrolling stitch (no sticky bars)
            {
                int w = 420, totalH = 1100, viewH = 340;
                using var groundTruth = GenerateRichDocument(w, totalH);
                var stitcher = new LongScreenshotStitcher(w, viewH);
                int[] scrollOffsets = [0, 0, 58, 145, 210, 315, 420, 510, 625, 760];
                int stitchedCount = 0;

                foreach (int yOff in scrollOffsets)
                {
                    using var frame = SliceViewport(groundTruth, yOff, viewH, stickyTop: 0, stickyBottom: 0, scrollbarRatio: (double)yOff / (totalH - viewH));
                    var res = stitcher.FeedFrame(frame);
                    if (res == StitchFeedResult.Stitched) stitchedCount++;
                }

                using var result = stitcher.BuildFinalBitmap();
                int heightErr = Math.Abs(result.Height - totalH);
                double pixelErr = ComputeInteriorMad(groundTruth, result, excludeRightPx: 26);
                Assert(heightErr <= 2 && pixelErr < 2.0,
                    "LongScreenshotStitcher (normal scroll + moving scrollbar)",
                    $"ExpectedH={totalH}, ActualH={result.Height}, StitchedSteps={stitchedCount}, InteriorMAD={pixelErr:F2}");
            }

            // Test 2: Downward scrolling with sticky top header (44px) + sticky bottom bar (36px) + moving scrollbar
            {
                int w = 440, contentTotalH = 980, stickyTop = 44, stickyBottom = 36, viewH = 360;
                int contentViewH = viewH - stickyTop - stickyBottom;
                using var contentDoc = GenerateRichDocument(w, contentTotalH);
                var stitcher = new LongScreenshotStitcher(w, viewH);
                int[] offsets = [0, 65, 130, 215, 310, 410, 520, 610, 700];
                foreach (int yOff in offsets)
                {
                    using var frame = ComposeStickyViewport(contentDoc, yOff, viewH, stickyTop, stickyBottom, (double)yOff / (contentTotalH - contentViewH));
                    stitcher.FeedFrame(frame);
                }

                using var result = stitcher.BuildFinalBitmap();
                int expectedH = stickyTop + contentTotalH + stickyBottom;
                int heightErr = Math.Abs(result.Height - expectedH);
                var bgPreview = Task.Run(() => stitcher.BuildPreviewBitmapSource(210)).GetAwaiter().GetResult();
                Assert(heightErr <= 2 && bgPreview is { IsFrozen: true, PixelWidth: > 0 },
                    "LongScreenshotStitcher (sticky header + sticky footer + bg preview)",
                    $"ExpectedH={expectedH}, ActualH={result.Height}, Frames={stitcher.StitchedFrameCount}, Preview={bgPreview?.PixelWidth}x{bgPreview?.PixelHeight}");
            }

            // Test 2b: Solid white blank top/bottom margins must NOT be misclassified as sticky bars
            {
                int w = 420, totalH = 920, viewH = 340;
                using var doc = GenerateDocumentWithBlankMargins(w, totalH);
                var stitcher = new LongScreenshotStitcher(w, viewH);
                int[] offsets = [0, 75, 160, 260, 355, 460, 580];
                foreach (int yOff in offsets)
                {
                    using var frame = SliceViewport(doc, yOff, viewH, 0, 0, (double)yOff / (totalH - viewH));
                    stitcher.FeedFrame(frame);
                }
                using var result = stitcher.BuildFinalBitmap();
                int heightErr = Math.Abs(result.Height - totalH);
                Assert(heightErr <= 2,
                    "LongScreenshotStitcher (blank white top/bottom margins not misclassified as sticky)",
                    $"ExpectedH={totalH}, ActualH={result.Height}, Frames={stitcher.StitchedFrameCount}");
            }

            // Test 3: Annotation + Global-grid Mosaic + Blur + Highlighter + Number + Multi-line Text rendering
            {
                using var baseBmp = GenerateRichDocument(300, 200);
                var anns = new List<AnnotationItem>
                {
                    new RectAnnotation { Bounds = new System.Windows.Rect(20, 20, 100, 60), StrokeThickness = 3 },
                    new ArrowAnnotation { Start = new System.Windows.Point(30, 120), End = new System.Windows.Point(200, 150), StrokeThickness = 4 },
                    new HighlighterAnnotation { StrokeThickness = 4, Points = { new System.Windows.Point(30, 50), new System.Windows.Point(160, 50) } },
                    new MosaicAnnotation { BlockSize = 10, Radius = 15, Points = { new System.Windows.Point(150, 80), new System.Windows.Point(180, 80) } },
                    new BlurAnnotation { Bounds = new System.Windows.Rect(200, 30, 60, 40), BlurRadius = 6 },
                    new NumberAnnotation { Center = new System.Windows.Point(60, 60), Number = 1, Radius = 14 },
                    new TextAnnotation { Position = new System.Windows.Point(40, 130), Text = "SnapCraft Line1\nLine2", FontSize = 18 }
                };
                using var rendered = ImageExportService.RenderAnnotatedRegion(baseBmp, new RectI(13, 17, 260, 170), anns);
                Assert(rendered.Width == 260 && rendered.Height == 170, "ImageExportService.RenderAnnotatedRegion (all annotation types)", $"{rendered.Width}x{rendered.Height}");
            }

            // Test 4: Local Windows OCR engine
            {
                var langs = OcrService.GetAvailableLanguages();
                Assert(langs.Count > 0, "OcrService.GetAvailableLanguages", $"Count={langs.Count} ({string.Join(", ", langs.Select(l => l.Tag))})");

                if (langs.Count > 0)
                {
                    using var textBmp = new Bitmap(760, 120, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(textBmp))
                    {
                        g.Clear(Color.White);
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        using var font = new Font("Microsoft YaHei UI", 24, FontStyle.Regular, GraphicsUnit.Pixel);
                        g.DrawString("SnapCraft 截图长图识别测试 2026", font, Brushes.Black, 24, 40);
                    }
                    var ocrRes = Task.Run(() => OcrService.RecognizeAsync(textBmp)).GetAwaiter().GetResult();
                    bool recognized = ocrRes.Text.Contains("截图") && ocrRes.Text.Contains("2026");
                    Assert(recognized, "OcrService.RecognizeAsync", $"Text='{ocrRes.Text.Replace("\r\n", " ")}', Lang={ocrRes.LanguageTag}, {ocrRes.ElapsedMs}ms");
                }
            }

            // Test 5: Win32 Virtual Screen + Window Enumeration
            {
                var vb = ScreenCaptureService.GetVirtualScreenBounds();
                var wins = ScreenCaptureService.EnumerateVisibleWindows(vb);
                Assert(vb.Width > 0 && vb.Height > 0, "ScreenCaptureService.GetVirtualScreenBounds", $"{vb.X},{vb.Y} {vb.Width}x{vb.Height}");
                Assert(wins is not null, "ScreenCaptureService.EnumerateVisibleWindows", $"VisibleWindows={wins?.Count ?? 0}");
            }

            // Test 6: Instantiate all WPF windows & verify icon/theme XAML resources load cleanly
            {
                var settings = new AppSettings();
                using var sampleBmp = GenerateRichDocument(200, 140);
                using var ocrClone = (Bitmap)sampleBmp.Clone();
                using var pinClone = (Bitmap)sampleBmp.Clone();
                var w1 = new SnapCraft.Views.SettingsWindow(settings, () => (new List<string>(), null));
                var w2 = new SnapCraft.Views.OcrResultWindow(ocrClone);
                var w3 = new SnapCraft.Views.PinWindow(pinClone, settings, b => b.Dispose());
                var w4 = new SnapCraft.Views.ScrollingFrameWindow(new RectI(10, 10, 200, 140));
                var w5 = new SnapCraft.Views.ScrollingControlWindow(new RectI(10, 10, 200, 140), (_, b) => b?.Dispose());
                var w6 = new SnapCraft.Views.CaptureOverlayWindow(sampleBmp, new RectI(0, 0, 200, 140), []);
                var w7 = new SnapCraft.Views.RecordingFrameWindow(new RectI(10, 10, 200, 140));
                var w8 = new SnapCraft.Views.RecordingControlBar(new RectI(10, 10, 200, 140), settings, _ => { });
                var hist = new CaptureHistoryService();
                var noop = new Action(() => { });
                var w9 = new SnapCraft.Views.TrayFlyoutWindow(settings, hist, 0,
                    new SnapCraft.Views.TrayFlyoutCallbacks(noop, _ => { }, noop, noop, noop, noop, noop, noop, _ => { }, _ => { }, _ => { }, noop, noop, noop, noop));
                var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/SnapCraft.ico"));
                Assert(w1 is not null && w2 is not null && w3 is not null && w4 is not null && w5 is not null && w6 is not null && w7 is not null && w8 is not null && w9 is not null && iconStream is not null,
                    "WPF XAML Views & SnapCraft.ico Resource Load",
                    "All 9 Fluent windows + embedded .ico parsed cleanly");
                iconStream?.Stream.Dispose();
            }

            // Test 6b: DPAPI secret protection + Office OpenXML (.xlsx / .pptx / .docx) export
            {
                string secret = "sk-test-snapcraft-12345";
                string enc = ThemeService.ProtectSecret(secret);
                string dec = ThemeService.UnprotectSecret(enc);
                Assert(dec == secret && enc != secret, "ThemeService DPAPI Protect/Unprotect", "Round-trip verified");

                string tempDir = Path.Combine(Path.GetTempPath(), "SnapCraft_SelfTest");
                Directory.CreateDirectory(tempDir);
                var table = new SnapCraft.Services.Ai.AiTableDocument
                {
                    SheetName = "Q1汇总",
                    Merges = ["A1:C1", "A2:C2"],
                    Rows =
                    [
                        new() { RowRole = "title", IsHeader = true, Cells = [new() { Value = "2026 Q1 销售汇总表", Bold = true }, new(), new()] },
                        new() { RowRole = "subtitle", Cells = [new() { Value = "单位：万元" }, new(), new()] },
                        new() { RowRole = "header", IsHeader = true, Cells = [new() { Value = "区域" }, new() { Value = "营收" }, new() { Value = "同比" }] },
                        new() { RowRole = "section", Cells = [new() { Value = "一、核心区" }, new(), new()] },
                        new() { RowRole = "data", Cells = [new() { Value = "华东" }, new() { Value = "128.5", Type = "number" }, new() { Value = "24.2%", Type = "percent" }] },
                        new() { RowRole = "total", Cells = [new() { Value = "合计" }, new() { Value = "128.5", Type = "number" }, new() { Value = "24.2%", Type = "percent" }] }
                    ]
                };
                // Verify bare JSON number & compact 2D-array table row deserialization (R3 + Word/PPT table tolerance)
                var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsedTable = System.Text.Json.JsonSerializer.Deserialize<SnapCraft.Services.Ai.AiTableDocument>(
                    """{"sheetName":"S1","rows":[["名称","单价"],{"rowRole":"data","cells":[{"value":128.5,"type":"number"},true]}]}""",
                    jsonOpts);
                Assert(parsedTable is { Rows.Count: 2 } && parsedTable.Rows[0].Cells[0].Value == "名称" && parsedTable.Rows[1].Cells[0].Value == "128.5" && parsedTable.Rows[1].Cells[1].Value == "true",
                    "Flexible JSON Converters (2D-array rows + bare numbers/booleans)", "Deserialized cleanly");

                string xlsxPath = Path.Combine(tempDir, "test.xlsx");
                SnapCraft.Services.Ai.OfficeDocumentExporter.ExportToXlsx(table, xlsxPath);

                using var slideSrc = GenerateRichDocument(320, 180);
                var slide = new SnapCraft.Services.Ai.AiSlideDocument
                {
                    Title = "Demo",
                    BackgroundColor = "#FFFFFF",
                    Elements =
                    [
                        new() { Kind = "shape", X = 0.05, Y = 0.15, W = 0.4, H = 0.7, FillColor = "#F1F5F9" },
                        new() { Kind = "text_box", X = 0.06, Y = 0.05, W = 0.8, H = 0.1, Text = "SnapCraft AI PPT", FontSize = 24, Bold = true },
                        new() { Kind = "image_region", X = 0.5, Y = 0.2, W = 0.4, H = 0.6 },
                        new() { Kind = "table", X = 0.06, Y = 0.25, W = 0.4, H = 0.4, Table = table }
                    ]
                };
                string pptxPath = Path.Combine(tempDir, "test.pptx");
                SnapCraft.Services.Ai.OfficeDocumentExporter.ExportToPptx(slide, slideSrc, pptxPath);

                var word = new SnapCraft.Services.Ai.AiWordDocument
                {
                    Title = "Demo",
                    Blocks =
                    [
                        new() { Kind = "heading1", Text = "标题一" },
                        new() { Kind = "paragraph", Text = "正文内容" },
                        new() { Kind = "image_region", X = 0.1, Y = 0.1, W = 0.5, H = 0.4 },
                        new() { Kind = "table", Table = table }
                    ]
                };
                string docxPath = Path.Combine(tempDir, "test.docx");
                SnapCraft.Services.Ai.OfficeDocumentExporter.ExportToDocx(word, slideSrc, docxPath);

                long xlLen = new FileInfo(xlsxPath).Length;
                long ppLen = new FileInfo(pptxPath).Length;
                long dcLen = new FileInfo(docxPath).Length;
                Assert(xlLen > 1200 && ppLen > 2000 && dcLen > 2000,
                    "OfficeDocumentExporter (R1/R2/R11 .xlsx / .pptx / .docx)",
                    $"xlsx={xlLen}B, pptx={ppLen}B, docx={dcLen}B");

                try { File.Delete(xlsxPath); File.Delete(pptxPath); File.Delete(docxPath); } catch { }
            }

            // Test 7: Screen Recording Encoders (GIF89a & Media Foundation H.264 MP4)
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "SnapCraft_SelfTest");
                Directory.CreateDirectory(tempDir);
                int rw = 160, rh = 120;
                byte[] frame = new byte[rw * rh * 4];
                for (int i = 0; i < frame.Length; i += 4)
                {
                    frame[i] = 220; frame[i + 1] = 120; frame[i + 2] = 40; frame[i + 3] = 255;
                }

                string gifPath = Path.Combine(tempDir, "test.gif");
                using (var gif = new SnapCraft.Services.Recording.GifWriter(gifPath, rw, rh))
                {
                    gif.WriteFrame(frame, 10);
                    gif.WriteFrame(frame, 10);
                }
                long gifLen = new FileInfo(gifPath).Length;
                Assert(gifLen > 200, "GifWriter (GIF89a LZW encoding)", $"Size={gifLen} bytes");

                string mp4Path = Path.Combine(tempDir, "test.mp4");
                using (var mp4 = new SnapCraft.Services.Recording.MediaFoundationMp4Writer(mp4Path, rw, rh, 15, 1_500_000, enableAudio: false))
                {
                    for (int f = 0; f < 5; f++)
                    {
                        mp4.WriteVideoFrame(frame, rw * 4, f * 666_667L, 666_667L);
                    }
                    mp4.FinalizeFile();
                }
                long mp4Len = new FileInfo(mp4Path).Length;
                Assert(mp4Len > 500, "MediaFoundationMp4Writer (H.264 MP4 encoding)", $"Size={mp4Len} bytes");

                // Test 8: Full ScreenRecordingSession STA->MTA end-to-end (with audio mixer enabled)
                string sessionMp4 = Path.Combine(tempDir, "session_test.mp4");
                Exception? sessionErr = null;
                var recOpts = new RecordingOptions
                {
                    CaptureRect = new RectI(0, 0, 160, 120),
                    Format = RecordingFormat.Mp4,
                    Fps = 15,
                    Quality = RecordingQuality.Standard,
                    CaptureSystemAudio = true,
                    CaptureMicrophone = false,
                    CaptureCursor = true,
                    OutputPath = sessionMp4
                };
                using (var session = new SnapCraft.Services.Recording.ScreenRecordingSession(recOpts))
                {
                    session.RecordingFailed += ex => sessionErr = ex;
                    session.Start();
                    System.Threading.Thread.Sleep(450);
                    session.StopAndFinalize(discard: false);
                }
                long sessionLen = File.Exists(sessionMp4) ? new FileInfo(sessionMp4).Length : 0;
                Assert(sessionErr is null && sessionLen > 500,
                    "ScreenRecordingSession (STA->MTA full recording + audio)",
                    sessionErr is not null ? sessionErr.Message : $"Size={sessionLen} bytes");

                try { File.Delete(gifPath); File.Delete(mp4Path); File.Delete(sessionMp4); } catch { }
            }
        }
        catch (Exception ex)
        {
            allPassed = false;
            sb.AppendLine($"[EXCEPTION] {ex}");
        }

        File.WriteAllText(reportPath, sb.ToString());
        return allPassed ? 0 : 1;
    }

    private static Bitmap GenerateDocumentWithBlankMargins(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);

        // Leave 45px blank white margin at top and bottom, rich content in between
        using var font = new Font("Consolas", 13, FontStyle.Bold);
        var rnd = new Random(99);
        for (int y = 45; y < height - 55; y += 26)
        {
            using var brush = new SolidBrush(Color.FromArgb(rnd.Next(50, 190), rnd.Next(50, 190), rnd.Next(50, 190)));
            g.FillRectangle(brush, 18, y, rnd.Next(45, 120), 16);
            g.DrawString($"BlankMarginRow #{y:0000} {rnd.Next(1000, 9999)}", font, Brushes.Black, 150, y);
        }
        return bmp;
    }

    private static Bitmap GenerateRichDocument(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(248, 250, 252));

        using var font = new Font("Consolas", 14, FontStyle.Bold);
        var rnd = new Random(42);
        for (int y = 8; y < height - 24; y += 28)
        {
            var barColor = Color.FromArgb(rnd.Next(40, 200), rnd.Next(40, 200), rnd.Next(40, 200));
            using var brush = new SolidBrush(barColor);
            g.FillRectangle(brush, 16, y, rnd.Next(50, 140), 18);
            g.DrawString($"Row #{y:0000} - SnapCraft Stitch Check {rnd.Next(100, 999)}", font, Brushes.Black, 166, y);
        }
        return bmp;
    }

    private static Bitmap SliceViewport(Bitmap doc, int yOff, int viewH, int stickyTop, int stickyBottom, double scrollbarRatio)
    {
        var frame = new Bitmap(doc.Width, viewH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(frame);
        g.DrawImage(doc, new Rectangle(0, 0, doc.Width, viewH), new Rectangle(0, yOff, doc.Width, viewH), GraphicsUnit.Pixel);
        DrawScrollbar(g, doc.Width, viewH, scrollbarRatio);
        return frame;
    }

    private static Bitmap ComposeStickyViewport(Bitmap contentDoc, int yOff, int viewH, int stickyTop, int stickyBottom, double scrollbarRatio)
    {
        int contentH = viewH - stickyTop - stickyBottom;
        var frame = new Bitmap(contentDoc.Width, viewH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(frame);
        g.DrawImage(contentDoc, new Rectangle(0, stickyTop, contentDoc.Width, contentH), new Rectangle(0, yOff, contentDoc.Width, contentH), GraphicsUnit.Pixel);

        // Fixed top navbar
        using (var topBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
            g.FillRectangle(topBrush, 0, 0, contentDoc.Width, stickyTop);
        using (var f = new Font("Segoe UI", 12, FontStyle.Bold))
            g.DrawString("FIXED STICKY HEADER", f, Brushes.White, 16, 12);

        // Fixed bottom bar
        using (var botBrush = new SolidBrush(Color.FromArgb(226, 232, 240)))
            g.FillRectangle(botBrush, 0, viewH - stickyBottom, contentDoc.Width, stickyBottom);
        using (var f = new Font("Segoe UI", 11))
            g.DrawString("Fixed Footer Input Bar...", f, Brushes.DimGray, 16, viewH - stickyBottom + 8);

        DrawScrollbar(g, contentDoc.Width, viewH, scrollbarRatio);
        return frame;
    }

    private static void DrawScrollbar(Graphics g, int width, int height, double ratio)
    {
        int sbW = 14;
        g.FillRectangle(Brushes.Gainsboro, width - sbW, 0, sbW, height);
        int thumbH = 54;
        int thumbY = (int)Math.Round(Math.Clamp(ratio, 0, 1) * (height - thumbH));
        g.FillRectangle(Brushes.SlateGray, width - sbW + 2, thumbY, sbW - 4, thumbH);
    }

    private static double ComputeInteriorMad(Bitmap a, Bitmap b, int excludeRightPx)
    {
        int w = Math.Min(a.Width, b.Width) - excludeRightPx;
        int h = Math.Min(a.Height, b.Height);
        long sum = 0, count = 0;
        for (int y = 0; y < h; y += 3)
        {
            for (int x = 6; x < w; x += 4)
            {
                var ca = a.GetPixel(x, y);
                var cb = b.GetPixel(x, y);
                sum += Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                count += 3;
            }
        }
        return count > 0 ? (double)sum / count : 0;
    }
}
