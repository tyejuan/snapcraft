using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace SnapCraft.Services;

public sealed record CaptureHistoryItem(
    Guid Id,
    DateTime CapturedAt,
    int Width,
    int Height,
    string SourceLabel,
    string? SavedFilePath,
    byte[] PngBytes)
{
    public string DisplayTitle =>
        $"{CapturedAt:HH:mm:ss}  {SourceLabel} ({Width}×{Height})";
}

/// <summary>
/// Keeps recent screenshots as compact in-memory PNG byte arrays (zero lingering GDI handles).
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

        var item = new CaptureHistoryItem(
            Guid.NewGuid(),
            DateTime.Now,
            bitmap.Width,
            bitmap.Height,
            sourceLabel,
            savedFilePath,
            pngBytes);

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
