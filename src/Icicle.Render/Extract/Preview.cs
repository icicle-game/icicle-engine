using System.Buffers.Binary;
using System.IO.Compression;

namespace Icicle.Render.Extract;

/// <summary>Raw RGBA8 pixel buffer (top-down row order).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Pixels);

/// <summary>Pure C# RGBA8 PNG encoder and image downscale/hash helpers (zero third-party dependencies).</summary>
public static class PngEncoder
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1u) != 0u ? 0xedb88320u ^ (c >>> 1) : c >>> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var c = 0xffffffffu;
        for (var i = 0; i < type.Length; i++) c = CrcTable[(c ^ type[i]) & 0xffu] ^ (c >>> 8);
        for (var i = 0; i < data.Length; i++) c = CrcTable[(c ^ data[i]) & 0xffu] ^ (c >>> 8);
        return c ^ 0xffffffffu;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        output.Write(lenBuf);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, Crc32(type, data));
        output.Write(lenBuf);
    }

    /// <summary>Encodes an RGBA8 image into a valid PNG byte stream (8-bit RGBA, color type 6).</summary>
    public static byte[] Encode(RgbaImage image)
    {
        var rowBytes = image.Width * 4;
        var raw = new byte[(rowBytes + 1) * image.Height];
        for (var y = 0; y < image.Height; y++)
        {
            raw[y * (rowBytes + 1)] = 0; // filter None
            image.Pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(raw.AsSpan(y * (rowBytes + 1) + 1));
        }

        byte[] compressed;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(raw);
            compressed = zms.ToArray();
        }

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)image.Height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // RGBA
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filter
        ihdr[12] = 0; // no interlace

        using var ms = new MemoryStream(Signature.Length + 25 + compressed.Length + 24);
        ms.Write(Signature);
        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IDAT"u8, compressed);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    /// <summary>Converts premultiplied RGBA8 pixels to straight alpha in a new buffer.</summary>
    public static byte[] StraightAlpha(ReadOnlySpan<byte> premul)
    {
        var outBytes = premul.ToArray();
        for (var i = 0; i < outBytes.Length; i += 4)
        {
            var a = outBytes[i + 3];
            if (a is 0 or 255) continue;
            var inv = 255f / a;
            outBytes[i] = (byte)Math.Min(255, (int)MathF.Round(outBytes[i] * inv));
            outBytes[i + 1] = (byte)Math.Min(255, (int)MathF.Round(outBytes[i + 1] * inv));
            outBytes[i + 2] = (byte)Math.Min(255, (int)MathF.Round(outBytes[i + 2] * inv));
        }
        return outBytes;
    }

    /// <summary>Resizes an RGBA8 image via bilinear sampling.</summary>
    public static RgbaImage Resize(RgbaImage src, int width, int height)
    {
        if (src.Width == width && src.Height == height) return src;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var dst = new byte[width * height * 4];
        var scaleX = (float)src.Width / width;
        var scaleY = (float)src.Height / height;
        for (var y = 0; y < height; y++)
        {
            var sy = (y + 0.5f) * scaleY - 0.5f;
            var y0 = Math.Clamp((int)MathF.Floor(sy), 0, src.Height - 1);
            var y1 = Math.Clamp(y0 + 1, 0, src.Height - 1);
            var fy = Math.Clamp(sy - y0, 0f, 1f);
            for (var x = 0; x < width; x++)
            {
                var sx = (x + 0.5f) * scaleX - 0.5f;
                var x0 = Math.Clamp((int)MathF.Floor(sx), 0, src.Width - 1);
                var x1 = Math.Clamp(x0 + 1, 0, src.Width - 1);
                var fx = Math.Clamp(sx - x0, 0f, 1f);
                var i00 = (y0 * src.Width + x0) * 4;
                var i10 = (y0 * src.Width + x1) * 4;
                var i01 = (y1 * src.Width + x0) * 4;
                var i11 = (y1 * src.Width + x1) * 4;
                var o = (y * width + x) * 4;
                for (var c = 0; c < 4; c++)
                {
                    var top = src.Pixels[i00 + c] + (src.Pixels[i10 + c] - src.Pixels[i00 + c]) * fx;
                    var bot = src.Pixels[i01 + c] + (src.Pixels[i11 + c] - src.Pixels[i01 + c]) * fx;
                    dst[o + c] = (byte)Math.Clamp((int)MathF.Round(top + (bot - top) * fy), 0, 255);
                }
            }
        }
        return new RgbaImage(width, height, dst);
    }

    /// <summary>Shrinks an image proportionally so its longest edge is at most <paramref name="maxEdge"/>.</summary>
    public static RgbaImage Shrink(RgbaImage src, int maxEdge)
    {
        var edge = Math.Max(src.Width, src.Height);
        if (edge <= maxEdge || maxEdge <= 0) return src;
        var scale = (float)maxEdge / edge;
        return Resize(src, Math.Max(1, (int)MathF.Round(src.Width * scale)), Math.Max(1, (int)MathF.Round(src.Height * scale)));
    }

    /// <summary>Computes a 64-bit FNV-1a lowercase hex digest.</summary>
    public static string Fnv1aHex(ReadOnlySpan<byte> data)
    {
        ulong hash = 0xcbf29ce484222325UL;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 0x100000001b3UL;
        }
        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }
}
