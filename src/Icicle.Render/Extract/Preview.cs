using System.IO.Compression;
using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>Raw RGBA8 pixel buffer (top-down row order).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Pixels);

/// <summary>RGBA8 PNG encoding (via <see cref="PngCodec"/>) and image downscale/hash helpers.</summary>
public static class PngEncoder
{
    /// <summary>Encodes an RGBA8 image into a valid PNG byte stream (8-bit RGBA, color type 6) without copying the full pixel buffer.</summary>
    public static byte[] Encode(RgbaImage image) =>
        PngCodec.EncodeRgba8(image.Width, image.Height, image.Pixels, CompressionLevel.Fastest);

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
