using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Media.Imaging;

namespace SnapCraft.Services;

public sealed record CaptureHistoryItem(
    Guid Id,
    DateTime CapturedAt,
    int Width,
    int Height,
    string SourceLabel,
    string? SavedFilePath,
    byte[] PngBytes,
    BitmapSource? Thumbnail)
{
    public string DisplayTitle =>
        $"{CapturedAt:HH:mm:ss}  {SourceLabel} ({Width}×{Height})";
}

/// <summary>
/// Keeps recent screenshots as compact in-memory PNG byte arrays plus pre-scaled frozen thumbnails
/// so TrayFlyoutWindow opens instantaneously even for very tall scrolling captures.
/// </summary>
public sealed class CaptureHistoryService
{
    private const int MaxItems = 12;
    private readonly LinkedList<CaptureHistoryItem> _items = new();
    private readonly object _sync = new();

    public event Action? HistoryChanged;

    public void Add(Bitmap bitmap, string sourceLabel, string? savedFilePath = null)
    {
        byte[] pngBytes;
        using (var ms = new MemoryStream())
        {
            bitmap.Save(ms, ImageFormat.Png);
            pngBytes = ms.ToArray();
        }

        BitmapSource? thumb = CreateThumbnail(bitmap, maxW: 120, maxH: 90);

        var item = new CaptureHistoryItem(
            Guid.NewGuid(),
            DateTime.Now,
            bitmap.Width,
            bitmap.Height,
            sourceLabel,
            savedFilePath,
            pngBytes,
            thumb);

        lock (_sync)
        {
            _items.AddFirst(item);
            while (_items.Count > MaxItems)
            {
                _items.RemoveLast();
            }
        }

        HistoryChanged?.Invoke();
    }

    private static BitmapSource? CreateThumbnail(Bitmap src, int maxW, int maxH)
    {
        try
        {
            // For very tall scrolling screenshots, sample top portion so the thumbnail remains legible
            int srcW = src.Width;
            int srcH = Math.Min(src.Height, src.Width * 2);
            double scale = Math.Min(1.0, Math.Min((double)maxW / srcW, (double)maxH / srcH));
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            using var thumbBmp = new Bitmap(dstW, dstH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(thumbBmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, new Rectangle(0, 0, dstW, dstH), new Rectangle(0, 0, srcW, srcH), GraphicsUnit.Pixel);
            }
            return ScreenCaptureService.ToBitmapSource(thumbBmp);
        }
        catch
        {
            return null;
        }
    }

    public List<CaptureHistoryItem> GetItems()
    {
        lock (_sync)
        {
            return _items.ToList();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
        }
        HistoryChanged?.Invoke();
    }

    public static Bitmap DecodeBitmap(CaptureHistoryItem item)
    {
        using var ms = new MemoryStream(item.PngBytes);
        using var raw = Image.FromStream(ms);
        var copy = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(copy);
        g.DrawImageUnscaled(raw, 0, 0);
        return copy;
    }
}
