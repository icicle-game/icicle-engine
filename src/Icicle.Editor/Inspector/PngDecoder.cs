using System.Buffers.Binary;
using System.IO.Compression;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

/// <summary>Parsed PNG <c>IHDR</c> metadata.</summary>
public readonly record struct PngInfo(int Width, int Height, byte BitDepth, byte ColorType, byte Interlace)
{
    public int Channels => ColorType switch
    {
        0 => 1,
        2 => 3,
        3 => 1,
        4 => 2,
        6 => 4,
        _ => 0,
    };
}

/// <summary>Minimal zero-dependency PNG header reader and 8-bit RGBA decoder for thumbnails and previews.</summary>
public static class PngDecoder
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private const int MaxDimension = 16384;

    /// <summary>Parses the <c>IHDR</c> chunk from PNG bytes, returning <see langword="false"/> if malformed.</summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> bytes, out PngInfo info)
    {
        info = default;
        if (bytes.Length < 33 || !bytes[..8].SequenceEqual(Signature))
            return false;
        var chunkLen = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
        if (chunkLen < 13 || bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R')
            return false;
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            return false;
        info = new PngInfo(width, height, bytes[24], bytes[25], bytes[28]);
        return true;
    }

    /// <summary>Decodes an inline base64 8-bit RGBA non-interlaced PNG returned by <c>render.thumbnail</c>.</summary>
    public static RgbaImage DecodeRgba(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        return DecodeRgba(Convert.FromBase64String(base64));
    }

    /// <summary>Decodes an 8-bit RGBA non-interlaced PNG image into straight RGBA pixel bytes.</summary>
    public static RgbaImage DecodeRgba(ReadOnlySpan<byte> bytes)
    {
        if (!TryReadInfo(bytes, out var info))
            throw new InvalidDataException("Invalid PNG header.");
        if (info.ColorType != 6 || info.BitDepth != 8)
            throw new InvalidDataException("Only 8-bit RGBA PNGs are read.");
        if (info.Interlace != 0)
            throw new InvalidDataException("Interlaced PNGs are not supported.");

        using var compressed = new MemoryStream();
        var offset = 8;
        var sawEnd = false;
        while (offset + 12 <= bytes.Length)
        {
            var len = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            var type = bytes.Slice(offset + 4, 4);
            offset += 8;
            if (len > (uint)(bytes.Length - offset - 4))
                throw new InvalidDataException("Truncated PNG chunk.");
            var intLen = (int)len;
            if (type[0] == 'I' && type[1] == 'D' && type[2] == 'A' && type[3] == 'T')
            {
                compressed.Write(bytes.Slice(offset, intLen));
            }
            else if (type[0] == 'I' && type[1] == 'E' && type[2] == 'N' && type[3] == 'D')
            {
                sawEnd = true;
                break;
            }
            offset += intLen + 4;
        }
        if (!sawEnd || compressed.Length == 0)
            throw new InvalidDataException("Incomplete PNG image data.");

        const int bpp = 4;
        var stride = checked(info.Width * bpp);
        var rawLen = checked((stride + 1) * info.Height);
        var raw = new byte[rawLen];
        compressed.Position = 0;
        using (var zlib = new ZLibStream(compressed, CompressionMode.Decompress))
        {
            zlib.ReadExactly(raw);
        }

        var pixels = new byte[checked(stride * info.Height)];
        for (var y = 0; y < info.Height; y++)
        {
            var srcRow = y * (stride + 1);
            var filter = raw[srcRow];
            var dstRow = y * stride;
            var prevRow = (y - 1) * stride;
            for (var x = 0; x < stride; x++)
            {
                var sample = raw[srcRow + 1 + x];
                var left = x >= bpp ? pixels[dstRow + x - bpp] : 0;
                var up = y > 0 ? pixels[prevRow + x] : 0;
                var upLeft = x >= bpp && y > 0 ? pixels[prevRow + x - bpp] : 0;
                pixels[dstRow + x] = filter switch
                {
                    0 => sample,
                    1 => unchecked((byte)(sample + left)),
                    2 => unchecked((byte)(sample + up)),
                    3 => unchecked((byte)(sample + ((left + up) >> 1))),
                    4 => unchecked((byte)(sample + Paeth(left, up, upLeft))),
                    _ => throw new InvalidDataException($"Unsupported PNG scanline filter {filter}."),
                };
            }
        }
        return new RgbaImage(info.Width, info.Height, pixels);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
