using System.Numerics;

namespace Icicle.Importers;

/// <summary>Resampling to power-of-two size tiers and linear-light 2x2 mipmap chain generation.</summary>
public static class MipmapGenerator
{
    private const int LinearSteps = 65535;

    private static readonly float[] SrgbToLinearTable = BuildSrgbToLinear();
    private static readonly byte[] LinearToSrgbTable = BuildLinearToSrgb();
    private static readonly float[] ByteToUnitTable = BuildByteToUnit();

    public static ReadOnlySpan<float> SrgbToLinearLut => SrgbToLinearTable;
    public static ReadOnlySpan<byte> LinearToSrgbLut => LinearToSrgbTable;

    internal static double JsRound(double v)
    {
        double down = Math.Floor(v);
        return v - down >= 0.5 ? down + 1.0 : down;
    }

    public static int ChooseSizeTier(int width, int height, int minSize = 256, int maxSize = 2048)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSize, minSize);

        int longest = Math.Max(width, height);
        int exp = Math.Clamp((int)JsRound(Math.Log2(longest)), 0, 30);
        return Math.Clamp(1 << exp, minSize, maxSize);
    }

    /// <summary>
    /// Resamples an RGBA8 image to <paramref name="targetSize"/> x <paramref name="targetSize"/> (power of two)
    /// and generates every 2x2 box-filtered mip level down to 1x1.
    /// </summary>
    public static byte[][] GenerateMipChain(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetSize,
        bool nearest = false,
        bool srgb = true)
    {
        ValidateInputs(rgba, width, height, targetSize, out int levelCount, out _);
        byte[][] levels = new byte[levelCount][];
        levels[0] = new byte[checked(targetSize * targetSize * 4)];

        float[] colorLut = srgb ? SrgbToLinearTable : ByteToUnitTable;
        float[] alphaLut = ByteToUnitTable;
        ResampleSquare(rgba, width, height, targetSize, nearest, srgb, colorLut, alphaLut, levels[0]);

        int half = targetSize >> 1;
        if (half == 0)
            return levels;

        float[] light = new float[checked(half * half * 4)];
        int levelIdx = 1;
        for (int s = half; s > 0; s >>= 1, levelIdx++)
        {
            byte[] dst = new byte[s * s * 4];
            levels[levelIdx] = dst;
            int rowStride = s * 8;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    int from = (y * 2 * (s * 2) + x * 2) * 4;
                    int below = from + rowStride;
                    float r, g, b, a;
                    if (s == half)
                    {
                        byte[] p = levels[0];
                        r = Avg4(colorLut[p[from]], colorLut[p[from + 4]], colorLut[p[below]], colorLut[p[below + 4]]);
                        g = Avg4(colorLut[p[from + 1]], colorLut[p[from + 5]], colorLut[p[below + 1]], colorLut[p[below + 5]]);
                        b = Avg4(colorLut[p[from + 2]], colorLut[p[from + 6]], colorLut[p[below + 2]], colorLut[p[below + 6]]);
                        a = Avg4(alphaLut[p[from + 3]], alphaLut[p[from + 7]], alphaLut[p[below + 3]], alphaLut[p[below + 7]]);
                    }
                    else
                    {
                        // Overwrites the previous level from behind.
                        r = Avg4(light[from], light[from + 4], light[below], light[below + 4]);
                        g = Avg4(light[from + 1], light[from + 5], light[below + 1], light[below + 5]);
                        b = Avg4(light[from + 2], light[from + 6], light[below + 2], light[below + 6]);
                        a = Avg4(light[from + 3], light[from + 7], light[below + 3], light[below + 7]);
                    }
                    int outAt = (y * s + x) * 4;
                    light[outAt] = r;
                    light[outAt + 1] = g;
                    light[outAt + 2] = b;
                    light[outAt + 3] = a;
                    WriteTexel(r, g, b, a, srgb, dst, outAt);
                }
            }
        }

        return levels;
    }

    /// <summary>Same as <see cref="GenerateMipChain"/> packed contiguously into one array.</summary>
    public static byte[] GeneratePackedMipChain(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetSize,
        bool nearest = false,
        bool srgb = true)
    {
        ValidateInputs(rgba, width, height, targetSize, out _, out long totalBytes);
        if (totalBytes > Array.MaxLength)
            throw new InvalidDataException("mip chain needs more memory than there is");

        byte[][] levels = GenerateMipChain(rgba, width, height, targetSize, nearest, srgb);
        byte[] packed = new byte[(int)totalBytes];
        int offset = 0;
        foreach (byte[] level in levels)
        {
            level.CopyTo(packed, offset);
            offset += level.Length;
        }
        return packed;
    }

    private static void ValidateInputs(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetSize,
        out int levelCount,
        out long totalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (targetSize <= 0 || !BitOperations.IsPow2((uint)targetSize))
            throw new ArgumentOutOfRangeException(nameof(targetSize), "Target size must be a positive power of two.");

        long expected = (long)width * height * 4L;
        if (rgba.Length != expected)
            throw new ArgumentException($"Expected {expected} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));

        levelCount = 0;
        totalBytes = 0;
        for (int s = targetSize; s > 0; s >>= 1)
        {
            long levelBytes = (long)s * s * 4L;
            if (levelBytes > Array.MaxLength)
                throw new InvalidDataException("mip level needs more memory than there is");
            totalBytes = checked(totalBytes + levelBytes);
            levelCount++;
        }
    }

    private static void ResampleSquare(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int size,
        bool nearest,
        bool srgb,
        float[] colorLut,
        float[] alphaLut,
        byte[] dst)
    {
        if (width == size && height == size)
        {
            rgba.CopyTo(dst);
            return;
        }

        if (nearest)
        {
            int[] cols = new int[size];
            for (int x = 0; x < size; x++)
                cols[x] = Math.Min((int)(uint)Math.Floor((x + 0.5) * width / size), width - 1) * 4;
            for (int y = 0; y < size; y++)
            {
                int srcRow = Math.Min((int)(uint)Math.Floor((y + 0.5) * height / size), height - 1) * width * 4;
                int dstRow = y * size * 4;
                for (int x = 0; x < size; x++)
                {
                    int s = srcRow + cols[x];
                    int d = dstRow + x * 4;
                    dst[d] = rgba[s];
                    dst[d + 1] = rgba[s + 1];
                    dst[d + 2] = rgba[s + 2];
                    dst[d + 3] = rgba[s + 3];
                }
            }
            return;
        }

        var columns = new Between[size];
        for (int x = 0; x < size; x++)
            columns[x] = new Between(x, width, size);

        for (int y = 0; y < size; y++)
        {
            var ry = new Between(y, height, size);
            int top = ry.A * width * 4;
            int bottom = ry.B * width * 4;
            double wy0 = 1.0 - ry.T;
            double wy1 = ry.T;
            int dstRow = y * size * 4;
            for (int x = 0; x < size; x++)
            {
                Between cx = columns[x];
                int ca = cx.A * 4;
                int cb = cx.B * 4;
                double wx0 = 1.0 - cx.T;
                double wx1 = cx.T;
                int p00 = top + ca, p10 = top + cb, p01 = bottom + ca, p11 = bottom + cb;

                float r = Bilerp(colorLut[rgba[p00]], colorLut[rgba[p10]], colorLut[rgba[p01]], colorLut[rgba[p11]], wx0, wx1, wy0, wy1);
                float g = Bilerp(colorLut[rgba[p00 + 1]], colorLut[rgba[p10 + 1]], colorLut[rgba[p01 + 1]], colorLut[rgba[p11 + 1]], wx0, wx1, wy0, wy1);
                float b = Bilerp(colorLut[rgba[p00 + 2]], colorLut[rgba[p10 + 2]], colorLut[rgba[p01 + 2]], colorLut[rgba[p11 + 2]], wx0, wx1, wy0, wy1);
                float a = Bilerp(alphaLut[rgba[p00 + 3]], alphaLut[rgba[p10 + 3]], alphaLut[rgba[p01 + 3]], alphaLut[rgba[p11 + 3]], wx0, wx1, wy0, wy1);
                WriteTexel(r, g, b, a, srgb, dst, dstRow + x * 4);
            }
        }
    }

    private static float Avg4(float a, float b, float c, float d) =>
        (float)(((double)a + b + c + d) * 0.25);

    private static float Bilerp(float a, float b, float d, float e, double wx0, double wx1, double wy0, double wy1)
    {
        double above = a * wx0 + b * wx1;
        double below = d * wx0 + e * wx1;
        return (float)(above * wy0 + below * wy1);
    }

    private static void WriteTexel(float r, float g, float b, float a, bool srgb, byte[] dst, int at)
    {
        dst[at] = EncodeChannel(r, srgb);
        dst[at + 1] = EncodeChannel(g, srgb);
        dst[at + 2] = EncodeChannel(b, srgb);
        dst[at + 3] = EncodeChannel(a, false);
    }

    private static byte EncodeChannel(float value, bool srgb)
    {
        double unit = value < 0f ? 0.0 : value > 1f ? 1.0 : value;
        return srgb
            ? LinearToSrgbTable[(int)(uint)(unit * LinearSteps + 0.5)]
            : (byte)(uint)(unit * 255.0 + 0.5);
    }

    private static float[] BuildSrgbToLinear()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            lut[i] = (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
        }
        return lut;
    }

    private static byte[] BuildLinearToSrgb()
    {
        var lut = new byte[LinearSteps + 1];
        for (int i = 0; i <= LinearSteps; i++)
        {
            double v = i / (double)LinearSteps;
            double s = v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055;
            lut[i] = (byte)JsRound(s * 255.0);
        }
        return lut;
    }

    private static float[] BuildByteToUnit()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (float)(i / 255.0);
        return lut;
    }

    private readonly struct Between
    {
        public readonly int A;
        public readonly int B;
        public readonly double T;

        public Between(int i, int from, int to)
        {
            double at = (i + 0.5) * from / to - 0.5;
            double whole = Math.Floor(at);
            T = at - whole;
            A = ClampIndex(whole, from);
            B = ClampIndex(whole + 1.0, from);
        }

        private static int ClampIndex(double v, int from) =>
            (int)(v < 0.0 ? 0.0 : v > from - 1 ? from - 1 : v);
    }
}
