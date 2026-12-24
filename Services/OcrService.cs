using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SnapCraft.Services;

public sealed record OcrLanguageOption(string Tag, string DisplayName);

public sealed record OcrResultData(string Text, string LanguageTag, int LineCount, long ElapsedMs);

public static class OcrService
{
    public static List<OcrLanguageOption> GetAvailableLanguages()
    {
        return OcrEngine.AvailableRecognizerLanguages
            .Select(l => new OcrLanguageOption(l.LanguageTag, l.DisplayName))
            .ToList();
    }

    public static async Task<OcrResultData> RecognizeAsync(Bitmap bitmap, string? preferredLanguageTag = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        OcrEngine? engine = null;
        if (!string.IsNullOrWhiteSpace(preferredLanguageTag))
        {
            var lang = new Language(preferredLanguageTag);
            if (OcrEngine.IsLanguageSupported(lang))
            {
                engine = OcrEngine.TryCreateFromLanguage(lang);
            }
        }

        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            var first = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
            if (first is not null)
            {
                engine = OcrEngine.TryCreateFromLanguage(first);
            }
        }

        if (engine is null)
        {
            throw new InvalidOperationException("未检测到可用的 Windows OCR 语言包，请在 Windows 设置 -> 时间和语言 中添加语言包。");
        }

        // Upscale tiny crops slightly so Windows OCR recognizes small UI fonts accurately
        Bitmap? scaled = null;
        Bitmap target = bitmap;
        if (bitmap.Width < 120 || bitmap.Height < 40)
        {
            int scale = 2;
            scaled = new Bitmap(bitmap.Width * scale, bitmap.Height * scale, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(bitmap, 0, 0, scaled.Width, scaled.Height);
            target = scaled;
        }

        try
        {
            using var softwareBitmap = await ToSoftwareBitmapAsync(target).ConfigureAwait(false);
            var ocrResult = await engine.RecognizeAsync(softwareBitmap).AsTask().ConfigureAwait(false);
            sw.Stop();

            string formatted = FormatLines(ocrResult);
            return new OcrResultData(
                formatted,
                engine.RecognizerLanguage.LanguageTag,
                ocrResult.Lines.Count,
                sw.ElapsedMilliseconds);
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    private static async Task<SoftwareBitmap> ToSoftwareBitmapAsync(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        byte[] bytes = ms.ToArray();

        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            await writer.FlushAsync().AsTask().ConfigureAwait(false);
            writer.DetachStream();
        }

        ras.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
        var sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask().ConfigureAwait(false);
        return sb;
    }

    private static string FormatLines(OcrResult result)
    {
        var sb = new StringBuilder();
        foreach (var line in result.Lines)
        {
            if (sb.Length > 0) sb.AppendLine();

            string? prev = null;
            foreach (var word in line.Words)
            {
                string w = word.Text;
                if (prev is not null && NeedsSpaceBetween(prev, w))
                {
                    sb.Append(' ');
                }
                sb.Append(w);
                prev = w;
            }
        }
        return sb.ToString();
    }

    private static bool NeedsSpaceBetween(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0) return false;
        char last = left[^1];
        char first = right[0];
        // Avoid inserting spaces between adjacent CJK characters/punctuation
        if (IsCjk(last) && IsCjk(first)) return false;
        return true;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3000' && c <= '\u303F') ||
        (c >= '\uFF00' && c <= '\uFFEF');
}
