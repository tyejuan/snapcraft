using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnapCraft.Services;

public enum StitchFeedResult
{
    Initialized,
    Unchanged,
    Stitched,
    ScrollTooFastOrUnmatched,
    MaxHeightReached
}

public sealed class LongScreenshotStitcher
{
    private const int MaxTotalHeight = 30000;
    private const int SampleCols = 72;

    private readonly int _width;
    private readonly int _frameHeight;
    private readonly int _stride;

    private readonly object _sync = new();
    private readonly List<byte[]> _stitchedRows = [];
    private byte[]? _lastFramePixels;
    private byte[]? _lastRowSamples; // _frameHeight * SampleCols * 3 (RGB)
    private int _activeStickyBottom;

    public int Width => _width;
    public int CurrentHeight { get { lock (_sync) return _stitchedRows.Count; } }
    public int StitchedFrameCount { get; private set; }
    public int LastDeltaY { get; private set; }

    public LongScreenshotStitcher(int width, int frameHeight)
    {
        _width = width;
        _frameHeight = frameHeight;
        _stride = width * 4;
    }

    public void Reset()
    {
        lock (_sync)
        {
            _stitchedRows.Clear();
            _lastFramePixels = null;
            _lastRowSamples = null;
            _activeStickyBottom = 0;
            StitchedFrameCount = 0;
            LastDeltaY = 0;
        }
    }

    public StitchFeedResult FeedFrame(Bitmap frame)
    {
        if (frame.Width != _width || frame.Height != _frameHeight)
            throw new ArgumentException("Frame size does not match stitcher dimensions.");

        byte[] currPixels = ExtractBgraBytes(frame);
        byte[] currSamples = ExtractRowSamples(currPixels);

        lock (_sync)
        {
            return FeedExtractedFrameLocked(currPixels, currSamples);
        }
    }

    private StitchFeedResult FeedExtractedFrameLocked(byte[] currPixels, byte[] currSamples)
    {

        if (_lastFramePixels is null || _lastRowSamples is null)
        {
            _lastFramePixels = currPixels;
            _lastRowSamples = currSamples;
            for (int y = 0; y < _frameHeight; y++)
            {
                byte[] row = new byte[_stride];
                Buffer.BlockCopy(currPixels, y * _stride, row, 0, _stride);
                _stitchedRows.Add(row);
            }
            StitchedFrameCount = 1;
            LastDeltaY = 0;
            return StitchFeedResult.Initialized;
        }

        if (_stitchedRows.Count >= MaxTotalHeight)
        {
            return StitchFeedResult.MaxHeightReached;
        }

        // 1. Quick unchanged frame check
        double overallMad = ComputeFrameMad(_lastRowSamples, currSamples, 0, _frameHeight);
        if (overallMad < 0.85)
        {
            return StitchFeedResult.Unchanged;
        }

        // 2. Detect static sticky header / footer inside capture region
        int stickyTop = DetectStickyTop(_lastRowSamples, currSamples);
        int stickyBottom = DetectStickyBottom(_lastRowSamples, currSamples, stickyTop);

        int contentTop = stickyTop;
        int contentBottom = _frameHeight - stickyBottom;
        int contentHeight = contentBottom - contentTop;

        if (contentHeight < 40)
        {
            contentTop = 0;
            contentBottom = _frameHeight;
            contentHeight = _frameHeight;
            stickyTop = 0;
            stickyBottom = 0;
        }

        int minOverlap = Math.Max(20, Math.Min(80, contentHeight / 5));
        int maxShift = contentHeight - minOverlap;
        if (maxShift < 4)
        {
            return StitchFeedResult.ScrollTooFastOrUnmatched;
        }

        // 3. Coarse search over downward shift dy (prev[y + dy] == curr[y] for y in [contentTop, contentBottom - dy))
        int bestDy = -1;
        double bestScore = double.MaxValue;
        var topCandidates = new List<(int dy, double score)>(8);

        for (int dy = 3; dy <= maxShift; dy += 2)
        {
            double score = ComputeOverlapMad(_lastRowSamples, currSamples, contentTop, contentBottom, dy);
            if (score < bestScore)
            {
                bestScore = score;
                bestDy = dy;
            }
            if (score < 22.0)
            {
                topCandidates.Add((dy, score));
            }
        }

        if (bestDy < 0 || bestScore > 22.0)
        {
            // Maybe user scrolled slightly upward or jumped too far without overlap
            return StitchFeedResult.ScrollTooFastOrUnmatched;
        }

        // 4. Fine search around the best candidates using full pixel rows (excluding scrollbar)
        topCandidates.Sort((a, b) => a.score.CompareTo(b.score));
        int candidateLimit = Math.Min(6, topCandidates.Count);
        int refinedDy = bestDy;
        double refinedMad = double.MaxValue;

        var checkedShifts = new HashSet<int>();
        for (int i = 0; i < candidateLimit; i++)
        {
            int center = topCandidates[i].dy;
            for (int dy = Math.Max(2, center - 2); dy <= Math.Min(maxShift, center + 2); dy++)
            {
                if (!checkedShifts.Add(dy)) continue;
                double mad = ComputeFullOverlapMad(_lastFramePixels, currPixels, contentTop, contentBottom, dy);
                if (mad < refinedMad)
                {
                    refinedMad = mad;
                    refinedDy = dy;
                }
            }
        }

        // Reject noisy or mismatched shifts; also ensure the shift actually matches better than zero-shift
        double zeroShiftMad = ComputeFullOverlapMad(_lastFramePixels, currPixels, contentTop, contentBottom, 0);
        if (refinedMad > 13.5 || (refinedMad > 3.0 && refinedMad >= zeroShiftMad * 0.82))
        {
            return StitchFeedResult.ScrollTooFastOrUnmatched;
        }

        // 5. Append newly revealed rows cleanly (preserving sticky footer at the very bottom)
        int existingFooter = _activeStickyBottom > 0 ? _activeStickyBottom : stickyBottom;
        int rowsToRemove = Math.Min(existingFooter, Math.Max(0, _stitchedRows.Count - contentTop));
        if (rowsToRemove > 0)
        {
            _stitchedRows.RemoveRange(_stitchedRows.Count - rowsToRemove, rowsToRemove);
        }

        int newContentStart = contentBottom - refinedDy;
        int allowedAppend = Math.Max(0, MaxTotalHeight - _stitchedRows.Count);
        int appendCount = Math.Min(refinedDy, allowedAppend);

        for (int i = 0; i < appendCount; i++)
        {
            int srcY = newContentStart + i;
            byte[] row = new byte[_stride];
            Buffer.BlockCopy(currPixels, srcY * _stride, row, 0, _stride);
            _stitchedRows.Add(row);
        }

        // Re-append sticky footer if present
        int footerAppend = Math.Min(stickyBottom, Math.Max(0, MaxTotalHeight - _stitchedRows.Count));
        for (int i = 0; i < footerAppend; i++)
        {
            int srcY = contentBottom + i;
            byte[] row = new byte[_stride];
            Buffer.BlockCopy(currPixels, srcY * _stride, row, 0, _stride);
            _stitchedRows.Add(row);
        }

        _activeStickyBottom = footerAppend;
        _lastFramePixels = currPixels;
        _lastRowSamples = currSamples;
        StitchedFrameCount++;
        LastDeltaY = refinedDy;

        return StitchFeedResult.Stitched;
    }

    public Bitmap BuildFinalBitmap()
    {
        lock (_sync)
        {
            int height = Math.Max(1, _stitchedRows.Count);
            var bmp = new Bitmap(_width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            if (_stitchedRows.Count == 0) return bmp;

            var data = bmp.LockBits(new Rectangle(0, 0, _width, height), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                IntPtr dest = data.Scan0;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(_stitchedRows[y], 0, dest + y * data.Stride, _stride);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }
    }

    public BitmapSource? BuildPreviewBitmapSource(int maxPreviewWidth = 210)
    {
        lock (_sync)
        {
            int totalH = _stitchedRows.Count;
            if (totalH == 0) return null;

            double scale = Math.Min(1.0, (double)maxPreviewWidth / _width);
            int dstW = Math.Max(1, (int)Math.Round(_width * scale));
            int dstH = Math.Max(1, (int)Math.Round(totalH * scale));
            int dstStride = dstW * 4;
            byte[] pixels = new byte[dstH * dstStride];

            int[] srcXOffsets = new int[dstW];
            for (int x = 0; x < dstW; x++)
            {
                srcXOffsets[x] = Math.Min(_width - 1, (int)(x / scale)) * 4;
            }

            for (int y = 0; y < dstH; y++)
            {
                int srcY = Math.Min(totalH - 1, (int)(y / scale));
                byte[] srcRow = _stitchedRows[srcY];
                int dstRowOff = y * dstStride;
                for (int x = 0; x < dstW; x++)
                {
                    int sx = srcXOffsets[x];
                    int dx = dstRowOff + x * 4;
                    pixels[dx] = srcRow[sx];
                    pixels[dx + 1] = srcRow[sx + 1];
                    pixels[dx + 2] = srcRow[sx + 2];
                    pixels[dx + 3] = 255;
                }
            }

            var bs = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgra32, null, pixels, dstStride);
            bs.Freeze();
            return bs;
        }
    }

    private byte[] ExtractBgraBytes(Bitmap bmp)
    {
        byte[] buffer = new byte[_frameHeight * _stride];
        var data = bmp.LockBits(new Rectangle(0, 0, _width, _frameHeight), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            IntPtr src = data.Scan0;
            for (int y = 0; y < _frameHeight; y++)
            {
                Marshal.Copy(src + y * data.Stride, buffer, y * _stride, _stride);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return buffer;
    }

    private byte[] ExtractRowSamples(byte[] bgra)
    {
        // Exclude rightmost scrollbar margin (~24px or 10% of width) and 4px left border
        int leftMargin = Math.Min(6, _width / 16);
        int rightMargin = Math.Min(26, _width / 8);
        int usableWidth = Math.Max(1, _width - leftMargin - rightMargin);

        byte[] samples = new byte[_frameHeight * SampleCols * 3];
        int[] sampleX = new int[SampleCols];
        for (int c = 0; c < SampleCols; c++)
        {
            sampleX[c] = (leftMargin + (int)((long)c * usableWidth / SampleCols)) * 4;
        }

        int rowSampleStride = SampleCols * 3;
        for (int y = 0; y < _frameHeight; y++)
        {
            int srcRowOffset = y * _stride;
            int dstRowOffset = y * rowSampleStride;
            for (int c = 0; c < SampleCols; c++)
            {
                int px = srcRowOffset + sampleX[c];
                int dst = dstRowOffset + c * 3;
                samples[dst] = bgra[px];
                samples[dst + 1] = bgra[px + 1];
                samples[dst + 2] = bgra[px + 2];
            }
        }

        return samples;
    }

    private static double ComputeRowSampleMad(byte[] a, byte[] b, int rowA, int rowB)
    {
        const int rowLen = SampleCols * 3;
        int offA = rowA * rowLen;
        int offB = rowB * rowLen;
        long sum = 0;
        for (int i = 0; i < rowLen; i++)
        {
            int diff = a[offA + i] - b[offB + i];
            sum += diff < 0 ? -diff : diff;
        }
        return (double)sum / rowLen;
    }

    private static double ComputeFrameMad(byte[] a, byte[] b, int startY, int endY)
    {
        double total = 0;
        int count = 0;
        for (int y = startY; y < endY; y += 2)
        {
            total += ComputeRowSampleMad(a, b, y, y);
            count++;
        }
        return count > 0 ? total / count : 0;
    }

    private int DetectStickyTop(byte[] prevSamples, byte[] currSamples)
    {
        int maxSticky = _frameHeight / 3;
        int y = 0;
        while (y < maxSticky && ComputeRowSampleMad(prevSamples, currSamples, y, y) < 1.5)
        {
            y++;
        }
        // Only treat as sticky header if at least 12px tall AND contains actual UI detail (not flat blank margin)
        if (y < 12 || !HasRegionVisualDetail(currSamples, 0, y))
            return 0;
        return y;
    }

    private int DetectStickyBottom(byte[] prevSamples, byte[] currSamples, int stickyTop)
    {
        int maxSticky = (_frameHeight - stickyTop) / 3;
        int count = 0;
        while (count < maxSticky && ComputeRowSampleMad(prevSamples, currSamples, _frameHeight - 1 - count, _frameHeight - 1 - count) < 1.5)
        {
            count++;
        }
        if (count < 12 || !HasRegionVisualDetail(currSamples, _frameHeight - count, _frameHeight))
            return 0;
        return count;
    }

    private static bool HasRegionVisualDetail(byte[] samples, int startRow, int endRow)
    {
        const int rowLen = SampleCols * 3;
        int detailedRows = 0;

        for (int y = startRow; y < endRow; y += 2)
        {
            int off = y * rowLen;
            int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
            for (int c = 0; c < SampleCols; c++)
            {
                int p = off + c * 3;
                byte b = samples[p];
                byte g = samples[p + 1];
                byte r = samples[p + 2];
                if (b < minB) minB = b; if (b > maxB) maxB = b;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (r < minR) minR = r; if (r > maxR) maxR = r;
            }
            int spread = Math.Max(maxR - minR, Math.Max(maxG - minG, maxB - minB));
            if (spread >= 14)
            {
                detailedRows++;
                if (detailedRows >= 2) return true;
            }
        }

        // Also check vertical contrast (e.g. a solid colored header bar with a horizontal separator border)
        if (endRow - startRow >= 4)
        {
            double firstToLastDiff = ComputeRowSampleMad(samples, samples, startRow + 1, endRow - 2);
            if (firstToLastDiff >= 10.0) return true;
        }

        return false;
    }

    private static double ComputeOverlapMad(byte[] prevSamples, byte[] currSamples, int contentTop, int contentBottom, int dy)
    {
        int overlap = contentBottom - contentTop - dy;
        if (overlap <= 0) return double.MaxValue;

        int step = overlap > 120 ? 3 : 2;
        double sum = 0;
        int count = 0;
        for (int y = contentTop; y < contentBottom - dy; y += step)
        {
            sum += ComputeRowSampleMad(prevSamples, currSamples, y + dy, y);
            count++;
        }
        return count > 0 ? sum / count : double.MaxValue;
    }

    private double ComputeFullOverlapMad(byte[] prevBgra, byte[] currBgra, int contentTop, int contentBottom, int dy)
    {
        int overlap = contentBottom - contentTop - dy;
        if (overlap <= 0) return double.MaxValue;

        int leftMargin = Math.Min(6, _width / 16);
        int rightMargin = Math.Min(26, _width / 8);
        int xEnd = Math.Max(leftMargin + 1, _width - rightMargin);
        int xStep = Math.Max(2, (xEnd - leftMargin) / 160);
        int yStep = overlap > 180 ? 3 : 2;

        long sum = 0;
        long count = 0;

        for (int y = contentTop; y < contentBottom - dy; y += yStep)
        {
            int offPrev = (y + dy) * _stride;
            int offCurr = y * _stride;
            for (int x = leftMargin; x < xEnd; x += xStep)
            {
                int px = x * 4;
                int db = prevBgra[offPrev + px] - currBgra[offCurr + px];
                int dg = prevBgra[offPrev + px + 1] - currBgra[offCurr + px + 1];
                int dr = prevBgra[offPrev + px + 2] - currBgra[offCurr + px + 2];
                sum += (db < 0 ? -db : db) + (dg < 0 ? -dg : dg) + (dr < 0 ? -dr : dr);
                count += 3;
            }
        }

        return count > 0 ? (double)sum / count : double.MaxValue;
    }
}
