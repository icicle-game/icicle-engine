using System.Globalization;
using System.Text;

namespace Icicle.Importers;

/// <summary>Decoded linear HDR RGB image (<c>Width * Height * 3</c> finite non-negative floats).</summary>
public sealed record DecodedHdrImage(int Width, int Height, float[] Rgb);

/// <summary>
/// Pure managed Radiance HDR (<c>.hdr</c>/<c>.pic</c>) decoder supporting RGBE and XYZE formats,
/// adaptive RLE, legacy RLE, uncompressed scanlines, and cumulative <c>EXPOSURE</c> scaling.
/// </summary>
public static class HdrCodec
{
    private const int MaxDimension = 16384;
    private const long MaxPixels = 64L * 1024L * 1024L;
    private const int MaxHeaderBytes = 65536;
    private const float MaxRadiance = 65504f;

    public static bool IsHdr(ReadOnlySpan<byte> bytes) =>
        StartsWithAscii(bytes, "#?RADIANCE") || StartsWithAscii(bytes, "#?RGBE");

    public static DecodedHdrImage Decode(ReadOnlySpan<byte> bytes)
    {
        if (!IsHdr(bytes))
            throw new InvalidDataException("Invalid Radiance HDR signature; expected #?RADIANCE or #?RGBE.");

        var pos = 0;
        var firstLine = ReadHeaderLine(bytes, ref pos);
        if (!firstLine.StartsWith("#?RADIANCE", StringComparison.Ordinal) &&
            !firstLine.StartsWith("#?RGBE", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Invalid Radiance HDR header magic.");
        }

        bool? isXyze = null;
        double exposure = 1.0;
        double corrR = 1.0, corrG = 1.0, corrB = 1.0;
        var foundBlank = false;

        while (pos < bytes.Length && pos < MaxHeaderBytes)
        {
            var line = ReadHeaderLine(bytes, ref pos);
            if (line.Length == 0)
            {
                foundBlank = true;
                break;
            }
            if (line[0] == '#') continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line.AsSpan(0, eq).Trim();
            var val = line.AsSpan(eq + 1).Trim();

            if (key.Equals("FORMAT", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("32-bit_rle_rgbe", StringComparison.OrdinalIgnoreCase))
                    isXyze = false;
                else if (val.Equals("32-bit_rle_xyze", StringComparison.OrdinalIgnoreCase))
                    isXyze = true;
                else
                    throw new InvalidDataException($"Unsupported Radiance HDR format \"{val.ToString()}\".");
            }
            else if (key.Equals("EXPOSURE", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var ex) ||
                    !double.IsFinite(ex) || ex <= 0.0)
                {
                    throw new InvalidDataException($"Invalid Radiance HDR EXPOSURE value \"{val.ToString()}\".");
                }
                exposure *= ex;
            }
            else if (key.Equals("COLORCORR", StringComparison.OrdinalIgnoreCase))
            {
                var parts = val.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var cr) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cg) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cb) &&
                    double.IsFinite(cr) && double.IsFinite(cg) && double.IsFinite(cb) &&
                    cr > 0.0 && cg > 0.0 && cb > 0.0)
                {
                    corrR *= cr;
                    corrG *= cg;
                    corrB *= cb;
                }
            }
        }

        if (!foundBlank)
            throw new InvalidDataException("Radiance HDR header is missing terminating blank line.");
        if (isXyze is null)
            throw new InvalidDataException("Radiance HDR header is missing a valid FORMAT declaration.");

        var resLine = ReadHeaderLine(bytes, ref pos);
        var (width, height, flipY, flipX) = ParseResolution(resLine);

        // Minimum possible encoded bytes per scanline across uncompressed, adaptive RLE, and legacy RLE.
        long minScanlineBytes = width == 1 ? 4L : (width <= 256 ? 8L : 12L);
        if ((long)height * minScanlineBytes > bytes.Length - pos)
            throw new InvalidDataException("Radiance HDR payload is truncated before declared scanline data.");

        // Decode scanline 0 before allocating the full image buffer so junk headers fail without huge allocations.
        var scanline = new byte[checked(width * 4)];
        DecodeScanline(bytes, ref pos, width, scanline);
        if ((long)(height - 1) * minScanlineBytes > bytes.Length - pos)
            throw new InvalidDataException("Radiance HDR payload is truncated before declared scanline data.");

        var rgb = new float[checked(width * height * 3)];
        var scaleR = (float)(1.0 / (exposure * corrR));
        var scaleG = (float)(1.0 / (exposure * corrG));
        var scaleB = (float)(1.0 / (exposure * corrB));
        var xyze = isXyze.Value;

        for (var y = 0; y < height; y++)
        {
            if (y > 0)
                DecodeScanline(bytes, ref pos, width, scanline);
            var dstY = flipY ? (height - 1 - y) : y;
            var rowBase = dstY * width;

            for (var x = 0; x < width; x++)
            {
                var s = x * 4;
                var r8 = scanline[s];
                var g8 = scanline[s + 1];
                var b8 = scanline[s + 2];
                var e8 = scanline[s + 3];

                float r = 0f, g = 0f, b = 0f;
                if (e8 != 0)
                {
                    var f = MathF.ScaleB(1f, e8 - 136);
                    var c0 = r8 * f * scaleR;
                    var c1 = g8 * f * scaleG;
                    var c2 = b8 * f * scaleB;
                    if (xyze)
                    {
                        r = 3.2404542f * c0 - 1.5371385f * c1 - 0.4985314f * c2;
                        g = -0.9692660f * c0 + 1.8760108f * c1 + 0.0415560f * c2;
                        b = 0.0556434f * c0 - 0.2040259f * c1 + 1.0572252f * c2;
                    }
                    else
                    {
                        r = c0;
                        g = c1;
                        b = c2;
                    }
                }

                var dstX = flipX ? (width - 1 - x) : x;
                var o = (rowBase + dstX) * 3;
                rgb[o] = Sanitize(r);
                rgb[o + 1] = Sanitize(g);
                rgb[o + 2] = Sanitize(b);
            }
        }

        return new DecodedHdrImage(width, height, rgb);
    }

    private static void DecodeScanline(ReadOnlySpan<byte> bytes, ref int pos, int width, byte[] dst)
    {
        if (pos + 4 > bytes.Length)
            throw new InvalidDataException("Radiance HDR payload is truncated mid-scanline.");

        byte b0 = bytes[pos], b1 = bytes[pos + 1], b2 = bytes[pos + 2], b3 = bytes[pos + 3];
        if (width is >= 8 and <= 32767 && b0 == 2 && b1 == 2 && (b2 & 0x80) == 0 && ((b2 << 8) | b3) == width)
        {
            pos += 4;
            for (var c = 0; c < 4; c++)
            {
                var x = 0;
                while (x < width)
                {
                    if (pos >= bytes.Length)
                        throw new InvalidDataException("Radiance HDR adaptive RLE stream is truncated.");
                    var code = bytes[pos++];
                    if (code == 0)
                        throw new InvalidDataException("Radiance HDR adaptive RLE encountered invalid zero run length.");
                    if (code > 128)
                    {
                        var count = code - 128;
                        if (x + count > width || pos >= bytes.Length)
                            throw new InvalidDataException("Radiance HDR adaptive RLE run overruns scanline or file.");
                        var val = bytes[pos++];
                        for (var k = 0; k < count; k++)
                            dst[(x++) * 4 + c] = val;
                    }
                    else
                    {
                        int count = code;
                        if (x + count > width || pos + count > bytes.Length)
                            throw new InvalidDataException("Radiance HDR adaptive RLE literal overruns scanline or file.");
                        for (var k = 0; k < count; k++)
                            dst[(x++) * 4 + c] = bytes[pos++];
                    }
                }
            }
            return;
        }

        // Uncompressed or legacy RLE scanline.
        var px = 0;
        var rshift = 0;
        while (px < width)
        {
            if (pos + 4 > bytes.Length)
                throw new InvalidDataException("Radiance HDR scanline is truncated.");
            byte r = bytes[pos++], g = bytes[pos++], b = bytes[pos++], e = bytes[pos++];
            if (r == 1 && g == 1 && b == 1)
            {
                if (px == 0 || rshift > 16 || (rshift == 16 && e == 0))
                    throw new InvalidDataException("Radiance HDR legacy RLE marker is invalid.");
                long count = (long)e << rshift;
                if (count < 0 || px + count > width)
                    throw new InvalidDataException("Radiance HDR legacy RLE run overruns scanline.");
                var prev = (px - 1) * 4;
                byte pr = dst[prev], pg = dst[prev + 1], pb = dst[prev + 2], pe = dst[prev + 3];
                for (long k = 0; k < count; k++)
                {
                    var o = (px++) * 4;
                    dst[o] = pr; dst[o + 1] = pg; dst[o + 2] = pb; dst[o + 3] = pe;
                }
                rshift += 8;
            }
            else
            {
                var o = (px++) * 4;
                dst[o] = r; dst[o + 1] = g; dst[o + 2] = b; dst[o + 3] = e;
                rshift = 0;
            }
        }
    }

    private static (int Width, int Height, bool FlipY, bool FlipX) ParseResolution(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4)
            throw new InvalidDataException($"Invalid Radiance HDR resolution string \"{line}\".");

        var flipY = parts[0] switch
        {
            "-Y" => false,
            "+Y" => true,
            _ => throw new InvalidDataException($"Unsupported Radiance HDR Y orientation \"{parts[0]}\"."),
        };
        var flipX = parts[2] switch
        {
            "+X" => false,
            "-X" => true,
            _ => throw new InvalidDataException($"Unsupported Radiance HDR X orientation \"{parts[2]}\"."),
        };
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ||
            width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension ||
            (long)width * height > MaxPixels)
        {
            throw new InvalidDataException($"Invalid Radiance HDR image dimensions in \"{line}\".");
        }
        return (width, height, flipY, flipX);
    }

    private static string ReadHeaderLine(ReadOnlySpan<byte> bytes, ref int pos)
    {
        var start = pos;
        while (pos < bytes.Length && bytes[pos] != (byte)'\n')
        {
            if (pos - start > MaxHeaderBytes)
                throw new InvalidDataException("Radiance HDR header line exceeds safety limit.");
            pos++;
        }
        if (pos >= bytes.Length)
            throw new InvalidDataException("Radiance HDR header is truncated before newline.");
        var end = pos;
        if (end > start && bytes[end - 1] == (byte)'\r') end--;
        pos++; // consume '\n'
        return Encoding.ASCII.GetString(bytes.Slice(start, end - start));
    }

    private static bool StartsWithAscii(ReadOnlySpan<byte> bytes, string prefix)
    {
        if (bytes.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
        {
            if (bytes[i] != (byte)prefix[i]) return false;
        }
        return true;
    }

    private static float Sanitize(float v) =>
        float.IsFinite(v) ? Math.Clamp(v, 0f, MaxRadiance) : 0f;
}
