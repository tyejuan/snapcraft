using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services;

public static class ImageExportService
{
    private static readonly uint CfPng = Win32.RegisterClipboardFormat("PNG");

    /// <summary>
    /// Copies a bitmap to the Windows clipboard using pure Win32 APIs (CF_DIB + PNG).
    /// Avoids WPF OLE Clipboard / delayed rendering so RDP (rdpclip.exe) never stalls or locks ownership.
    /// </summary>
    public static bool CopyBitmapToClipboard(Bitmap bitmap)
    {
        byte[] dibBytes = BuildDibBytes(bitmap);
        byte[] pngBytes = BuildPngBytes(bitmap);

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (Win32.OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    if (!Win32.EmptyClipboard())
                        return false;

                    bool dibOk = SetClipboardBytes(Win32.CF_DIB, dibBytes);
                    if (CfPng != 0)
                    {
                        SetClipboardBytes(CfPng, pngBytes);
                    }
                    return dibOk;
                }
                finally
                {
                    Win32.CloseClipboard();
                }
            }
            Thread.Sleep(30);
        }
        return false;
    }

    /// <summary>
    /// Copies Unicode text to the Windows clipboard using pure Win32 CF_UNICODETEXT.
    /// </summary>
    public static bool CopyTextToClipboard(string text)
    {
        byte[] utf16Bytes = System.Text.Encoding.Unicode.GetBytes((text ?? string.Empty) + "\0");

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (Win32.OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    if (!Win32.EmptyClipboard())
                        return false;

                    return SetClipboardBytes(Win32.CF_UNICODETEXT, utf16Bytes);
                }
                finally
                {
                    Win32.CloseClipboard();
                }
            }
            Thread.Sleep(30);
        }
        return false;
    }

    private static bool SetClipboardBytes(uint format, byte[] data)
    {
        IntPtr hGlobal = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (hGlobal == IntPtr.Zero)
            return false;

        IntPtr ptr = Win32.GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            Win32.GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            Win32.GlobalUnlock(hGlobal);
        }

        if (Win32.SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            Win32.GlobalFree(hGlobal);
            return false;
        }
        // Ownership transferred to the Windows clipboard — do NOT free hGlobal.
        return true;
    }

    private static byte[] BuildDibBytes(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        int rowStride = width * 4;
        int imageSize = rowStride * height;
        int headerSize = Marshal.SizeOf<Win32.BITMAPINFOHEADER>();

        var header = new Win32.BITMAPINFOHEADER
        {
            biSize = (uint)headerSize,
            biWidth = width,
            biHeight = height, // Positive = standard bottom-up DIB for maximum app & RDP compatibility
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Win32.BI_RGB,
            biSizeImage = (uint)imageSize
        };

        byte[] dib = new byte[headerSize + imageSize];
        IntPtr headerPtr = Marshal.AllocHGlobal(headerSize);
        try
        {
            Marshal.StructureToPtr(header, headerPtr, false);
            Marshal.Copy(headerPtr, dib, 0, headerSize);
        }
        finally
        {
            Marshal.FreeHGlobal(headerPtr);
        }

        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            IntPtr scan0 = data.Scan0;
            for (int y = 0; y < height; y++)
            {
                int srcRow = height - 1 - y;
                Marshal.Copy(scan0 + srcRow * data.Stride, dib, headerSize + y * rowStride, rowStride);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return dib;
    }

    private static byte[] BuildPngBytes(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    public static Bitmap? GetClipboardBitmap()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsImage())
                {
                    var source = System.Windows.Clipboard.GetImage();
                    if (source is not null)
                    {
                        return ScreenCaptureService.FromBitmapSource(source);
                    }
                }
                return null;
            }
            catch (COMException) when (attempt < 3)
            {
                Thread.Sleep(25);
            }
        }
        return null;
    }

    public static string? SaveBitmapWithDialog(Bitmap bitmap, AppSettings settings, string prefix = "SnapCraft")
    {
        string saveDir = ResolveWritableDirectory(settings.DefaultSaveDirectory);
        bool isJpeg = string.Equals(settings.ImageFormat, "JPEG", StringComparison.OrdinalIgnoreCase);
        string ext = isJpeg ? "jpg" : "png";
        string defaultName = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}";

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存截图",
            InitialDirectory = saveDir,
            FileName = defaultName,
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP 图片 (*.bmp)|*.bmp",
            FilterIndex = isJpeg ? 2 : 1,
            AddExtension = true
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                SaveToFile(bitmap, dlg.FileName, settings.JpegQuality);
                if (settings.CopyToClipboardOnSave)
                {
                    CopyBitmapToClipboard(bitmap);
                }
                return dlg.FileName;
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"保存图片失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }

        return null;
    }

    public static string? QuickSaveBitmap(Bitmap bitmap, AppSettings settings, string? prefixOverride = null)
    {
        try
        {
            string saveDir = ResolveWritableDirectory(settings.DefaultSaveDirectory);
            bool isJpeg = string.Equals(settings.ImageFormat, "JPEG", StringComparison.OrdinalIgnoreCase);
            string ext = isJpeg ? "jpg" : "png";
            string prefix = string.IsNullOrWhiteSpace(prefixOverride)
                ? (string.IsNullOrWhiteSpace(settings.FileNamePrefix) ? "SnapCraft" : settings.FileNamePrefix.Trim())
                : prefixOverride;
            string path = Path.Combine(saveDir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.{ext}");
            SaveToFile(bitmap, path, settings.JpegQuality);
            if (settings.CopyToClipboardOnSave)
            {
                CopyBitmapToClipboard(bitmap);
            }
            return path;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"快速保存失败：{ex.Message}", "SnapCraft", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }

    private static string ResolveWritableDirectory(string configuredDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(configuredDir))
            {
                Directory.CreateDirectory(configuredDir);
                return configuredDir;
            }
        }
        catch
        {
            // Fall through to safe fallback when configured drive/network path is unavailable
        }

        string fallback = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    public static void SaveToFile(Bitmap bitmap, string path, int jpegQuality = 92)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg")
        {
            var encoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(jpegQuality, 10, 100));
            bitmap.Save(path, encoder, encParams);
        }
        else if (ext == ".bmp")
        {
            bitmap.Save(path, ImageFormat.Bmp);
        }
        else
        {
            bitmap.Save(path, ImageFormat.Png);
        }
    }

    /// <summary>
    /// Renders annotations onto a cropped copy of the full virtual screenshot.
    /// Annotation coordinates are in virtual-screen physical pixels.
    /// </summary>
    public static Bitmap RenderAnnotatedRegion(Bitmap fullScreenshot, RectI selectionRelativeToImage, IReadOnlyList<AnnotationItem> annotations)
    {
        var result = ScreenCaptureService.CropBitmap(fullScreenshot, selectionRelativeToImage);
        if (annotations.Count == 0)
            return result;

        // First apply pixel-level effects (mosaics & blurs) directly to bitmap pixels
        foreach (var item in annotations)
        {
            if (item is MosaicAnnotation mosaic)
            {
                ApplyMosaic(result, mosaic, selectionRelativeToImage.X, selectionRelativeToImage.Y);
            }
            else if (item is BlurAnnotation blur)
            {
                ApplyBoxBlur(result, blur, selectionRelativeToImage.X, selectionRelativeToImage.Y);
            }
        }

        using var g = Graphics.FromImage(result);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float ox = -selectionRelativeToImage.X;
        float oy = -selectionRelativeToImage.Y;

        foreach (var item in annotations)
        {
            var c = System.Drawing.Color.FromArgb(item.StrokeColor.A, item.StrokeColor.R, item.StrokeColor.G, item.StrokeColor.B);
            float thickness = (float)Math.Max(1.0, item.StrokeThickness);

            switch (item)
            {
                case RectAnnotation rect:
                {
                    using var pen = new Pen(c, thickness) { LineJoin = LineJoin.Miter };
                    g.DrawRectangle(pen,
                        (float)rect.Bounds.X + ox,
                        (float)rect.Bounds.Y + oy,
                        (float)rect.Bounds.Width,
                        (float)rect.Bounds.Height);
                    break;
                }
                case EllipseAnnotation ellipse:
                {
                    using var pen = new Pen(c, thickness);
                    g.DrawEllipse(pen,
                        (float)ellipse.Bounds.X + ox,
                        (float)ellipse.Bounds.Y + oy,
                        (float)ellipse.Bounds.Width,
                        (float)ellipse.Bounds.Height);
                    break;
                }
                case ArrowAnnotation arrow:
                {
                    DrawArrow(g, c, thickness,
                        new PointF((float)arrow.Start.X + ox, (float)arrow.Start.Y + oy),
                        new PointF((float)arrow.End.X + ox, (float)arrow.End.Y + oy));
                    break;
                }
                case BrushAnnotation brush when brush.Points.Count >= 2:
                {
                    using var pen = new Pen(c, thickness)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                    var pts = brush.Points.Select(p => new PointF((float)p.X + ox, (float)p.Y + oy)).ToArray();
                    g.DrawLines(pen, pts);
                    break;
                }
                case HighlighterAnnotation hl when hl.Points.Count >= 2:
                {
                    var hlColor = System.Drawing.Color.FromArgb(105, c.R, c.G, c.B);
                    using var pen = new Pen(hlColor, MathF.Max(14f, thickness * 3.8f))
                    {
                        StartCap = LineCap.Flat,
                        EndCap = LineCap.Flat,
                        LineJoin = LineJoin.Round
                    };
                    var pts = hl.Points.Select(p => new PointF((float)p.X + ox, (float)p.Y + oy)).ToArray();
                    g.DrawLines(pen, pts);
                    break;
                }
                case NumberAnnotation num:
                {
                    float cx = (float)num.Center.X + ox;
                    float cy = (float)num.Center.Y + oy;
                    float r = (float)Math.Max(11, num.Radius);
                    using var shadowBrush = new SolidBrush(System.Drawing.Color.FromArgb(100, 0, 0, 0));
                    using var fillBrush = new SolidBrush(c);
                    using var borderPen = new Pen(System.Drawing.Color.White, 2f);
                    g.FillEllipse(shadowBrush, cx - r + 1.5f, cy - r + 1.5f, r * 2, r * 2);
                    g.FillEllipse(fillBrush, cx - r, cy - r, r * 2, r * 2);
                    g.DrawEllipse(borderPen, cx - r, cy - r, r * 2, r * 2);

                    using var font = new Font("Segoe UI", r * 1.12f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                    using var textFmt = new StringFormat
                    {
                        Alignment = StringAlignment.Center,
                        LineAlignment = StringAlignment.Center
                    };
                    var textColor = (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) > 186
                        ? System.Drawing.Color.FromArgb(20, 24, 34)
                        : System.Drawing.Color.White;
                    using var textBrush = new SolidBrush(textColor);
                    g.DrawString(num.Number.ToString(), font, textBrush, new RectangleF(cx - r, cy - r + 0.5f, r * 2, r * 2), textFmt);
                    break;
                }
                case TextAnnotation text when !string.IsNullOrWhiteSpace(text.Text):
                {
                    using var font = new Font("Microsoft YaHei UI", (float)text.FontSize, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                    using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(140, 0, 0, 0));
                    using var fgBrush = new SolidBrush(c);
                    using var fmt = new StringFormat(StringFormat.GenericTypographic)
                    {
                        FormatFlags = StringFormatFlags.MeasureTrailingSpaces
                    };
                    float tx = (float)text.Position.X + ox;
                    float ty = (float)text.Position.Y + oy;
                    g.DrawString(text.Text, font, bgBrush, tx + 1.5f, ty + 1.5f, fmt);
                    g.DrawString(text.Text, font, fgBrush, tx, ty, fmt);
                    break;
                }
            }
        }

        return result;
    }

    private static void DrawArrow(Graphics g, System.Drawing.Color color, float thickness, PointF start, PointF end)
    {
        float dx = end.X - start.X;
        float dy = end.Y - start.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 2f) return;

        float ux = dx / len;
        float uy = dy / len;
        float headLen = MathF.Max(14f, thickness * 4.5f);
        float headWidth = MathF.Max(9f, thickness * 2.8f);
        if (headLen > len * 0.7f) headLen = len * 0.7f;

        var basePt = new PointF(end.X - ux * headLen, end.Y - uy * headLen);
        var leftPt = new PointF(basePt.X - uy * headWidth * 0.5f, basePt.Y + ux * headWidth * 0.5f);
        var rightPt = new PointF(basePt.X + uy * headWidth * 0.5f, basePt.Y - ux * headWidth * 0.5f);

        using var pen = new Pen(color, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Flat };
        g.DrawLine(pen, start, new PointF(end.X - ux * (headLen * 0.7f), end.Y - uy * (headLen * 0.7f)));

        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[] { end, leftPt, rightPt });
    }

    private static unsafe void ApplyMosaic(Bitmap bmp, MosaicAnnotation mosaic, int originX, int originY)
    {
        if (mosaic.Points.Count == 0) return;

        int block = Math.Clamp(mosaic.BlockSize, 6, 32);
        double radius = Math.Max(block, mosaic.Radius);
        int width = bmp.Width;
        int height = bmp.Height;

        // Align mosaic blocks on the global virtual-screen grid so preview and export match pixel-for-pixel
        var touchedBlocks = new HashSet<(int bx, int by)>();
        foreach (var pt in mosaic.Points)
        {
            int minBx = (int)Math.Floor((pt.X - radius) / block);
            int maxBx = (int)Math.Floor((pt.X + radius) / block);
            int minBy = (int)Math.Floor((pt.Y - radius) / block);
            int maxBy = (int)Math.Floor((pt.Y + radius) / block);

            for (int by = minBy; by <= maxBy; by++)
            {
                int ly0 = by * block - originY;
                int ly1 = ly0 + block;
                if (ly1 <= 0 || ly0 >= height) continue;

                for (int bx = minBx; bx <= maxBx; bx++)
                {
                    int lx0 = bx * block - originX;
                    int lx1 = lx0 + block;
                    if (lx1 <= 0 || lx0 >= width) continue;
                    touchedBlocks.Add((bx, by));
                }
            }
        }

        if (touchedBlocks.Count == 0) return;

        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;

            foreach (var (bx, by) in touchedBlocks)
            {
                int x0 = Math.Max(0, bx * block - originX);
                int y0 = Math.Max(0, by * block - originY);
                int x1 = Math.Min(width, (bx + 1) * block - originX);
                int y1 = Math.Min(height, (by + 1) * block - originY);
                if (x0 >= x1 || y0 >= y1) continue;

                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;
                for (int y = y0; y < y1; y++)
                {
                    byte* row = basePtr + y * stride;
                    for (int x = x0; x < x1; x++)
                    {
                        byte* px = row + x * 4;
                        sumB += px[0];
                        sumG += px[1];
                        sumR += px[2];
                        count++;
                    }
                }

                if (count == 0) continue;
                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);

                for (int y = y0; y < y1; y++)
                {
                    byte* row = basePtr + y * stride;
                    for (int x = x0; x < x1; x++)
                    {
                        byte* px = row + x * 4;
                        px[0] = avgB;
                        px[1] = avgG;
                        px[2] = avgR;
                        px[3] = 255;
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static unsafe void ApplyBoxBlur(Bitmap bmp, BlurAnnotation blur, int originX, int originY)
    {
        int x0 = Math.Max(0, (int)Math.Floor(blur.Bounds.X) - originX);
        int y0 = Math.Max(0, (int)Math.Floor(blur.Bounds.Y) - originY);
        int x1 = Math.Min(bmp.Width, (int)Math.Ceiling(blur.Bounds.Right) - originX);
        int y1 = Math.Min(bmp.Height, (int)Math.Ceiling(blur.Bounds.Bottom) - originY);
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw < 2 || rh < 2) return;

        int radius = Math.Clamp(blur.BlurRadius, 3, 24);
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;
            byte[] src = new byte[rw * rh * 4];
            byte[] tmp = new byte[rw * rh * 4];

            for (int y = 0; y < rh; y++)
            {
                Marshal.Copy(data.Scan0 + (y0 + y) * stride + x0 * 4, src, y * rw * 4, rw * 4);
            }

            // Two separable horizontal + vertical box blur passes closely approximate Gaussian blur
            for (int pass = 0; pass < 2; pass++)
            {
                // Horizontal pass: src -> tmp
                for (int y = 0; y < rh; y++)
                {
                    int rowOff = y * rw * 4;
                    for (int x = 0; x < rw; x++)
                    {
                        int lx = Math.Max(0, x - radius);
                        int rx = Math.Min(rw - 1, x + radius);
                        int sb = 0, sg = 0, sr = 0, cnt = rx - lx + 1;
                        for (int k = lx; k <= rx; k++)
                        {
                            int p = rowOff + k * 4;
                            sb += src[p]; sg += src[p + 1]; sr += src[p + 2];
                        }
                        int d = rowOff + x * 4;
                        tmp[d] = (byte)(sb / cnt);
                        tmp[d + 1] = (byte)(sg / cnt);
                        tmp[d + 2] = (byte)(sr / cnt);
                        tmp[d + 3] = 255;
                    }
                }
                // Vertical pass: tmp -> src
                for (int x = 0; x < rw; x++)
                {
                    for (int y = 0; y < rh; y++)
                    {
                        int ty = Math.Max(0, y - radius);
                        int by = Math.Min(rh - 1, y + radius);
                        int sb = 0, sg = 0, sr = 0, cnt = by - ty + 1;
                        for (int k = ty; k <= by; k++)
                        {
                            int p = (k * rw + x) * 4;
                            sb += tmp[p]; sg += tmp[p + 1]; sr += tmp[p + 2];
                        }
                        int d = (y * rw + x) * 4;
                        src[d] = (byte)(sb / cnt);
                        src[d + 1] = (byte)(sg / cnt);
                        src[d + 2] = (byte)(sr / cnt);
                        src[d + 3] = 255;
                    }
                }
            }

            for (int y = 0; y < rh; y++)
            {
                Marshal.Copy(src, y * rw * 4, data.Scan0 + (y0 + y) * stride + x0 * 4, rw * 4);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
