using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>
/// Pure managed block texture encoders and decoders for BC1, BC3, BC4, BC5, BC7, and ASTC 4x4.
/// </summary>
public static class BlockTextureCodec
{
    private static ReadOnlySpan<byte> Bc7Weights2 => [0, 21, 43, 64];
    private static ReadOnlySpan<byte> Bc7Weights3 => [0, 9, 18, 27, 37, 46, 55, 64];
    private static ReadOnlySpan<byte> Bc7Weights4 => [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    // Standard 2-subset 4x4 partition bitmasks (1 bit per texel, row-major texel 0 at bit 0).
    private static ReadOnlySpan<ushort> Bc7Partition2 =>
    [
        0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
        0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
        0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
        0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
        0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A,
        0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
        0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C,
        0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
    ];

    private static ReadOnlySpan<byte> Bc7Anchor2 =>
    [
        15, 15, 15, 15, 15, 15, 15, 15,
        15, 15, 15, 15, 15, 15, 15, 15,
        15,  2,  8,  2,  2,  8,  8, 15,
         2,  8,  2,  2,  8,  8,  2,  2,
        15, 15,  6,  8,  2,  8, 15, 15,
         2,  8,  2,  2,  2, 15, 15,  6,
         6,  2,  6,  8, 15, 15,  2,  2,
        15, 15, 15, 15, 15,  2,  2, 15,
    ];

    // Standard 3-subset 4x4 partition bitmasks (2 bits per texel, row-major texel 0 at bits 0..1).
    private static ReadOnlySpan<uint> Bc7Partition3 =>
    [
        0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u, 0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u,
        0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u, 0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u,
        0xA5945040u, 0x0A425054u, 0xA5A5A500u, 0x55A0A0A0u, 0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u,
        0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u, 0xA08585A0u, 0xAA821414u, 0x50A4A450u, 0x6A5A0200u,
        0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u, 0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u,
        0x500AA550u, 0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u, 0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u,
        0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u, 0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u,
        0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u, 0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 0x2A4A5254u,
    ];

    private static ReadOnlySpan<byte> Bc7Anchor3A =>
    [
         3,  3, 15, 15,  8,  3, 15, 15,
         8,  8,  6,  6,  6,  5,  3,  3,
         3,  3,  8, 15,  3,  3,  6, 10,
         5,  8,  8,  6,  8,  5, 15, 15,
         8, 15,  3,  5,  6, 10,  8, 15,
        15,  3, 15,  5, 15, 15, 15, 15,
         3, 15,  5,  5,  5,  8,  5, 10,
         5, 10,  8, 13, 15, 12,  3,  3,
    ];

    private static ReadOnlySpan<byte> Bc7Anchor3B =>
    [
        15,  8,  8,  3, 15, 15,  3,  8,
        15, 15, 15, 15, 15, 15, 15,  8,
        15,  8, 15,  3, 15,  8, 15,  8,
         3, 15,  6, 10, 15, 15, 10,  8,
        15,  3, 15, 10, 10,  8,  9, 10,
         6, 15,  8, 15,  3,  6,  6,  8,
        15,  3, 15, 15, 15, 15, 15, 15,
        15, 15, 15, 15,  3, 15, 15,  8,
    ];

    // BC7 mode descriptor: (Subsets, PartitionBits, RotationBits, IndexSelBits, ColorBits, AlphaBits, Epb, Spb, IdxBits, Idx2Bits)
    private readonly record struct Bc7ModeInfo(
        int Subsets, int PartitionBits, int RotationBits, int IndexSelBits,
        int ColorBits, int AlphaBits, int Epb, int Spb, int IdxBits, int Idx2Bits);

    private static readonly Bc7ModeInfo[] Bc7Modes =
    [
        new(3, 4, 0, 0, 4, 0, 1, 0, 3, 0),
        new(2, 6, 0, 0, 6, 0, 0, 1, 3, 0),
        new(3, 6, 0, 0, 5, 0, 0, 0, 2, 0),
        new(2, 6, 0, 0, 7, 0, 1, 0, 2, 0),
        new(1, 0, 2, 1, 5, 6, 0, 0, 2, 3),
        new(1, 0, 2, 0, 7, 8, 0, 0, 2, 2),
        new(1, 0, 0, 0, 7, 7, 1, 0, 4, 0),
        new(2, 6, 0, 0, 5, 5, 1, 0, 2, 0),
    ];

    public static bool CanEncode(GpuTextureFormat format) => format is
        GpuTextureFormat.Bc1RgbaUnorm or GpuTextureFormat.Bc1RgbaUnormSrgb or
        GpuTextureFormat.Bc3RgbaUnorm or GpuTextureFormat.Bc3RgbaUnormSrgb or
        GpuTextureFormat.Bc4RUnorm or GpuTextureFormat.Bc4RSnorm or
        GpuTextureFormat.Bc5RgUnorm or GpuTextureFormat.Bc5RgSnorm or
        GpuTextureFormat.Bc7RgbaUnorm or GpuTextureFormat.Bc7RgbaUnormSrgb or
        GpuTextureFormat.Astc4x4Unorm or GpuTextureFormat.Astc4x4UnormSrgb;

    public static bool CanDecode(GpuTextureFormat format) => CanEncode(format);

    /// <summary>
    /// Converts every mip level of <paramref name="src"/> to <paramref name="dstFormat"/>, returning
    /// <paramref name="src"/> unchanged when <see cref="BakedTexture.EffectiveFormat"/> already matches.
    /// </summary>
    public static BakedTexture TranscodeMipChain(BakedTexture src, GpuTextureFormat dstFormat)
    {
        ArgumentNullException.ThrowIfNull(src);
        var srcFormat = src.EffectiveFormat;
        if (srcFormat == dstFormat)
            return src;

        var newLevels = new byte[src.Levels.Count][];
        for (var i = 0; i < src.Levels.Count; i++)
        {
            var level = src.FirstLevel + i;
            newLevels[i] = Convert(src.Levels[i], Math.Max(1, src.Width >> level), Math.Max(1, src.Height >> level), srcFormat, dstFormat);
        }

        return src with
        {
            Format = dstFormat,
            ColorSpace = dstFormat.IsSrgb() ? TextureColorSpace.Srgb : TextureColorSpace.Linear,
            Levels = newLevels,
        };
    }

    /// <summary>The same image in another format; <paramref name="pixels"/> itself when it has that format already.</summary>
    public static byte[] Convert(byte[] pixels, int width, int height, GpuTextureFormat from, GpuTextureFormat to)
    {
        if (from == to) return pixels;
        var rgba = from.IsCompressed() ? Decode(pixels, width, height, from) : pixels;
        return to.IsCompressed() ? Encode(rgba, width, height, to) : rgba;
    }

    public static int EncodedByteLength(int width, int height, GpuTextureFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var (bw, bh, blockBytes) = format.BlockFootprint();
        long blocksX = (width + bw - 1L) / bw;
        long blocksY = (height + bh - 1L) / bh;
        return checked((int)(blocksX * blocksY * blockBytes));
    }

    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, GpuTextureFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var expectedRgba = checked(width * height * 4);
        if (rgba.Length < expectedRgba)
            throw new ArgumentException($"Expected at least {expectedRgba} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));
        if (!CanEncode(format))
            throw new NotSupportedException($"Block texture encoding is not supported for format {format.ToWebGpuString()}.");

        var (_, _, blockBytesU) = format.BlockFootprint();
        var blockBytes = (int)blockBytesU;
        var bxCount = (width + 3) >> 2;
        var byCount = (height + 3) >> 2;
        var rowBytes = checked(bxCount * blockBytes);
        var output = new byte[checked(byCount * rowBytes)];

        if ((long)bxCount * byCount >= 1024
            && !OperatingSystem.IsBrowser()
            && RuntimeFeature.IsMultithreadingSupported
            && Environment.ProcessorCount > 1)
        {
            EncodeParallel(rgba, expectedRgba, width, height, format, blockBytes, bxCount, byCount, rowBytes, output);
        }
        else
        {
            for (var by = 0; by < byCount; by++)
                EncodeBlockRow(rgba, width, height, format, blockBytes, bxCount, by, output.AsSpan(by * rowBytes, rowBytes));
        }

        return output;
    }

    private static unsafe void EncodeParallel(
        ReadOnlySpan<byte> rgba,
        int rgbaLen,
        int width,
        int height,
        GpuTextureFormat format,
        int blockBytes,
        int bxCount,
        int byCount,
        int rowBytes,
        byte[] output)
    {
        fixed (byte* rgbaPtr = rgba)
        {
            var basePtr = (nint)rgbaPtr;
            Parallel.For(0, byCount, by =>
            {
                var src = new ReadOnlySpan<byte>((void*)basePtr, rgbaLen);
                EncodeBlockRow(src, width, height, format, blockBytes, bxCount, by, output.AsSpan(by * rowBytes, rowBytes));
            });
        }
    }

    private static void EncodeBlockRow(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        GpuTextureFormat format,
        int blockBytes,
        int bxCount,
        int by,
        Span<byte> rowDst)
    {
        Span<byte> blockRgba = stackalloc byte[64];
        var dstOffset = 0;
        for (var bx = 0; bx < bxCount; bx++)
        {
            GatherBlock(rgba, width, height, bx * 4, by * 4, blockRgba);
            var dst = rowDst.Slice(dstOffset, blockBytes);
            switch (format)
            {
                case GpuTextureFormat.Bc1RgbaUnorm:
                case GpuTextureFormat.Bc1RgbaUnormSrgb:
                    EncodeBc1Block(blockRgba, dst, allowPunchthrough: true);
                    break;
                case GpuTextureFormat.Bc3RgbaUnorm:
                case GpuTextureFormat.Bc3RgbaUnormSrgb:
                    EncodeBc3Block(blockRgba, dst);
                    break;
                case GpuTextureFormat.Bc4RUnorm:
                    EncodeBc4Channel(blockRgba, 0, dst, signed: false);
                    break;
                case GpuTextureFormat.Bc4RSnorm:
                    EncodeBc4Channel(blockRgba, 0, dst, signed: true);
                    break;
                case GpuTextureFormat.Bc5RgUnorm:
                    EncodeBc4Channel(blockRgba, 0, dst[..8], signed: false);
                    EncodeBc4Channel(blockRgba, 1, dst[8..16], signed: false);
                    break;
                case GpuTextureFormat.Bc5RgSnorm:
                    EncodeBc4Channel(blockRgba, 0, dst[..8], signed: true);
                    EncodeBc4Channel(blockRgba, 1, dst[8..16], signed: true);
                    break;
                case GpuTextureFormat.Bc7RgbaUnorm:
                case GpuTextureFormat.Bc7RgbaUnormSrgb:
                    EncodeBc7Mode6Block(blockRgba, dst);
                    break;
                case GpuTextureFormat.Astc4x4Unorm:
                case GpuTextureFormat.Astc4x4UnormSrgb:
                    EncodeAstc4x4Block(blockRgba, dst);
                    break;
            }
            dstOffset += blockBytes;
        }
    }

    public static byte[] Decode(ReadOnlySpan<byte> compressed, int width, int height, GpuTextureFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!CanDecode(format))
            throw new NotSupportedException($"Block texture decoding is not supported for format {format.ToWebGpuString()}.");

        var expectedBytes = EncodedByteLength(width, height, format);
        if (compressed.Length < expectedBytes)
            throw new InvalidDataException($"Compressed {format.ToWebGpuString()} payload for {width}x{height} requires {expectedBytes} bytes, got {compressed.Length}.");

        var (_, _, blockBytes) = format.BlockFootprint();
        var bxCount = (width + 3) >> 2;
        var byCount = (height + 3) >> 2;
        var output = new byte[checked(width * height * 4)];
        Span<byte> blockRgba = stackalloc byte[64];

        var srcOffset = 0;
        for (var by = 0; by < byCount; by++)
        {
            for (var bx = 0; bx < bxCount; bx++)
            {
                var src = compressed.Slice(srcOffset, (int)blockBytes);
                switch (format)
                {
                    case GpuTextureFormat.Bc1RgbaUnorm:
                    case GpuTextureFormat.Bc1RgbaUnormSrgb:
                        DecodeBc1Block(src, blockRgba, allowPunchthrough: true);
                        break;
                    case GpuTextureFormat.Bc3RgbaUnorm:
                    case GpuTextureFormat.Bc3RgbaUnormSrgb:
                        DecodeBc3Block(src, blockRgba);
                        break;
                    case GpuTextureFormat.Bc4RUnorm:
                        DecodeBc4Block(src, blockRgba, signed: false);
                        break;
                    case GpuTextureFormat.Bc4RSnorm:
                        DecodeBc4Block(src, blockRgba, signed: true);
                        break;
                    case GpuTextureFormat.Bc5RgUnorm:
                        DecodeBc5Block(src, blockRgba, signed: false);
                        break;
                    case GpuTextureFormat.Bc5RgSnorm:
                        DecodeBc5Block(src, blockRgba, signed: true);
                        break;
                    case GpuTextureFormat.Bc7RgbaUnorm:
                    case GpuTextureFormat.Bc7RgbaUnormSrgb:
                        DecodeBc7Block(src, blockRgba);
                        break;
                    case GpuTextureFormat.Astc4x4Unorm:
                    case GpuTextureFormat.Astc4x4UnormSrgb:
                        DecodeAstc4x4Block(src, blockRgba);
                        break;
                }
                ScatterBlock(blockRgba, output, width, height, bx * 4, by * 4);
                srcOffset += (int)blockBytes;
            }
        }
        return output;
    }

    private static void GatherBlock(ReadOnlySpan<byte> rgba, int width, int height, int ox, int oy, Span<byte> block)
    {
        for (var y = 0; y < 4; y++)
        {
            var sy = Math.Min(oy + y, height - 1);
            var rowOff = sy * width * 4;
            for (var x = 0; x < 4; x++)
            {
                var sx = Math.Min(ox + x, width - 1);
                var s = rowOff + sx * 4;
                var d = (y * 4 + x) * 4;
                block[d] = rgba[s];
                block[d + 1] = rgba[s + 1];
                block[d + 2] = rgba[s + 2];
                block[d + 3] = rgba[s + 3];
            }
        }
    }

    private static void ScatterBlock(ReadOnlySpan<byte> block, Span<byte> rgba, int width, int height, int ox, int oy)
    {
        var maxY = Math.Min(4, height - oy);
        var maxX = Math.Min(4, width - ox);
        for (var y = 0; y < maxY; y++)
        {
            var dstOff = ((oy + y) * width + ox) * 4;
            var srcOff = y * 16;
            block.Slice(srcOff, maxX * 4).CopyTo(rgba.Slice(dstOff, maxX * 4));
        }
    }

    private static bool IsConstantBlock(ReadOnlySpan<byte> block)
    {
        var first = BinaryPrimitives.ReadUInt32LittleEndian(block);
        for (var i = 4; i < 64; i += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i, 4)) != first)
                return false;
        }
        return true;
    }

    private static void FindPrincipalEndpoints(
        ReadOnlySpan<byte> block,
        bool includeAlpha,
        bool skipTransparent,
        out Vector4 e0,
        out Vector4 e1)
    {
        Vector4 mean = Vector4.Zero;
        var count = 0;
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            if (skipTransparent && block[o + 3] < 128) continue;
            mean += new Vector4(block[o], block[o + 1], block[o + 2], includeAlpha ? block[o + 3] : 0f);
            count++;
        }
        if (count == 0)
        {
            e0 = Vector4.Zero;
            e1 = Vector4.Zero;
            return;
        }
        mean /= count;

        // 4x4 symmetric covariance matrix over centered RGBA vectors; 4 power iterations find the principal axis.
        float c00 = 0, c01 = 0, c02 = 0, c03 = 0;
        float c11 = 0, c12 = 0, c13 = 0;
        float c22 = 0, c23 = 0, c33 = 0;
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            if (skipTransparent && block[o + 3] < 128) continue;
            float dr = block[o] - mean.X;
            float dg = block[o + 1] - mean.Y;
            float db = block[o + 2] - mean.Z;
            float da = includeAlpha ? block[o + 3] - mean.W : 0f;
            c00 += dr * dr; c01 += dr * dg; c02 += dr * db; c03 += dr * da;
            c11 += dg * dg; c12 += dg * db; c13 += dg * da;
            c22 += db * db; c23 += db * da; c33 += da * da;
        }

        var axis = new Vector4(c00 + c01 + c02 + c03 + 1e-3f, c01 + c11 + c12 + c13 + 1e-3f, c02 + c12 + c22 + c23 + 1e-3f, includeAlpha ? c03 + c13 + c23 + c33 + 1e-3f : 0f);
        for (var it = 0; it < 4; it++)
        {
            var next = new Vector4(
                c00 * axis.X + c01 * axis.Y + c02 * axis.Z + c03 * axis.W,
                c01 * axis.X + c11 * axis.Y + c12 * axis.Z + c13 * axis.W,
                c02 * axis.X + c12 * axis.Y + c22 * axis.Z + c23 * axis.W,
                includeAlpha ? c03 * axis.X + c13 * axis.Y + c23 * axis.Z + c33 * axis.W : 0f);
            var len = next.Length();
            if (len < 1e-6f) break;
            axis = next / len;
        }
        if (axis.LengthSquared() < 1e-6f) axis = new Vector4(1f, 1f, 1f, 0f);

        float minP = float.PositiveInfinity, maxP = float.NegativeInfinity;
        Vector4 minV = mean, maxV = mean;
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            if (skipTransparent && block[o + 3] < 128) continue;
            var v = new Vector4(block[o], block[o + 1], block[o + 2], includeAlpha ? block[o + 3] : 255f);
            var p = Vector4.Dot(v - mean, axis);
            if (p < minP) { minP = p; minV = v; }
            if (p > maxP) { maxP = p; maxV = v; }
        }
        e0 = minV;
        e1 = maxV;
    }

    // -------------------------------------------------------------------------
    // BC1 / BC3 / BC4 / BC5
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort PackRgb565(int r, int g, int b)
    {
        var r5 = Math.Clamp((r * 31 + 127) / 255, 0, 31);
        var g6 = Math.Clamp((g * 63 + 127) / 255, 0, 63);
        var b5 = Math.Clamp((b * 31 + 127) / 255, 0, 31);
        return (ushort)((r5 << 11) | (g6 << 5) | b5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
    {
        var r5 = (c >> 11) & 31;
        var g6 = (c >> 5) & 63;
        var b5 = c & 31;
        r = (byte)((r5 << 3) | (r5 >> 2));
        g = (byte)((g6 << 2) | (g6 >> 4));
        b = (byte)((b5 << 3) | (b5 >> 2));
    }

    private static void EncodeBc1Block(ReadOnlySpan<byte> block, Span<byte> dst, bool allowPunchthrough)
    {
        var hasAlpha = false;
        if (allowPunchthrough)
        {
            for (var i = 0; i < 16; i++)
            {
                if (block[i * 4 + 3] < 128) { hasAlpha = true; break; }
            }
        }

        FindPrincipalEndpoints(block, includeAlpha: false, skipTransparent: hasAlpha, out var e0, out var e1);
        var c0 = PackRgb565((int)MathF.Round(e0.X), (int)MathF.Round(e0.Y), (int)MathF.Round(e0.Z));
        var c1 = PackRgb565((int)MathF.Round(e1.X), (int)MathF.Round(e1.Y), (int)MathF.Round(e1.Z));

        if (hasAlpha)
        {
            if (c0 > c1) (c0, c1) = (c1, c0);
        }
        else if (allowPunchthrough)
        {
            if (c0 < c1) (c0, c1) = (c1, c0);
        }

        UnpackRgb565(c0, out var r0, out var g0, out var b0);
        UnpackRgb565(c1, out var r1, out var g1, out var b1);

        Span<int> pr = stackalloc int[4];
        Span<int> pg = stackalloc int[4];
        Span<int> pb = stackalloc int[4];
        pr[0] = r0; pg[0] = g0; pb[0] = b0;
        pr[1] = r1; pg[1] = g1; pb[1] = b1;
        int paletteCount;
        if (!hasAlpha && (!allowPunchthrough || c0 > c1))
        {
            pr[2] = (2 * r0 + r1 + 1) / 3; pg[2] = (2 * g0 + g1 + 1) / 3; pb[2] = (2 * b0 + b1 + 1) / 3;
            pr[3] = (r0 + 2 * r1 + 1) / 3; pg[3] = (g0 + 2 * g1 + 1) / 3; pb[3] = (b0 + 2 * b1 + 1) / 3;
            paletteCount = 4;
        }
        else
        {
            pr[2] = (r0 + r1) >> 1; pg[2] = (g0 + g1) >> 1; pb[2] = (b0 + b1) >> 1;
            paletteCount = 3;
        }

        uint indices = 0;
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            uint bestIdx;
            if (hasAlpha && block[o + 3] < 128)
            {
                bestIdx = 3;
            }
            else
            {
                var bestErr = int.MaxValue;
                bestIdx = 0;
                int tr = block[o], tg = block[o + 1], tb = block[o + 2];
                for (var k = 0; k < paletteCount; k++)
                {
                    int dr = tr - pr[k], dg = tg - pg[k], db = tb - pb[k];
                    var err = dr * dr + dg * dg + db * db;
                    if (err < bestErr) { bestErr = err; bestIdx = (uint)k; }
                }
            }
            indices |= bestIdx << (i * 2);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(dst[..2], c0);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], c1);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..8], indices);
    }

    private static void DecodeBc1Block(ReadOnlySpan<byte> src, Span<byte> block, bool allowPunchthrough)
    {
        var c0 = BinaryPrimitives.ReadUInt16LittleEndian(src[..2]);
        var c1 = BinaryPrimitives.ReadUInt16LittleEndian(src[2..4]);
        var indices = BinaryPrimitives.ReadUInt32LittleEndian(src[4..8]);

        UnpackRgb565(c0, out var r0, out var g0, out var b0);
        UnpackRgb565(c1, out var r1, out var g1, out var b1);

        Span<byte> pr = stackalloc byte[4];
        Span<byte> pg = stackalloc byte[4];
        Span<byte> pb = stackalloc byte[4];
        Span<byte> pa = stackalloc byte[4];
        pr[0] = r0; pg[0] = g0; pb[0] = b0; pa[0] = 255;
        pr[1] = r1; pg[1] = g1; pb[1] = b1; pa[1] = 255;

        if (!allowPunchthrough || c0 > c1)
        {
            pr[2] = (byte)((2 * r0 + r1 + 1) / 3);
            pg[2] = (byte)((2 * g0 + g1 + 1) / 3);
            pb[2] = (byte)((2 * b0 + b1 + 1) / 3);
            pa[2] = 255;
            pr[3] = (byte)((r0 + 2 * r1 + 1) / 3);
            pg[3] = (byte)((g0 + 2 * g1 + 1) / 3);
            pb[3] = (byte)((b0 + 2 * b1 + 1) / 3);
            pa[3] = 255;
        }
        else
        {
            pr[2] = (byte)((r0 + r1) >> 1);
            pg[2] = (byte)((g0 + g1) >> 1);
            pb[2] = (byte)((b0 + b1) >> 1);
            pa[2] = 255;
            pr[3] = 0; pg[3] = 0; pb[3] = 0; pa[3] = 0;
        }

        for (var i = 0; i < 16; i++)
        {
            var idx = (int)((indices >> (i * 2)) & 3u);
            var o = i * 4;
            block[o] = pr[idx];
            block[o + 1] = pg[idx];
            block[o + 2] = pb[idx];
            block[o + 3] = pa[idx];
        }
    }

    private static void EncodeBc3Block(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        EncodeBc4Channel(block, 3, dst[..8], signed: false);
        EncodeBc1Block(block, dst[8..16], allowPunchthrough: false);
    }

    private static void DecodeBc3Block(ReadOnlySpan<byte> src, Span<byte> block)
    {
        DecodeBc1Block(src[8..16], block, allowPunchthrough: false);
        Span<byte> alpha = stackalloc byte[16];
        DecodeBc4Values(src[..8], alpha, signed: false);
        for (var i = 0; i < 16; i++) block[i * 4 + 3] = alpha[i];
    }

    private static void EncodeBc4Channel(ReadOnlySpan<byte> block, int channel, Span<byte> dst, bool signed)
    {
        Span<int> vals = stackalloc int[16];
        int minAll = int.MaxValue, maxAll = int.MinValue;
        int minMid = int.MaxValue, maxMid = int.MinValue;
        var hasExtreme = false;
        int loBound = signed ? -127 : 0;
        int hiBound = signed ? 127 : 255;

        for (var i = 0; i < 16; i++)
        {
            var v = signed
                ? Math.Clamp((int)MathF.Round(block[i * 4 + channel] * (254f / 255f) - 127f), -127, 127)
                : block[i * 4 + channel];
            vals[i] = v;
            if (v < minAll) minAll = v;
            if (v > maxAll) maxAll = v;
            if (v == loBound || v == hiBound) hasExtreme = true;
            else
            {
                if (v < minMid) minMid = v;
                if (v > maxMid) maxMid = v;
            }
        }

        // Compare 8-level mode (max > min) vs 6-level + explicit lo/hi mode (minMid <= maxMid) when extremes exist.
        static ulong FitBc4(ReadOnlySpan<int> values, int a0, int a1, int loB, int hiB, out long totalErr)
        {
            Span<int> pal = stackalloc int[8];
            pal[0] = a0;
            pal[1] = a1;
            if (a0 > a1)
            {
                for (var k = 2; k < 8; k++)
                    pal[k] = DivRound((8 - k) * a0 + (k - 1) * a1, 7);
            }
            else
            {
                for (var k = 2; k < 6; k++)
                    pal[k] = DivRound((6 - k) * a0 + (k - 1) * a1, 5);
                pal[6] = loB;
                pal[7] = hiB;
            }
            totalErr = 0;
            ulong bits = 0;
            for (var i = 0; i < 16; i++)
            {
                var v = values[i];
                var bestErr = int.MaxValue;
                var bestIdx = 0;
                for (var k = 0; k < 8; k++)
                {
                    var d = v - pal[k];
                    var err = d * d;
                    if (err < bestErr) { bestErr = err; bestIdx = k; }
                }
                totalErr += bestErr;
                bits |= ((ulong)bestIdx) << (i * 3);
            }
            return bits;
        }

        int bestA0 = maxAll, bestA1 = minAll;
        var bestBits = FitBc4(vals, bestA0, bestA1, loBound, hiBound, out var bestError);
        if (hasExtreme && minMid <= maxMid)
        {
            var altBits = FitBc4(vals, minMid, maxMid, loBound, hiBound, out var altError);
            if (altError < bestError)
            {
                bestA0 = minMid;
                bestA1 = maxMid;
                bestBits = altBits;
            }
        }

        dst[0] = signed ? unchecked((byte)(sbyte)bestA0) : (byte)bestA0;
        dst[1] = signed ? unchecked((byte)(sbyte)bestA1) : (byte)bestA1;
        for (var i = 0; i < 6; i++)
            dst[2 + i] = (byte)((bestBits >> (i * 8)) & 0xFF);
    }

    private static void DecodeBc4Block(ReadOnlySpan<byte> src, Span<byte> block, bool signed)
    {
        Span<byte> ch0 = stackalloc byte[16];
        DecodeBc4Values(src, ch0, signed);
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            block[o] = ch0[i];
            block[o + 1] = 0;
            block[o + 2] = 0;
            block[o + 3] = 255;
        }
    }

    private static void DecodeBc5Block(ReadOnlySpan<byte> src, Span<byte> block, bool signed)
    {
        Span<byte> ch0 = stackalloc byte[16];
        Span<byte> ch1 = stackalloc byte[16];
        DecodeBc4Values(src[..8], ch0, signed);
        DecodeBc4Values(src[8..16], ch1, signed);
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            block[o] = ch0[i];
            block[o + 1] = ch1[i];
            block[o + 2] = 0;
            block[o + 3] = 255;
        }
    }

    private static void DecodeBc4Values(ReadOnlySpan<byte> src, Span<byte> outValues, bool signed)
    {
        Span<int> pal = stackalloc int[8];
        if (!signed)
        {
            int a0 = src[0], a1 = src[1];
            pal[0] = a0;
            pal[1] = a1;
            if (a0 > a1)
            {
                for (var k = 2; k < 8; k++)
                    pal[k] = ((8 - k) * a0 + (k - 1) * a1 + 3) / 7;
            }
            else
            {
                for (var k = 2; k < 6; k++)
                    pal[k] = ((6 - k) * a0 + (k - 1) * a1 + 2) / 5;
                pal[6] = 0;
                pal[7] = 255;
            }
        }
        else
        {
            int a0 = (sbyte)src[0];
            int a1 = (sbyte)src[1];
            if (a0 == -128) a0 = -127;
            if (a1 == -128) a1 = -127;
            pal[0] = a0;
            pal[1] = a1;
            if (a0 > a1)
            {
                for (var k = 2; k < 8; k++)
                    pal[k] = DivRound((8 - k) * a0 + (k - 1) * a1, 7);
            }
            else
            {
                for (var k = 2; k < 6; k++)
                    pal[k] = DivRound((6 - k) * a0 + (k - 1) * a1, 5);
                pal[6] = -127;
                pal[7] = 127;
            }
            for (var k = 0; k < 8; k++)
                pal[k] = Math.Clamp((pal[k] + 127) * 255 / 254, 0, 255);
        }

        ulong bits = 0;
        for (var i = 0; i < 6; i++) bits |= ((ulong)src[2 + i]) << (i * 8);
        for (var i = 0; i < 16; i++)
            outValues[i] = (byte)pal[(int)((bits >> (i * 3)) & 7ul)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DivRound(int num, int den) =>
        num >= 0 ? (num + (den >> 1)) / den : (num - (den >> 1)) / den;

    // -------------------------------------------------------------------------
    // BC7 (Mode 6 Encoder + All 8 Modes Decoder)
    // -------------------------------------------------------------------------

    private static void EncodeBc7Mode6Block(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        Span<byte> bestIdx = stackalloc byte[16];
        int bestR0 = 0, bestR1 = 0, bestG0 = 0, bestG1 = 0, bestB0 = 0, bestB1 = 0, bestA0 = 0, bestA1 = 0;
        int bestP0 = 0, bestP1 = 0;

        var allOpaque = true;
        for (var i = 0; i < 16; i++)
        {
            if (block[i * 4 + 3] != 255) { allOpaque = false; break; }
        }
        var pMin = allOpaque ? 1 : 0;

        if (IsConstantBlock(block))
        {
            int r = block[0], g = block[1], b = block[2], a = block[3];
            var bestErr = int.MaxValue;
            for (var p = pMin; p < 2; p++)
            {
                var qr = Quant7WithP(r, p);
                var qg = Quant7WithP(g, p);
                var qb = Quant7WithP(b, p);
                var qa = Quant7WithP(a, p);
                int dr = r - ((qr << 1) | p), dg = g - ((qg << 1) | p), db = b - ((qb << 1) | p), da = a - ((qa << 1) | p);
                var err = dr * dr + dg * dg + db * db + da * da;
                if (err < bestErr)
                {
                    bestErr = err;
                    bestR0 = bestR1 = qr; bestG0 = bestG1 = qg; bestB0 = bestB1 = qb; bestA0 = bestA1 = qa;
                    bestP0 = bestP1 = p;
                }
            }
            bestIdx.Clear();
        }
        else
        {
            FindPrincipalEndpoints(block, includeAlpha: !allOpaque, skipTransparent: false, out var e0, out var e1);
            RefineEndpoints(block, ref e0, ref e1, Bc7Weights4, includeAlpha: !allOpaque);

            var bestErr = long.MaxValue;
            Span<byte> curIdx = stackalloc byte[16];
            int ir0 = Math.Clamp((int)MathF.Round(e0.X), 0, 255);
            int ig0 = Math.Clamp((int)MathF.Round(e0.Y), 0, 255);
            int ib0 = Math.Clamp((int)MathF.Round(e0.Z), 0, 255);
            int ia0 = allOpaque ? 255 : Math.Clamp((int)MathF.Round(e0.W), 0, 255);
            int ir1 = Math.Clamp((int)MathF.Round(e1.X), 0, 255);
            int ig1 = Math.Clamp((int)MathF.Round(e1.Y), 0, 255);
            int ib1 = Math.Clamp((int)MathF.Round(e1.Z), 0, 255);
            int ia1 = allOpaque ? 255 : Math.Clamp((int)MathF.Round(e1.W), 0, 255);

            var weights = Bc7Weights4;
            for (var p0 = pMin; p0 < 2; p0++)
            {
                var qr0 = Quant7WithP(ir0, p0); var qg0 = Quant7WithP(ig0, p0);
                var qb0 = Quant7WithP(ib0, p0); var qa0 = Quant7WithP(ia0, p0);
                int er0 = (qr0 << 1) | p0, eg0 = (qg0 << 1) | p0, eb0 = (qb0 << 1) | p0, ea0 = (qa0 << 1) | p0;
                for (var p1 = pMin; p1 < 2; p1++)
                {
                    var qr1 = Quant7WithP(ir1, p1); var qg1 = Quant7WithP(ig1, p1);
                    var qb1 = Quant7WithP(ib1, p1); var qa1 = Quant7WithP(ia1, p1);
                    int er1 = (qr1 << 1) | p1, eg1 = (qg1 << 1) | p1, eb1 = (qb1 << 1) | p1, ea1 = (qa1 << 1) | p1;

                    float dr = er1 - er0, dg = eg1 - eg0, db = eb1 - eb0, da = ea1 - ea0;
                    var invLen2 = dr * dr + dg * dg + db * db + da * da;
                    invLen2 = invLen2 > 1e-4f ? 15f / invLen2 : 0f;

                    long totalErr = 0;
                    for (var i = 0; i < 16; i++)
                    {
                        var o = i * 4;
                        int tr = block[o], tg = block[o + 1], tb = block[o + 2], ta = block[o + 3];
                        var proj = (int)MathF.Round(((tr - er0) * dr + (tg - eg0) * dg + (tb - eb0) * db + (ta - ea0) * da) * invLen2);
                        var kMin = Math.Clamp(proj - 1, 0, 15);
                        var kMax = Math.Clamp(proj + 1, 0, 15);
                        var pxErr = int.MaxValue;
                        var pxIdx = kMin;
                        for (var k = kMin; k <= kMax; k++)
                        {
                            var w = weights[k];
                            var iw = 64 - w;
                            int cr = tr - ((iw * er0 + w * er1 + 32) >> 6);
                            int cg = tg - ((iw * eg0 + w * eg1 + 32) >> 6);
                            int cb = tb - ((iw * eb0 + w * eb1 + 32) >> 6);
                            int ca = ta - ((iw * ea0 + w * ea1 + 32) >> 6);
                            var err = cr * cr + cg * cg + cb * cb + ca * ca;
                            if (err < pxErr) { pxErr = err; pxIdx = k; }
                        }
                        totalErr += pxErr;
                        curIdx[i] = (byte)pxIdx;
                    }
                    if (totalErr < bestErr)
                    {
                        bestErr = totalErr;
                        bestR0 = qr0; bestG0 = qg0; bestB0 = qb0; bestA0 = qa0; bestP0 = p0;
                        bestR1 = qr1; bestG1 = qg1; bestB1 = qb1; bestA1 = qa1; bestP1 = p1;
                        curIdx.CopyTo(bestIdx);
                    }
                }
            }
        }

        // Enforce texel 0 anchor MSB == 0 by swapping endpoints and flipping indices if needed.
        if (bestIdx[0] >= 8)
        {
            (bestR0, bestR1) = (bestR1, bestR0);
            (bestG0, bestG1) = (bestG1, bestG0);
            (bestB0, bestB1) = (bestB1, bestB0);
            (bestA0, bestA1) = (bestA1, bestA0);
            (bestP0, bestP1) = (bestP1, bestP0);
            for (var i = 0; i < 16; i++) bestIdx[i] = (byte)(15 - bestIdx[i]);
        }

        // Pack 128-bit Mode 6 block: 7 mode bits + 8*7 endpoint bits + 2 p-bits + 3 anchor + 15*4 indices = 128 bits.
        var bw = new BitWriter128();
        bw.Write(0b1000000u, 7);
        bw.Write((uint)bestR0, 7); bw.Write((uint)bestR1, 7);
        bw.Write((uint)bestG0, 7); bw.Write((uint)bestG1, 7);
        bw.Write((uint)bestB0, 7); bw.Write((uint)bestB1, 7);
        bw.Write((uint)bestA0, 7); bw.Write((uint)bestA1, 7);
        bw.Write((uint)bestP0, 1); bw.Write((uint)bestP1, 1);
        bw.Write(bestIdx[0], 3);
        for (var i = 1; i < 16; i++) bw.Write(bestIdx[i], 4);
        bw.CopyTo(dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Quant7WithP(int v, int p) => Math.Clamp((v - p + 1) >> 1, 0, 127);

    private static void RefineEndpoints(
        ReadOnlySpan<byte> block,
        ref Vector4 e0,
        ref Vector4 e1,
        ReadOnlySpan<byte> weights,
        bool includeAlpha)
    {
        var maxIdx = weights.Length - 1;
        var dir = e1 - e0;
        if (!includeAlpha) dir.W = 0f;
        var len2 = dir.LengthSquared();
        if (len2 < 1e-4f) return;

        float a2 = 0f, ab = 0f, b2 = 0f;
        Vector4 ax = Vector4.Zero, bx = Vector4.Zero;
        for (var i = 0; i < 16; i++)
        {
            var o = i * 4;
            var p = new Vector4(block[o], block[o + 1], block[o + 2], includeAlpha ? block[o + 3] : 255f);
            var t = Math.Clamp(Vector4.Dot(p - e0, dir) / len2, 0f, 1f);
            var k = Math.Clamp((int)MathF.Round(t * maxIdx), 0, maxIdx);
            var w = weights[k] * (1f / 64f);
            var iw = 1f - w;
            a2 += iw * iw;
            ab += iw * w;
            b2 += w * w;
            ax += iw * p;
            bx += w * p;
        }
        var det = a2 * b2 - ab * ab;
        if (MathF.Abs(det) < 1e-5f) return;
        var invDet = 1f / det;
        e0 = Vector4.Clamp((b2 * ax - ab * bx) * invDet, Vector4.Zero, new Vector4(255f));
        e1 = Vector4.Clamp((a2 * bx - ab * ax) * invDet, Vector4.Zero, new Vector4(255f));
    }

    private static void DecodeBc7Block(ReadOnlySpan<byte> src, Span<byte> block)
    {
        var lo = BinaryPrimitives.ReadUInt64LittleEndian(src[..8]);
        var hi = BinaryPrimitives.ReadUInt64LittleEndian(src[8..16]);
        var modeByte = (byte)(lo & 0xFFu);
        if (modeByte == 0)
        {
            block.Clear();
            return;
        }

        var modeIdx = BitOperations.TrailingZeroCount(modeByte);
        var m = Bc7Modes[modeIdx];
        var br = new BitReader128(lo, hi, modeIdx + 1);

        var partition = m.PartitionBits > 0 ? (int)br.Read(m.PartitionBits) : 0;
        var rotation = m.RotationBits > 0 ? (int)br.Read(m.RotationBits) : 0;
        var isb = m.IndexSelBits > 0 ? (int)br.Read(m.IndexSelBits) : 0;

        var epCount = m.Subsets * 2;
        Span<int> r = stackalloc int[6];
        Span<int> g = stackalloc int[6];
        Span<int> b = stackalloc int[6];
        Span<int> a = stackalloc int[6];

        for (var i = 0; i < epCount; i++) r[i] = (int)br.Read(m.ColorBits);
        for (var i = 0; i < epCount; i++) g[i] = (int)br.Read(m.ColorBits);
        for (var i = 0; i < epCount; i++) b[i] = (int)br.Read(m.ColorBits);
        if (m.AlphaBits > 0)
        {
            for (var i = 0; i < epCount; i++) a[i] = (int)br.Read(m.AlphaBits);
        }

        var colorWidth = m.ColorBits;
        var alphaWidth = m.AlphaBits;
        if (m.Epb > 0)
        {
            for (var i = 0; i < epCount; i++)
            {
                var p = (int)br.Read(1);
                r[i] = (r[i] << 1) | p;
                g[i] = (g[i] << 1) | p;
                b[i] = (b[i] << 1) | p;
                if (m.AlphaBits > 0) a[i] = (a[i] << 1) | p;
            }
            colorWidth++;
            if (m.AlphaBits > 0) alphaWidth++;
        }
        else if (m.Spb > 0)
        {
            for (var s = 0; s < m.Subsets; s++)
            {
                var p = (int)br.Read(1);
                var i0 = s * 2;
                var i1 = i0 + 1;
                r[i0] = (r[i0] << 1) | p; r[i1] = (r[i1] << 1) | p;
                g[i0] = (g[i0] << 1) | p; g[i1] = (g[i1] << 1) | p;
                b[i0] = (b[i0] << 1) | p; b[i1] = (b[i1] << 1) | p;
            }
            colorWidth++;
        }

        for (var i = 0; i < epCount; i++)
        {
            r[i] = ExpandTo8(r[i], colorWidth);
            g[i] = ExpandTo8(g[i], colorWidth);
            b[i] = ExpandTo8(b[i], colorWidth);
            a[i] = m.AlphaBits > 0 ? ExpandTo8(a[i], alphaWidth) : 255;
        }

        var anchor1 = m.Subsets == 2 ? Bc7Anchor2[partition] : (m.Subsets == 3 ? Bc7Anchor3A[partition] : -1);
        var anchor2 = m.Subsets == 3 ? Bc7Anchor3B[partition] : -1;

        Span<int> idx1 = stackalloc int[16];
        for (var i = 0; i < 16; i++)
        {
            var isAnchor = i == 0 || i == anchor1 || i == anchor2;
            idx1[i] = (int)br.Read(isAnchor ? m.IdxBits - 1 : m.IdxBits);
        }

        Span<int> idx2 = stackalloc int[16];
        if (m.Idx2Bits > 0)
        {
            for (var i = 0; i < 16; i++)
                idx2[i] = (int)br.Read(i == 0 ? m.Idx2Bits - 1 : m.Idx2Bits);
        }

        var p2 = m.Subsets == 2 ? Bc7Partition2[partition] : (ushort)0;
        var p3 = m.Subsets == 3 ? Bc7Partition3[partition] : 0u;
        var w1 = WeightsForBits(m.IdxBits);
        var w2 = m.Idx2Bits > 0 ? WeightsForBits(m.Idx2Bits) : w1;

        for (var i = 0; i < 16; i++)
        {
            var subset = m.Subsets switch
            {
                1 => 0,
                2 => (p2 >> i) & 1,
                _ => (int)((p3 >> (i * 2)) & 3u),
            };
            var e0 = subset * 2;
            var e1 = e0 + 1;

            int wc, wa;
            if (m.Idx2Bits == 0)
            {
                wc = wa = w1[idx1[i]];
            }
            else if (isb == 0)
            {
                wc = w1[idx1[i]];
                wa = w2[idx2[i]];
            }
            else
            {
                wc = w2[idx2[i]];
                wa = w1[idx1[i]];
            }

            var pr = (byte)(((64 - wc) * r[e0] + wc * r[e1] + 32) >> 6);
            var pg = (byte)(((64 - wc) * g[e0] + wc * g[e1] + 32) >> 6);
            var pb = (byte)(((64 - wc) * b[e0] + wc * b[e1] + 32) >> 6);
            var pa = (byte)(((64 - wa) * a[e0] + wa * a[e1] + 32) >> 6);

            switch (rotation)
            {
                case 1: (pr, pa) = (pa, pr); break;
                case 2: (pg, pa) = (pa, pg); break;
                case 3: (pb, pa) = (pa, pb); break;
            }

            var o = i * 4;
            block[o] = pr;
            block[o + 1] = pg;
            block[o + 2] = pb;
            block[o + 3] = pa;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExpandTo8(int val, int bits) => (val << (8 - bits)) | (val >> (2 * bits - 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> WeightsForBits(int bits) => bits switch
    {
        2 => Bc7Weights2,
        3 => Bc7Weights3,
        _ => Bc7Weights4,
    };

    // -------------------------------------------------------------------------
    // ASTC 4x4 (Void-Extent + Single-Partition LDR Encoder & Decoder)
    // -------------------------------------------------------------------------

    // shortcut: ASTC 4x4 decoder supports Void-Extent and single-partition non-dual-plane LDR CEMs (0,1,4,5,6,8,9,10,12,13);
    // upgrade if multi-partition, dual-plane, or HDR ASTC assets are imported.
    private static void EncodeAstc4x4Block(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        if (IsConstantBlock(block))
        {
            // 2D Void-Extent solid block: bits[0..8]=0x1FC, D=0, bits[10..11]=11, extents=all 1s.
            BinaryPrimitives.WriteUInt64LittleEndian(dst[..8], 0xFFFF_FFFF_FFFF_FDFCul);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[8..10], (ushort)((block[0] << 8) | block[0]));
            BinaryPrimitives.WriteUInt16LittleEndian(dst[10..12], (ushort)((block[1] << 8) | block[1]));
            BinaryPrimitives.WriteUInt16LittleEndian(dst[12..14], (ushort)((block[2] << 8) | block[2]));
            BinaryPrimitives.WriteUInt16LittleEndian(dst[14..16], (ushort)((block[3] << 8) | block[3]));
            return;
        }

        var opaque = true;
        for (var i = 0; i < 16; i++)
        {
            if (block[i * 4 + 3] != 255) { opaque = false; break; }
        }

        if (opaque)
        {
            // 4x4 3-bit weights (block mode 0x053, 48 bits) + 1 partition + CEM 8 (LDR RGB Direct, 6 x 8-bit endpoints = 48 <= 63 bits).
            FindPrincipalEndpoints(block, includeAlpha: false, skipTransparent: false, out var e0, out var e1);
            RefineEndpoints(block, ref e0, ref e1, Bc7Weights3, includeAlpha: false);
            int r0 = Math.Clamp((int)MathF.Round(e0.X), 0, 255);
            int g0 = Math.Clamp((int)MathF.Round(e0.Y), 0, 255);
            int b0 = Math.Clamp((int)MathF.Round(e0.Z), 0, 255);
            int r1 = Math.Clamp((int)MathF.Round(e1.X), 0, 255);
            int g1 = Math.Clamp((int)MathF.Round(e1.Y), 0, 255);
            int b1 = Math.Clamp((int)MathF.Round(e1.Z), 0, 255);
            // CEM 8 uses blue-contraction when (r1+g1+b1) < (r0+g0+b0); enforce s1 >= s0 for direct mode.
            if (r1 + g1 + b1 < r0 + g0 + b0)
                (r0, g0, b0, r1, g1, b1) = (r1, g1, b1, r0, g0, b0);

            var weights = Bc7Weights3;
            Span<int> qWeights = stackalloc int[16];
            for (var i = 0; i < 16; i++)
            {
                var o = i * 4;
                int tr = block[o], tg = block[o + 1], tb = block[o + 2];
                var bestErr = int.MaxValue;
                var bestK = 0;
                for (var k = 0; k < 8; k++)
                {
                    var w = weights[k];
                    var iw = 64 - w;
                    int dr = tr - ((iw * r0 + w * r1 + 32) >> 6);
                    int dg = tg - ((iw * g0 + w * g1 + 32) >> 6);
                    int db = tb - ((iw * b0 + w * b1 + 32) >> 6);
                    var err = dr * dr + dg * dg + db * db;
                    if (err < bestErr) { bestErr = err; bestK = k; }
                }
                qWeights[i] = bestK;
            }

            var bw = new BitWriter128();
            bw.Write(0x053u, 11); // 4x4 grid, 3-bit weights (range 0..7)
            bw.Write(0u, 2);      // 1 partition
            bw.Write(8u, 4);      // CEM 8: LDR RGB Direct
            bw.Write((uint)r0, 8); bw.Write((uint)r1, 8);
            bw.Write((uint)g0, 8); bw.Write((uint)g1, 8);
            bw.Write((uint)b0, 8); bw.Write((uint)b1, 8);
            WriteAstcReversedWeights(ref bw, qWeights, bitsPerWeight: 3);
            bw.CopyTo(dst);
        }
        else
        {
            // 4x4 2-bit weights (block mode 0x042, 32 bits) + 1 partition + CEM 12 (LDR RGBA Direct, 8 x 8-bit endpoints = 64 <= 79 bits).
            FindPrincipalEndpoints(block, includeAlpha: true, skipTransparent: false, out var e0, out var e1);
            RefineEndpoints(block, ref e0, ref e1, Bc7Weights2, includeAlpha: true);
            int r0 = Math.Clamp((int)MathF.Round(e0.X), 0, 255);
            int g0 = Math.Clamp((int)MathF.Round(e0.Y), 0, 255);
            int b0 = Math.Clamp((int)MathF.Round(e0.Z), 0, 255);
            int a0 = Math.Clamp((int)MathF.Round(e0.W), 0, 255);
            int r1 = Math.Clamp((int)MathF.Round(e1.X), 0, 255);
            int g1 = Math.Clamp((int)MathF.Round(e1.Y), 0, 255);
            int b1 = Math.Clamp((int)MathF.Round(e1.Z), 0, 255);
            int a1 = Math.Clamp((int)MathF.Round(e1.W), 0, 255);
            if (r1 + g1 + b1 < r0 + g0 + b0)
                (r0, g0, b0, a0, r1, g1, b1, a1) = (r1, g1, b1, a1, r0, g0, b0, a0);

            var weights = Bc7Weights2;
            Span<int> qWeights = stackalloc int[16];
            for (var i = 0; i < 16; i++)
            {
                var o = i * 4;
                int tr = block[o], tg = block[o + 1], tb = block[o + 2], ta = block[o + 3];
                var bestErr = int.MaxValue;
                var bestK = 0;
                for (var k = 0; k < 4; k++)
                {
                    var w = weights[k];
                    var iw = 64 - w;
                    int dr = tr - ((iw * r0 + w * r1 + 32) >> 6);
                    int dg = tg - ((iw * g0 + w * g1 + 32) >> 6);
                    int db = tb - ((iw * b0 + w * b1 + 32) >> 6);
                    int da = ta - ((iw * a0 + w * a1 + 32) >> 6);
                    var err = dr * dr + dg * dg + db * db + da * da;
                    if (err < bestErr) { bestErr = err; bestK = k; }
                }
                qWeights[i] = bestK;
            }

            var bw = new BitWriter128();
            bw.Write(0x042u, 11); // 4x4 grid, 2-bit weights (range 0..3)
            bw.Write(0u, 2);      // 1 partition
            bw.Write(12u, 4);     // CEM 12: LDR RGBA Direct
            bw.Write((uint)r0, 8); bw.Write((uint)r1, 8);
            bw.Write((uint)g0, 8); bw.Write((uint)g1, 8);
            bw.Write((uint)b0, 8); bw.Write((uint)b1, 8);
            bw.Write((uint)a0, 8); bw.Write((uint)a1, 8);
            WriteAstcReversedWeights(ref bw, qWeights, bitsPerWeight: 2);
            bw.CopyTo(dst);
        }
    }

    private static void WriteAstcReversedWeights(ref BitWriter128 bw, ReadOnlySpan<int> weights, int bitsPerWeight)
    {
        var bitIdx = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            var w = weights[i];
            for (var b = 0; b < bitsPerWeight; b++)
            {
                if (((w >> b) & 1) != 0)
                    bw.SetBit(127 - bitIdx);
                bitIdx++;
            }
        }
    }

    // BISE range descriptors: (MaxVal, Trits, Quints, Bits) for ASTC ranges 0..20.
    private readonly record struct AstcBiseRange(int MaxVal, int Trits, int Quints, int Bits);

    private static readonly AstcBiseRange[] AstcRanges =
    [
        new(1, 0, 0, 1),   // 0
        new(2, 1, 0, 0),   // 1
        new(3, 0, 0, 2),   // 2
        new(4, 0, 1, 0),   // 3
        new(5, 1, 0, 1),   // 4
        new(7, 0, 0, 3),   // 5
        new(9, 0, 1, 1),   // 6
        new(11, 1, 0, 2),  // 7
        new(15, 0, 0, 4),  // 8
        new(19, 0, 1, 2),  // 9
        new(23, 1, 0, 3),  // 10
        new(31, 0, 0, 5),  // 11
        new(39, 0, 1, 3),  // 12
        new(47, 1, 0, 4),  // 13
        new(63, 0, 0, 6),  // 14
        new(79, 0, 1, 4),  // 15
        new(95, 1, 0, 5),  // 16
        new(127, 0, 0, 7), // 17
        new(159, 0, 1, 5), // 18
        new(191, 1, 0, 6), // 19
        new(255, 0, 0, 8), // 20
    ];

    private static int BiseBitCount(int count, AstcBiseRange r)
    {
        var extra = r.Trits > 0 ? (count * 8 + 4) / 5 : r.Quints > 0 ? (count * 7 + 2) / 3 : 0;
        return count * r.Bits + extra;
    }

    private static void DecodeAstc4x4Block(ReadOnlySpan<byte> src, Span<byte> block)
    {
        var lo = BinaryPrimitives.ReadUInt64LittleEndian(src[..8]);
        var hi = BinaryPrimitives.ReadUInt64LittleEndian(src[8..16]);

        // Void-Extent block: bits [8:0] == 0b111111100 (0x1FC).
        if ((lo & 0x1FFul) == 0x1FCul)
        {
            if (((lo >> 9) & 1ul) != 0)
                throw new InvalidDataException("3D ASTC Void-Extent blocks are not supported.");
            var r = (byte)(BinaryPrimitives.ReadUInt16LittleEndian(src[8..10]) >> 8);
            var g = (byte)(BinaryPrimitives.ReadUInt16LittleEndian(src[10..12]) >> 8);
            var b = (byte)(BinaryPrimitives.ReadUInt16LittleEndian(src[12..14]) >> 8);
            var a = (byte)(BinaryPrimitives.ReadUInt16LittleEndian(src[14..16]) >> 8);
            for (var i = 0; i < 16; i++)
            {
                var o = i * 4;
                block[o] = r; block[o + 1] = g; block[o + 2] = b; block[o + 3] = a;
            }
            return;
        }

        var mode = (int)(lo & 0x7FFul);
        if (!TryParseAstc2dBlockMode(mode, out var gw, out var gh, out var weightRangeIdx, out var dualPlane))
            throw new InvalidDataException($"Invalid ASTC 4x4 block mode 0x{mode:X3}.");
        if (dualPlane)
            throw new InvalidDataException("Dual-plane ASTC 4x4 blocks are not supported.");
        if (gw > 4 || gh > 4)
            throw new InvalidDataException($"ASTC 4x4 weight grid {gw}x{gh} exceeds block dimensions.");

        var partBits = (int)((lo >> 11) & 3ul);
        if (partBits != 0)
            throw new InvalidDataException($"Multi-partition ASTC 4x4 blocks ({partBits + 1} partitions) are not supported.");

        var cem = (int)((lo >> 13) & 0xFul);
        var endpointValuesCount = ((cem >> 2) + 1) * 2;

        var weightCount = gw * gh;
        var weightRange = AstcRanges[weightRangeIdx];
        var weightBitCount = BiseBitCount(weightCount, weightRange);
        if (weightBitCount is < 24 or > 96)
            throw new InvalidDataException($"ASTC 4x4 weight stream length {weightBitCount} is out of valid range.");

        var availEndpointBits = 128 - 17 - weightBitCount;
        var epRangeIdx = -1;
        for (var idx = AstcRanges.Length - 1; idx >= 4; idx--) // color endpoints start at range 0..5 (index 4)
        {
            if (BiseBitCount(endpointValuesCount, AstcRanges[idx]) <= availEndpointBits)
            {
                epRangeIdx = idx;
                break;
            }
        }
        if (epRangeIdx < 0)
            throw new InvalidDataException("ASTC 4x4 block has insufficient bits for color endpoints.");

        // Decode reversed weight stream from bit 127 downwards.
        var revLo = ReverseBits64(hi);
        var revHi = ReverseBits64(lo);
        Span<int> rawWeights = stackalloc int[16];
        DecodeBise(revLo, revHi, 0, weightCount, weightRange, rawWeights);
        Span<int> gridWeights = stackalloc int[16];
        for (var i = 0; i < weightCount; i++)
            gridWeights[i] = UnquantizeAstcWeight(rawWeights[i], weightRangeIdx);

        Span<int> texelWeights = stackalloc int[16];
        if (gw == 4 && gh == 4)
        {
            gridWeights[..16].CopyTo(texelWeights);
        }
        else
        {
            InfillAstcWeights(gridWeights, gw, gh, texelWeights);
        }

        // Decode color endpoint integers starting at bit 17.
        Span<int> rawEndpoints = stackalloc int[8];
        DecodeBise(lo, hi, 17, endpointValuesCount, AstcRanges[epRangeIdx], rawEndpoints);
        Span<int> v = stackalloc int[8];
        for (var i = 0; i < endpointValuesCount; i++)
            v[i] = UnquantizeAstcColor(rawEndpoints[i], epRangeIdx);

        DecodeAstcLdrEndpoints(cem, v, out int r0, out int g0, out int b0, out int a0, out int r1, out int g1, out int b1, out int a1);

        for (var i = 0; i < 16; i++)
        {
            var w = texelWeights[i];
            var iw = 64 - w;
            var o = i * 4;
            block[o] = (byte)(((iw * r0 + w * r1 + 32) >> 6));
            block[o + 1] = (byte)(((iw * g0 + w * g1 + 32) >> 6));
            block[o + 2] = (byte)(((iw * b0 + w * b1 + 32) >> 6));
            block[o + 3] = (byte)(((iw * a0 + w * a1 + 32) >> 6));
        }
    }

    private static bool TryParseAstc2dBlockMode(int mode, out int gw, out int gh, out int rangeIdx, out bool dualPlane)
    {
        gw = gh = rangeIdx = 0;
        dualPlane = ((mode >> 10) & 1) != 0;
        var h = (mode >> 9) & 1;
        var r = 0;
        if ((mode & 3) == 0)
        {
            var r21 = (mode >> 2) & 3;
            if (r21 == 0) return false;
            r = (r21 << 1) | ((mode >> 4) & 1);
            var a = (mode >> 5) & 3;
            var b = (mode >> 7) & 3;
            switch (b)
            {
                case 0: gw = 12; gh = a + 2; break;
                case 1: gw = a + 2; gh = 12; break;
                case 2: gw = a + 6; gh = ((mode >> 9) & 3) + 6; dualPlane = false; h = 0; break;
                case 3:
                    if (a == 0) { gw = 6; gh = 10; }
                    else if (a == 1) { gw = 10; gh = 6; }
                    else return false;
                    break;
            }
        }
        else
        {
            r = ((mode & 3) << 1) | ((mode >> 4) & 1);
            var a = (mode >> 5) & 3;
            var b = (mode >> 7) & 3;
            switch ((mode >> 2) & 3)
            {
                case 0: gw = b + 4; gh = a + 2; break;
                case 1: gw = b + 8; gh = a + 2; break;
                case 2: gw = a + 2; gh = b + 8; break;
                case 3:
                    if ((b & 2) == 0) { gw = a + 2; gh = (b & 1) + 6; }
                    else { gw = (b & 1) + 2; gh = a + 2; }
                    break;
            }
        }
        if (r < 2) return false;
        // Map (H, R in 2..7) to AstcRanges index (0..11).
        rangeIdx = h == 0 ? (r - 2) : (r + 4);
        return true;
    }

    private static void DecodeBise(ulong lo, ulong hi, int bitOffset, int count, AstcBiseRange r, Span<int> output)
    {
        var br = new BitReader128(lo, hi, bitOffset);
        if (r.Trits == 0 && r.Quints == 0)
        {
            for (var i = 0; i < count; i++) output[i] = (int)br.Read(r.Bits);
            return;
        }
        if (r.Trits > 0)
        {
            Span<int> m = stackalloc int[5];
            Span<int> t = stackalloc int[5];
            for (var i = 0; i < count; i += 5)
            {
                var n = Math.Min(5, count - i);
                int T = 0;
                m[0] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0;
                T |= (int)br.Read(2);
                if (n > 1) { m[1] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; T |= (int)br.Read(2) << 2; }
                if (n > 2) { m[2] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; T |= (int)br.Read(1) << 4; }
                if (n > 3) { m[3] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; T |= (int)br.Read(2) << 5; }
                if (n > 4) { m[4] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; T |= (int)br.Read(1) << 7; }
                Unpack5Trits(T, t);
                for (var k = 0; k < n; k++) output[i + k] = (t[k] << r.Bits) | m[k];
            }
            return;
        }
        {
            Span<int> m = stackalloc int[3];
            Span<int> q = stackalloc int[3];
            for (var i = 0; i < count; i += 3)
            {
                var n = Math.Min(3, count - i);
                int Q = 0;
                m[0] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0;
                Q |= (int)br.Read(3);
                if (n > 1) { m[1] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; Q |= (int)br.Read(2) << 3; }
                if (n > 2) { m[2] = r.Bits > 0 ? (int)br.Read(r.Bits) : 0; Q |= (int)br.Read(2) << 5; }
                Unpack3Quints(Q, q);
                for (var k = 0; k < n; k++) output[i + k] = (q[k] << r.Bits) | m[k];
            }
        }
    }

    private static void Unpack5Trits(int T, Span<int> t)
    {
        int C;
        if (((T >> 2) & 7) == 7)
        {
            C = (((T >> 5) & 7) << 2) | (T & 3);
            t[4] = 2;
            t[3] = 2;
        }
        else
        {
            C = T & 0x1F;
            if (((T >> 5) & 3) == 3) { t[4] = 2; t[3] = (T >> 7) & 1; }
            else { t[4] = (T >> 7) & 1; t[3] = (T >> 5) & 3; }
        }
        if ((C & 3) == 3)
        {
            t[2] = 2;
            t[1] = (C >> 4) & 1;
            var c3 = (C >> 3) & 1;
            var c2 = (C >> 2) & 1;
            t[0] = (c3 << 1) | (c2 & (1 - c3));
        }
        else if (((C >> 2) & 3) == 3)
        {
            t[2] = 2;
            t[1] = 2;
            t[0] = C & 3;
        }
        else
        {
            t[2] = (C >> 4) & 1;
            t[1] = (C >> 2) & 3;
            var c1 = (C >> 1) & 1;
            var c0 = C & 1;
            t[0] = (c1 << 1) | (c0 & (1 - c1));
        }
    }

    private static void Unpack3Quints(int Q, Span<int> q)
    {
        if (((Q >> 1) & 3) == 3 && ((Q >> 5) & 3) == 0)
        {
            var q0b = Q & 1;
            var inv = 1 - q0b;
            q[2] = (q0b << 2) | ((((Q >> 4) & 1) & inv) << 1) | (((Q >> 3) & 1) & inv);
            q[1] = 4;
            q[0] = 4;
            return;
        }
        int C;
        if (((Q >> 1) & 3) == 3)
        {
            q[2] = 4;
            C = (((Q >> 3) & 3) << 3) | ((((~Q) >> 5) & 3) << 1) | (Q & 1);
        }
        else
        {
            q[2] = (Q >> 5) & 3;
            C = Q & 0x1F;
        }
        if ((C & 7) == 5)
        {
            q[1] = 4;
            q[0] = (C >> 3) & 3;
        }
        else
        {
            q[1] = (C >> 3) & 3;
            q[0] = C & 7;
        }
    }

    private static int UnquantizeAstcWeight(int q, int rangeIdx)
    {
        int uq = rangeIdx switch
        {
            0 => q != 0 ? 63 : 0,
            1 => q * 32,
            2 => (q << 4) | (q << 2) | q,
            3 => q * 16,
            4 => UnquantTritQuintWeight(q, bits: 1, c: 50, isTrit: true),
            5 => (q << 3) | q,
            6 => UnquantTritQuintWeight(q, bits: 1, c: 28, isTrit: false),
            7 => UnquantTritQuintWeight(q, bits: 2, c: 23, isTrit: true),
            8 => (q << 2) | (q >> 2),
            9 => UnquantTritQuintWeight(q, bits: 2, c: 13, isTrit: false),
            10 => UnquantTritQuintWeight(q, bits: 3, c: 11, isTrit: true),
            11 => (q << 1) | (q >> 4),
            _ => 0,
        };
        if (rangeIdx is 1 or 3) return uq;
        return uq > 32 ? uq + 1 : uq;
    }

    private static int UnquantTritQuintWeight(int q, int bits, int c, bool isTrit)
    {
        var d = q >> bits;
        var a = (q & 1) != 0 ? 0x7F : 0;
        var b = bits switch
        {
            1 => 0,
            2 => isTrit ? (((q >> 1) & 1) * 0x45) : (((q >> 1) & 1) * 0x42),
            3 when isTrit => ((q >> 1) & 3) * 0x21,
            _ => 0,
        };
        var t = (d * c + b) ^ a;
        return (a & 0x20) | (t >> 2);
    }

    private static int UnquantizeAstcColor(int q, int rangeIdx)
    {
        var r = AstcRanges[rangeIdx];
        if (r.Trits == 0 && r.Quints == 0)
        {
            return r.Bits switch
            {
                8 => q,
                7 => (q << 1) | (q >> 6),
                6 => (q << 2) | (q >> 4),
                5 => (q << 3) | (q >> 2),
                4 => (q << 4) | q,
                3 => (q << 5) | (q << 2) | (q >> 1),
                _ => q,
            };
        }
        // Standard ASTC trit/quint color unquantization.
        var bits = r.Bits;
        var d = q >> bits;
        var a = (q & 1) != 0 ? 0x1FF : 0;
        var c = rangeIdx switch
        {
            4 => 204, 6 => 113, 7 => 93, 9 => 54, 10 => 44, 12 => 26,
            13 => 22, 15 => 13, 16 => 11, 18 => 6, 19 => 5, _ => 0,
        };
        var b = 0;
        if (bits >= 2)
        {
            var top = (q >> 1) & ((1 << (bits - 1)) - 1);
            b = rangeIdx switch
            {
                7 => (top << 8) | (top << 4) | (top << 2) | (top << 1),
                9 => (top << 8) | (top << 3) | (top << 2),
                10 => (top << 7) | (top << 2) | top,
                12 => (top << 7) | (top << 1) | (top >> 1),
                13 => (top << 6) | top,
                15 => (top << 6) | (top >> 1),
                16 => (top << 5) | (top >> 2),
                18 => (top << 5) | (top >> 3),
                19 => (top << 4) | (top >> 4),
                _ => 0,
            };
        }
        var t = (d * c + b) ^ a;
        return (a & 0x80) | (t >> 2);
    }

    private static void InfillAstcWeights(ReadOnlySpan<int> grid, int gw, int gh, Span<int> outWeights)
    {
        var ds = (1024 + 2) / 3;
        var dt = (1024 + 2) / 3;
        for (var y = 0; y < 4; y++)
        {
            var ct = y * dt;
            var gsY = (ct * (gh - 1) + 32) >> 6;
            var j = gsY >> 4;
            var ft = gsY & 15;
            var j1 = Math.Min(j + 1, gh - 1);
            for (var x = 0; x < 4; x++)
            {
                var cs = x * ds;
                var gsX = (cs * (gw - 1) + 32) >> 6;
                var i = gsX >> 4;
                var fs = gsX & 15;
                var i1 = Math.Min(i + 1, gw - 1);
                var w11 = (fs * ft + 8) >> 4;
                var w10 = ft - w11;
                var w01 = fs - w11;
                var w00 = 16 - fs - ft + w11;
                var p00 = grid[j * gw + i];
                var p01 = grid[j * gw + i1];
                var p10 = grid[j1 * gw + i];
                var p11 = grid[j1 * gw + i1];
                outWeights[y * 4 + x] = (p00 * w00 + p01 * w01 + p10 * w10 + p11 * w11 + 8) >> 4;
            }
        }
    }

    private static void DecodeAstcLdrEndpoints(
        int cem,
        ReadOnlySpan<int> v,
        out int r0, out int g0, out int b0, out int a0,
        out int r1, out int g1, out int b1, out int a1)
    {
        static void BitTransferSigned(ref int a, ref int b)
        {
            b >>= 1;
            b |= a & 0x80;
            a >>= 1;
            a &= 0x3F;
            if ((a & 0x20) != 0) a -= 0x40;
        }
        static int Clamp8(int x) => Math.Clamp(x, 0, 255);

        switch (cem)
        {
            case 0: // LDR Luminance Direct
                r0 = g0 = b0 = v[0]; a0 = 255;
                r1 = g1 = b1 = v[1]; a1 = 255;
                break;
            case 1: // LDR Luminance Base+Offset
            {
                var l0 = (v[0] >> 2) | (v[1] & 0xC0);
                var l1 = Math.Min(l0 + (v[1] & 0x3F), 255);
                r0 = g0 = b0 = l0; a0 = 255;
                r1 = g1 = b1 = l1; a1 = 255;
                break;
            }
            case 4: // LDR Luminance+Alpha Direct
                r0 = g0 = b0 = v[0]; a0 = v[2];
                r1 = g1 = b1 = v[1]; a1 = v[3];
                break;
            case 5: // LDR Luminance+Alpha Base+Offset
            {
                int v0 = v[0], v1 = v[1], v2 = v[2], v3 = v[3];
                BitTransferSigned(ref v1, ref v0);
                BitTransferSigned(ref v3, ref v2);
                r0 = g0 = b0 = Clamp8(v0); a0 = Clamp8(v2);
                r1 = g1 = b1 = Clamp8(v0 + v1); a1 = Clamp8(v2 + v3);
                break;
            }
            case 6: // LDR RGB Base+Scale
                r0 = (v[0] * v[3]) >> 8; g0 = (v[1] * v[3]) >> 8; b0 = (v[2] * v[3]) >> 8; a0 = 255;
                r1 = v[0]; g1 = v[1]; b1 = v[2]; a1 = 255;
                break;
            case 8: // LDR RGB Direct
                if (v[1] + v[3] + v[5] >= v[0] + v[2] + v[4])
                {
                    r0 = v[0]; g0 = v[2]; b0 = v[4]; a0 = 255;
                    r1 = v[1]; g1 = v[3]; b1 = v[5]; a1 = 255;
                }
                else
                {
                    r0 = (v[1] + v[5]) >> 1; g0 = (v[3] + v[5]) >> 1; b0 = v[5]; a0 = 255;
                    r1 = (v[0] + v[4]) >> 1; g1 = (v[2] + v[4]) >> 1; b1 = v[4]; a1 = 255;
                }
                break;
            case 9: // LDR RGB Base+Offset
            {
                int v0 = v[0], v1 = v[1], v2 = v[2], v3 = v[3], v4 = v[4], v5 = v[5];
                BitTransferSigned(ref v1, ref v0);
                BitTransferSigned(ref v3, ref v2);
                BitTransferSigned(ref v5, ref v4);
                if (v1 + v3 + v5 >= 0)
                {
                    r0 = Clamp8(v0); g0 = Clamp8(v2); b0 = Clamp8(v4); a0 = 255;
                    r1 = Clamp8(v0 + v1); g1 = Clamp8(v2 + v3); b1 = Clamp8(v4 + v5); a1 = 255;
                }
                else
                {
                    r0 = Clamp8((v0 + v1 + v4 + v5) >> 1); g0 = Clamp8((v2 + v3 + v4 + v5) >> 1); b0 = Clamp8(v4 + v5); a0 = 255;
                    r1 = Clamp8((v0 + v4) >> 1); g1 = Clamp8((v2 + v4) >> 1); b1 = Clamp8(v4); a1 = 255;
                }
                break;
            }
            case 10: // LDR RGB Base+Scale plus Two A
                r0 = (v[0] * v[3]) >> 8; g0 = (v[1] * v[3]) >> 8; b0 = (v[2] * v[3]) >> 8; a0 = v[4];
                r1 = v[0]; g1 = v[1]; b1 = v[2]; a1 = v[5];
                break;
            case 12: // LDR RGBA Direct
                if (v[1] + v[3] + v[5] >= v[0] + v[2] + v[4])
                {
                    r0 = v[0]; g0 = v[2]; b0 = v[4]; a0 = v[6];
                    r1 = v[1]; g1 = v[3]; b1 = v[5]; a1 = v[7];
                }
                else
                {
                    r0 = (v[1] + v[5]) >> 1; g0 = (v[3] + v[5]) >> 1; b0 = v[5]; a0 = v[7];
                    r1 = (v[0] + v[4]) >> 1; g1 = (v[2] + v[4]) >> 1; b1 = v[4]; a1 = v[6];
                }
                break;
            case 13: // LDR RGBA Base+Offset
            {
                int v0 = v[0], v1 = v[1], v2 = v[2], v3 = v[3], v4 = v[4], v5 = v[5], v6 = v[6], v7 = v[7];
                BitTransferSigned(ref v1, ref v0);
                BitTransferSigned(ref v3, ref v2);
                BitTransferSigned(ref v5, ref v4);
                BitTransferSigned(ref v7, ref v6);
                if (v1 + v3 + v5 >= 0)
                {
                    r0 = Clamp8(v0); g0 = Clamp8(v2); b0 = Clamp8(v4); a0 = Clamp8(v6);
                    r1 = Clamp8(v0 + v1); g1 = Clamp8(v2 + v3); b1 = Clamp8(v4 + v5); a1 = Clamp8(v6 + v7);
                }
                else
                {
                    r0 = Clamp8((v0 + v1 + v4 + v5) >> 1); g0 = Clamp8((v2 + v3 + v4 + v5) >> 1); b0 = Clamp8(v4 + v5); a0 = Clamp8(v6 + v7);
                    r1 = Clamp8((v0 + v4) >> 1); g1 = Clamp8((v2 + v4) >> 1); b1 = Clamp8(v4); a1 = Clamp8(v6);
                }
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported ASTC 4x4 color endpoint mode {cem}.");
        }
    }

    private static ulong ReverseBits64(ulong v)
    {
        v = ((v >> 1) & 0x5555555555555555ul) | ((v & 0x5555555555555555ul) << 1);
        v = ((v >> 2) & 0x3333333333333333ul) | ((v & 0x3333333333333333ul) << 2);
        v = ((v >> 4) & 0x0F0F0F0F0F0F0F0Ful) | ((v & 0x0F0F0F0F0F0F0F0Ful) << 4);
        v = ((v >> 8) & 0x00FF00FF00FF00FFul) | ((v & 0x00FF00FF00FF00FFul) << 8);
        v = ((v >> 16) & 0x0000FFFF0000FFFFul) | ((v & 0x0000FFFF0000FFFFul) << 16);
        return (v >> 32) | (v << 32);
    }

    private struct BitWriter128
    {
        private ulong _lo;
        private ulong _hi;
        private int _pos;

        public void Write(uint value, int bits)
        {
            if (bits == 0) return;
            var masked = (ulong)value & ((1ul << bits) - 1ul);
            if (_pos < 64)
            {
                _lo |= masked << _pos;
                if (_pos + bits > 64)
                    _hi |= masked >> (64 - _pos);
            }
            else
            {
                _hi |= masked << (_pos - 64);
            }
            _pos += bits;
        }

        public void SetBit(int bitIndex)
        {
            if (bitIndex < 64) _lo |= 1ul << bitIndex;
            else _hi |= 1ul << (bitIndex - 64);
        }

        public readonly void CopyTo(Span<byte> dst)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dst[..8], _lo);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[8..16], _hi);
        }
    }

    private struct BitReader128(ulong lo, ulong hi, int pos)
    {
        private readonly ulong _lo = lo;
        private readonly ulong _hi = hi;
        private int _pos = pos;

        public uint Read(int bits)
        {
            if (bits == 0) return 0;
            ulong val;
            if (_pos < 64)
            {
                val = _lo >> _pos;
                if (_pos + bits > 64)
                    val |= _hi << (64 - _pos);
            }
            else
            {
                val = _hi >> (_pos - 64);
            }
            _pos += bits;
            return (uint)(val & ((1ul << bits) - 1ul));
        }
    }
}
