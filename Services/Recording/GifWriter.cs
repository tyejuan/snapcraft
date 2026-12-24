using System.IO;

namespace SnapCraft.Services.Recording;

/// <summary>
/// Lightweight, zero-dependency animated GIF89a encoder with fast 6x7x6 + grayscale global palette
/// and LZW compression.
/// </summary>
public sealed class GifWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _srcWidth;
    private readonly int _srcHeight;
    private readonly int _dstWidth;
    private readonly int _dstHeight;
    private readonly byte[] _indexBuffer;
    private readonly byte[] _palette = new byte[256 * 3];
    private bool _disposed;

    public int OutputWidth => _dstWidth;
    public int OutputHeight => _dstHeight;

    public GifWriter(string outputPath, int width, int height, int maxWidth = 960)
    {
        _srcWidth = width;
        _srcHeight = height;

        double scale = width > maxWidth ? (double)maxWidth / width : 1.0;
        _dstWidth = Math.Max(2, (int)Math.Round(width * scale));
        _dstHeight = Math.Max(2, (int)Math.Round(height * scale));
        _indexBuffer = new byte[_dstWidth * _dstHeight];

        BuildGlobalPalette();

        _stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
        WriteHeader();
    }

    private void BuildGlobalPalette()
    {
        // Indices 0..251: 6 (R) x 7 (G) x 6 (B) = 252 color cube
        int idx = 0;
        for (int r = 0; r < 6; r++)
        {
            byte rv = (byte)(r * 51);
            for (int g = 0; g < 7; g++)
            {
                byte gv = (byte)Math.Round(g * 255.0 / 6.0);
                for (int b = 0; b < 6; b++)
                {
                    byte bv = (byte)(b * 51);
                    _palette[idx++] = rv;
                    _palette[idx++] = gv;
                    _palette[idx++] = bv;
                }
            }
        }
        // Indices 252..255: extra mid-tones
        byte[] extras = [32, 96, 160, 224];
        foreach (byte v in extras)
        {
            _palette[idx++] = v;
            _palette[idx++] = v;
            _palette[idx++] = v;
        }
    }

    private void WriteHeader()
    {
        // Header: GIF89a
        _stream.Write("GIF89a"u8);

        // Logical Screen Descriptor
        WriteUInt16((ushort)_dstWidth);
        WriteUInt16((ushort)_dstHeight);
        _stream.WriteByte(0xF7); // Global color table flag (1), color res (7), sort (0), size (7 => 256 colors)
        _stream.WriteByte(0);    // Background color index
        _stream.WriteByte(0);    // Pixel aspect ratio

        // Global Color Table (256 * 3 bytes)
        _stream.Write(_palette, 0, _palette.Length);

        // NETSCAPE2.0 Application Extension (infinite loop)
        _stream.Write(new byte[]
        {
            0x21, 0xFF, 0x0B,
            (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E',
            (byte)'2', (byte)'.', (byte)'0',
            0x03, 0x01, 0x00, 0x00, 0x00
        });
    }

    /// <summary>
    /// Appends a top-down 32bpp BGRA frame to the GIF stream.
    /// </summary>
    public void WriteFrame(byte[] bgraTopDown, int delayCentiseconds)
    {
        if (_disposed) return;

        int srcStride = _srcWidth * 4;
        double sx = (double)_srcWidth / _dstWidth;
        double sy = (double)_srcHeight / _dstHeight;

        for (int y = 0; y < _dstHeight; y++)
        {
            int srcY = Math.Min(_srcHeight - 1, (int)(y * sy));
            int rowOff = srcY * srcStride;
            int dstRow = y * _dstWidth;
            for (int x = 0; x < _dstWidth; x++)
            {
                int srcX = Math.Min(_srcWidth - 1, (int)(x * sx));
                int p = rowOff + srcX * 4;
                int b = bgraTopDown[p];
                int g = bgraTopDown[p + 1];
                int r = bgraTopDown[p + 2];

                int ri = (r * 5 + 127) / 255;
                int gi = (g * 6 + 127) / 255;
                int bi = (b * 5 + 127) / 255;
                _indexBuffer[dstRow + x] = (byte)(ri * 42 + gi * 6 + bi);
            }
        }

        // Graphic Control Extension
        ushort delay = (ushort)Math.Clamp(delayCentiseconds, 2, 65535);
        _stream.WriteByte(0x21);
        _stream.WriteByte(0xF9);
        _stream.WriteByte(0x04);
        _stream.WriteByte(0x00); // No disposal, no transparency
        WriteUInt16(delay);
        _stream.WriteByte(0x00); // Transparent color index
        _stream.WriteByte(0x00); // Block terminator

        // Image Descriptor
        _stream.WriteByte(0x2C);
        WriteUInt16(0);
        WriteUInt16(0);
        WriteUInt16((ushort)_dstWidth);
        WriteUInt16((ushort)_dstHeight);
        _stream.WriteByte(0x00); // No local color table

        // LZW Image Data
        WriteLzw(_indexBuffer, 8);
    }

    private void WriteLzw(byte[] pixels, int minCodeSize)
    {
        _stream.WriteByte((byte)minCodeSize);

        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int maxCode = (1 << codeSize) - 1;

        // Fast open-addressed hash table for (prefix << 8 | suffix) -> code
        const int tableSize = 8192;
        int[] keys = new int[tableSize];
        short[] vals = new short[tableSize];
        Array.Fill(keys, -1);

        byte[] subBlock = new byte[255];
        int subPos = 0;
        int bitBuf = 0;
        int bitCount = 0;

        void EmitCode(int code)
        {
            bitBuf |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8)
            {
                subBlock[subPos++] = (byte)(bitBuf & 0xFF);
                bitBuf >>= 8;
                bitCount -= 8;
                if (subPos == 255)
                {
                    _stream.WriteByte(255);
                    _stream.Write(subBlock, 0, 255);
                    subPos = 0;
                }
            }
        }

        EmitCode(clearCode);

        int prefix = pixels[0];
        for (int i = 1; i < pixels.Length; i++)
        {
            int suffix = pixels[i];
            int key = (prefix << 8) | suffix;
            int slot = (int)((unchecked((uint)key * 2654435761u) >> 19) & (tableSize - 1));

            bool found = false;
            while (keys[slot] != -1)
            {
                if (keys[slot] == key)
                {
                    prefix = vals[slot];
                    found = true;
                    break;
                }
                slot = (slot + 1) & (tableSize - 1);
            }

            if (!found)
            {
                EmitCode(prefix);

                if (nextCode < 4096)
                {
                    keys[slot] = key;
                    vals[slot] = (short)nextCode++;
                    if (nextCode > maxCode + 1 && codeSize < 12)
                    {
                        codeSize++;
                        maxCode = (1 << codeSize) - 1;
                    }
                }
                else
                {
                    EmitCode(clearCode);
                    Array.Fill(keys, -1);
                    nextCode = eoiCode + 1;
                    codeSize = minCodeSize + 1;
                    maxCode = (1 << codeSize) - 1;
                }

                prefix = suffix;
            }
        }

        EmitCode(prefix);
        EmitCode(eoiCode);

        if (bitCount > 0)
        {
            subBlock[subPos++] = (byte)(bitBuf & 0xFF);
        }
        if (subPos > 0)
        {
            _stream.WriteByte((byte)subPos);
            _stream.Write(subBlock, 0, subPos);
        }
        _stream.WriteByte(0x00); // Block terminator
    }

    private void WriteUInt16(ushort v)
    {
        _stream.WriteByte((byte)(v & 0xFF));
        _stream.WriteByte((byte)((v >> 8) & 0xFF));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _stream.WriteByte(0x3B); // GIF Trailer
            _stream.Flush();
        }
        finally
        {
            _stream.Dispose();
        }
    }
}
