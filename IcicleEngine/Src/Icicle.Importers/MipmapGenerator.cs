using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>Resampling to power-of-two sides and linear-light 2x2 mipmap chain generation.</summary>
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

    /// <summary>The sides of the <c>wrap</c> Texture made from an image of that size: for each the nearest power of two that a Texture can have.</summary>
    public static (int Width, int Height) ChooseSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return (Nearest(width), Nearest(height));

        static int Nearest(int side) => Math.Min(1 << (int)JsRound(Math.Log2(side)), PagedTexture.MaxSize);
    }

    /// <summary>
    /// Resamples an RGBA8 image to <paramref name="targetWidth"/> x <paramref name="targetHeight"/> (powers of two)
    /// and generates every 2x2 box-filtered mip level down to 1x1.
    /// </summary>
    public static byte[][] GenerateMipChain(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetWidth,
        int targetHeight,
        bool nearest = false,
        bool srgb = true)
    {
        ValidateInputs(rgba, width, height, targetWidth, targetHeight, out int levelCount, out _);
        byte[][] levels = new byte[levelCount][];
        levels[0] = new byte[checked(targetWidth * targetHeight * 4)];

        float[] colorLut = srgb ? SrgbToLinearTable : ByteToUnitTable;
        float[] alphaLut = ByteToUnitTable;
        Resample(rgba, width, height, targetWidth, targetHeight, nearest, srgb, colorLut, alphaLut, levels[0]);
        if (levelCount == 1)
            return levels;

        // shortcut: the light of the second level is held whole in floats, 1 GiB for a Texture of 16384 a side; work in bands if imports run out of memory.
        float[] lightA = LightOf(1);
        float[] lightB = levelCount > 2 ? LightOf(2) : [];
        float[] LightOf(int level) => ArrayPool<float>.Shared.Rent(checked(Math.Max(1, targetWidth >> level) * Math.Max(1, targetHeight >> level) * 4));
        try
        {
            float[] srcLight = lightA;
            float[] dstLight = lightA;
            byte[] baseLevel = levels[0];
            for (int levelIdx = 1; levelIdx < levelCount; levelIdx++)
            {
                int columns = Math.Max(1, targetWidth >> levelIdx);
                int rows = Math.Max(1, targetHeight >> levelIdx);
                byte[] dst = new byte[columns * rows * 4];
                levels[levelIdx] = dst;
                // Where a side is down to one texel, that one stands for both.
                int srcStride = Math.Max(1, targetWidth >> (levelIdx - 1)) * 4;
                int right = targetWidth >> (levelIdx - 1) > 1 ? 4 : 0;
                int down = targetHeight >> (levelIdx - 1) > 1 ? srcStride : 0;
                bool fromBase = levelIdx == 1;
                float[] curSrc = srcLight;
                float[] curDst = dstLight;

                void ProcessRow(int y)
                {
                    ref float dstRef = ref MemoryMarshal.GetArrayDataReference(curDst);
                    int srcRow = y * 2 * srcStride;
                    int dstRow = y * columns * 4;
                    if (fromBase)
                    {
                        for (int x = 0; x < columns; x++)
                        {
                            int from = srcRow + x * 8;
                            int below = from + down;
                            var v00 = Lit(from);
                            var v10 = Lit(from + right);
                            var v01 = Lit(below);
                            var v11 = Lit(below + right);
                            var avg = Avg4Simd(v00, v10, v01, v11);
                            int outAt = dstRow + x * 4;
                            avg.StoreUnsafe(ref dstRef, (nuint)outAt);
                            WriteTexel(avg.GetElement(0), avg.GetElement(1), avg.GetElement(2), avg.GetElement(3), srgb, dst, outAt);
                        }
                    }
                    else
                    {
                        ref float srcRef = ref MemoryMarshal.GetArrayDataReference(curSrc);
                        for (int x = 0; x < columns; x++)
                        {
                            int from = srcRow + x * 8;
                            int below = from + down;
                            var v00 = Vector128.LoadUnsafe(ref srcRef, (nuint)from);
                            var v10 = Vector128.LoadUnsafe(ref srcRef, (nuint)(from + right));
                            var v01 = Vector128.LoadUnsafe(ref srcRef, (nuint)below);
                            var v11 = Vector128.LoadUnsafe(ref srcRef, (nuint)(below + right));
                            var avg = Avg4Simd(v00, v10, v01, v11);
                            int outAt = dstRow + x * 4;
                            avg.StoreUnsafe(ref dstRef, (nuint)outAt);
                            WriteTexel(avg.GetElement(0), avg.GetElement(1), avg.GetElement(2), avg.GetElement(3), srgb, dst, outAt);
                        }
                    }
                }

                Vector128<float> Lit(int at) =>
                    Vector128.Create(colorLut[baseLevel[at]], colorLut[baseLevel[at + 1]], colorLut[baseLevel[at + 2]], alphaLut[baseLevel[at + 3]]);

                if (columns * rows >= 64 * 64)
                    ImporterParallel.For(0, rows, ProcessRow);
                else
                    for (int y = 0; y < rows; y++)
                        ProcessRow(y);

                srcLight = curDst;
                dstLight = ReferenceEquals(curDst, lightA) ? lightB : lightA;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(lightA);
            if (lightB.Length > 0)
                ArrayPool<float>.Shared.Return(lightB);
        }

        return levels;
    }

    /// <summary>Same as <see cref="GenerateMipChain"/> packed contiguously into one array.</summary>
    public static byte[] GeneratePackedMipChain(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int targetWidth,
        int targetHeight,
        bool nearest = false,
        bool srgb = true)
    {
        ValidateInputs(rgba, width, height, targetWidth, targetHeight, out _, out long totalBytes);
        if (totalBytes > Array.MaxLength)
            throw new InvalidDataException("mip chain needs more memory than there is");

        byte[][] levels = GenerateMipChain(rgba, width, height, targetWidth, targetHeight, nearest, srgb);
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
        int targetWidth,
        int targetHeight,
        out int levelCount,
        out long totalBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!BitOperations.IsPow2(targetWidth) || !BitOperations.IsPow2(targetHeight))
            throw new ArgumentOutOfRangeException(nameof(targetWidth), $"Both sides of {targetWidth}x{targetHeight} must be positive powers of two.");

        long expected = (long)width * height * 4L;
        if (rgba.Length != expected)
            throw new ArgumentException($"Expected {expected} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));

        levelCount = BitOperations.Log2((uint)Math.Max(targetWidth, targetHeight)) + 1;
        totalBytes = 0;
        for (int level = 0; level < levelCount; level++)
        {
            long levelBytes = Math.Max(1L, targetWidth >> level) * Math.Max(1L, targetHeight >> level) * 4L;
            if (levelBytes > Array.MaxLength)
                throw new InvalidDataException("mip level needs more memory than there is");
            totalBytes = checked(totalBytes + levelBytes);
        }
    }

    private static void Resample(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int columns,
        int rows,
        bool nearest,
        bool srgb,
        float[] colorLut,
        float[] alphaLut,
        byte[] dst)
    {
        if (width == columns && height == rows)
        {
            rgba.CopyTo(dst);
            return;
        }

        if (nearest)
        {
            int[] cols = ArrayPool<int>.Shared.Rent(columns);
            try
            {
                for (int x = 0; x < columns; x++)
                    cols[x] = Math.Min((int)(uint)Math.Floor((x + 0.5) * width / columns), width - 1) * 4;
                unsafe
                {
                    fixed (byte* pRgba = rgba)
                    {
                        nint srcPtr = (nint)pRgba;
                        void NearestRow(int y)
                        {
                            byte* src = (byte*)srcPtr;
                            int srcRow = Math.Min((int)(uint)Math.Floor((y + 0.5) * height / rows), height - 1) * width * 4;
                            int dstRow = y * columns * 4;
                            for (int x = 0; x < columns; x++)
                            {
                                int s = srcRow + cols[x];
                                int d = dstRow + x * 4;
                                dst[d] = src[s];
                                dst[d + 1] = src[s + 1];
                                dst[d + 2] = src[s + 2];
                                dst[d + 3] = src[s + 3];
                            }
                        }
                        if (columns * rows >= 64 * 64) ImporterParallel.For(0, rows, NearestRow);
                        else for (int y = 0; y < rows; y++) NearestRow(y);
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(cols);
            }
            return;
        }

        Between[] across = ArrayPool<Between>.Shared.Rent(columns);
        try
        {
            for (int x = 0; x < columns; x++)
                across[x] = new Between(x, width, columns);

            unsafe
            {
                fixed (byte* pRgba = rgba)
                {
                    nint srcPtr = (nint)pRgba;
                    void BilinearRow(int y)
                    {
                        byte* src = (byte*)srcPtr;
                        var ry = new Between(y, height, rows);
                        int top = ry.A * width * 4;
                        int bottom = ry.B * width * 4;
                        double wy0 = 1.0 - ry.T;
                        double wy1 = ry.T;
                        int dstRow = y * columns * 4;
                        for (int x = 0; x < columns; x++)
                        {
                            Between cx = across[x];
                            int ca = cx.A * 4;
                            int cb = cx.B * 4;
                            double wx0 = 1.0 - cx.T;
                            double wx1 = cx.T;
                            int p00 = top + ca, p10 = top + cb, p01 = bottom + ca, p11 = bottom + cb;

                            float r = Bilerp(colorLut[src[p00]], colorLut[src[p10]], colorLut[src[p01]], colorLut[src[p11]], wx0, wx1, wy0, wy1);
                            float g = Bilerp(colorLut[src[p00 + 1]], colorLut[src[p10 + 1]], colorLut[src[p01 + 1]], colorLut[src[p11 + 1]], wx0, wx1, wy0, wy1);
                            float b = Bilerp(colorLut[src[p00 + 2]], colorLut[src[p10 + 2]], colorLut[src[p01 + 2]], colorLut[src[p11 + 2]], wx0, wx1, wy0, wy1);
                            float a = Bilerp(alphaLut[src[p00 + 3]], alphaLut[src[p10 + 3]], alphaLut[src[p01 + 3]], alphaLut[src[p11 + 3]], wx0, wx1, wy0, wy1);
                            WriteTexel(r, g, b, a, srgb, dst, dstRow + x * 4);
                        }
                    }
                    if (columns * rows >= 64 * 64) ImporterParallel.For(0, rows, BilinearRow);
                    else for (int y = 0; y < rows; y++) BilinearRow(y);
                }
            }
        }
        finally
        {
            ArrayPool<Between>.Shared.Return(across);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Avg4Simd(Vector128<float> a, Vector128<float> b, Vector128<float> c, Vector128<float> d)
    {
        var quarter = Vector128.Create(0.25);
        (Vector128<double> aLo, Vector128<double> aHi) = Vector128.Widen(a);
        (Vector128<double> bLo, Vector128<double> bHi) = Vector128.Widen(b);
        (Vector128<double> cLo, Vector128<double> cHi) = Vector128.Widen(c);
        (Vector128<double> dLo, Vector128<double> dHi) = Vector128.Widen(d);
        return Vector128.Narrow((((aLo + bLo) + cLo) + dLo) * quarter, (((aHi + bHi) + cHi) + dHi) * quarter);
    }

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
