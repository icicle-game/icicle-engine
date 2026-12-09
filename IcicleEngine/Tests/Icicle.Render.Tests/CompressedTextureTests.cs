using System.Buffers.Binary;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

public sealed class CompressedTextureTests
{
    private static byte[] MakeSmoothGradientRgba(int width, int height, bool varyingAlpha)
    {
        var rgba = new byte[width * height * 4];
        var maxSum = Math.Max(1, width + height - 2);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var t = (x + y) / (double)maxSum;
                var o = (y * width + x) * 4;
                rgba[o] = (byte)Math.Round(20 + 215 * t);
                rgba[o + 1] = (byte)Math.Round(235 - 190 * t);
                rgba[o + 2] = (byte)Math.Round(40 + 180 * Math.Sin(t * Math.PI * 0.5));
                rgba[o + 3] = varyingAlpha ? (byte)Math.Round(30 + 215 * t) : (byte)255;
            }
        }
        return rgba;
    }

    private static byte[] MakeOrthogonalRampRgba(int width, int height, bool varyingAlpha)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                rgba[o] = (byte)(width > 1 ? x * 255 / (width - 1) : 180);
                rgba[o + 1] = (byte)(height > 1 ? y * 255 / (height - 1) : 120);
                rgba[o + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                rgba[o + 3] = varyingAlpha
                    ? (byte)((x * 3 + y * 5) * 255 / Math.Max(1, (width - 1) * 3 + (height - 1) * 5))
                    : (byte)255;
            }
        }
        return rgba;
    }

    private static byte[] MakeSolidRgba(int width, int height, byte r, byte g, byte b, byte a)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return rgba;
    }

    private static double ComputePsnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int channels = 4)
    {
        Assert.Equal(a.Length, b.Length);
        double mse = 0;
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            for (var c = 0; c < channels; c++)
            {
                double d = a[i + c] - b[i + c];
                mse += d * d;
                count++;
            }
        }
        mse /= Math.Max(1, count);
        return mse <= 1e-9 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
    }

    [Fact]
    public void Bc1DecodesSpecVectorsForFourColorAndPunchthroughAlpha()
    {
        // 4-color opaque mode: c0 = pure red (0xF800) > c1 = pure blue (0x001F).
        var block = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(0, 2), 0xF800);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2, 2), 0x001F);
        // Texels 0..3 use indices 0, 1, 2, 3; rest 0.
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4, 4), 0b11_10_01_00u);

        var decoded = BlockTextureCodec.Decode(block, 4, 4, GpuTextureFormat.Bc1RgbaUnorm);
        Assert.Equal([255, 0, 0, 255], decoded[0..4]);
        Assert.Equal([0, 0, 255, 255], decoded[4..8]);
        Assert.InRange(decoded[8], 169, 171);
        Assert.Equal(0, decoded[9]);
        Assert.InRange(decoded[10], 84, 86);
        Assert.Equal(255, decoded[11]);
        Assert.InRange(decoded[12], 84, 86);
        Assert.InRange(decoded[14], 169, 171);
        Assert.Equal(255, decoded[15]);

        // 3-color + transparent mode: c0 = 0x001F <= c1 = 0xF800; index 3 must be transparent black.
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(0, 2), 0x001F);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4, 4), 0b11_10_01_00u);

        var punch = BlockTextureCodec.Decode(block, 4, 4, GpuTextureFormat.Bc1RgbaUnorm);
        Assert.Equal([0, 0, 255, 255], punch[0..4]);
        Assert.Equal([255, 0, 0, 255], punch[4..8]);
        Assert.Equal([127, 0, 127, 255], punch[8..12]);
        Assert.Equal([0, 0, 0, 0], punch[12..16]);
    }

    [Fact]
    public void Bc3AlwaysUsesFourColorRgbModeEvenWhenC0LessThanOrEqualC1()
    {
        var block = new byte[16];
        // Alpha: a0 = 200, a1 = 100 (8-level mode), texel 0..3 -> indices 0, 1, 2, 7.
        block[0] = 200;
        block[1] = 100;
        // 3-bit indices: t0=0, t1=1, t2=2, t3=7 -> bits = 0 | (1<<3) | (2<<6) | (7<<9) = 0x0E88
        ulong alphaBits = 0ul | (1ul << 3) | (2ul << 6) | (7ul << 9);
        for (var i = 0; i < 6; i++) block[2 + i] = (byte)((alphaBits >> (i * 8)) & 0xFF);
        // RGB: c0 = 0x001F <= c1 = 0xF800; in BC3 index 3 is STILL (c0 + 2*c1)/3, NOT transparent!
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8, 2), 0x001F);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(10, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(12, 4), 0b11_10_01_00u);

        var decoded = BlockTextureCodec.Decode(block, 4, 4, GpuTextureFormat.Bc3RgbaUnorm);
        Assert.Equal(200, decoded[3]);
        Assert.Equal(100, decoded[7]);
        Assert.InRange(decoded[11], 185, 186);
        Assert.InRange(decoded[15], 114, 115);
        // Texel 3 RGB must be ~ (170, 0, 85), NOT zero!
        Assert.InRange(decoded[12], 169, 171);
        Assert.InRange(decoded[14], 84, 86);
    }

    [Fact]
    public void Bc4AndBc5DecodeUnormAndSnormBitAccurately()
    {
        // BC4 6-level + 0/255 mode: a0 = 50 <= a1 = 150 -> p[6]=0, p[7]=255.
        var bc4 = new byte[8];
        bc4[0] = 50;
        bc4[1] = 150;
        ulong idx = 0ul | (1ul << 3) | (2ul << 6) | (6ul << 9) | (7ul << 12);
        for (var i = 0; i < 6; i++) bc4[2 + i] = (byte)((idx >> (i * 8)) & 0xFF);

        var r = BlockTextureCodec.Decode(bc4, 4, 4, GpuTextureFormat.Bc4RUnorm);
        Assert.Equal(50, r[0]);
        Assert.Equal(150, r[4]);
        Assert.Equal(70, r[8]);  // (4*50 + 1*150)/5 = 70
        Assert.Equal(0, r[12]);  // p[6] = 0
        Assert.Equal(255, r[16]); // p[7] = 255
        Assert.Equal(255, r[3]);

        // BC5 = R block + G block.
        var bc5 = new byte[16];
        bc4.CopyTo(bc5, 0);
        bc5[8] = 240;
        bc5[9] = 100;
        // t0=0 (240), t1=1 (100)
        bc5[10] = 0b001_000;
        var rg = BlockTextureCodec.Decode(bc5, 4, 4, GpuTextureFormat.Bc5RgUnorm);
        Assert.Equal(50, rg[0]);
        Assert.Equal(240, rg[1]);
        Assert.Equal(150, rg[4]);
        Assert.Equal(100, rg[5]);
        Assert.Equal(255, rg[3]);

        // BC4 snorm: s0 = -127, s1 = 127 -> p[6]=-127 (0), p[7]=127 (255).
        var bc4s = new byte[8];
        bc4s[0] = unchecked((byte)(sbyte)-127);
        bc4s[1] = 127;
        ulong idxS = 0ul | (1ul << 3) | (6ul << 6) | (7ul << 9);
        for (var i = 0; i < 6; i++) bc4s[2 + i] = (byte)((idxS >> (i * 8)) & 0xFF);
        var rs = BlockTextureCodec.Decode(bc4s, 4, 4, GpuTextureFormat.Bc4RSnorm);
        Assert.Equal(0, rs[0]);
        Assert.Equal(255, rs[4]);
        Assert.Equal(0, rs[8]);
        Assert.Equal(255, rs[12]);
    }

    [Fact]
    public void Bc7DecodesAllEightModesAndReservedZeroBlock()
    {
        // Reserved mode byte 0x00 must decode cleanly to transparent black.
        var zero = new byte[16];
        var zeroOut = BlockTextureCodec.Decode(zero, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.All(zeroOut, static b => Assert.Equal((byte)0, b));

        // Verify every mode 0..7 decodes deterministically without throwing and produces valid colors.
        // Construct solid/known blocks for modes 0..7 via a local bit writer matching Khronos BPTC spec.
        static byte[] PackBits(Action<Action<int, int>> emit)
        {
            var buf = new byte[16];
            var bitPos = 0;
            emit((val, count) =>
            {
                for (var i = 0; i < count; i++)
                {
                    if (((val >> i) & 1) != 0)
                        buf[bitPos >> 3] |= (byte)(1 << (bitPos & 7));
                    bitPos++;
                }
            });
            Assert.Equal(128, bitPos);
            return buf;
        }

        // Mode 0: 3 subsets, 4-bit part=0, 4-bit RGB, 6 epb, 45 index bits (all 0 -> endpoint 0 of each subset).
        var m0 = PackBits(w =>
        {
            w(1, 1); // mode 0
            w(0, 4); // partition 0
            // R0..R5 = 15,0, 0,0, 0,0
            w(15, 4); w(0, 4); w(0, 4); w(0, 4); w(0, 4); w(0, 4);
            // G0..G5 = 0,0, 15,0, 0,0
            w(0, 4); w(0, 4); w(15, 4); w(0, 4); w(0, 4); w(0, 4);
            // B0..B5 = 0,0, 0,0, 15,0
            w(0, 4); w(0, 4); w(0, 4); w(0, 4); w(15, 4); w(0, 4);
            w(0b111111, 6); // all p-bits 1 -> 15<<1|1 = 31 -> 255
            w(0, 24); w(0, 21); // 45 index bits = 0
        });
        var d0 = BlockTextureCodec.Decode(m0, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        // Mode 0 endpoint 0 has p0=1 applied to all 3 RGB channels: R=(15<<1|1)=31->255, G=B=(0<<1|1)=1->8.
        Assert.Equal([255, 8, 8, 255], d0[0..4]);

        // Mode 1: 2 subsets, 6-bit part=0, 6-bit RGB, 2 spb, 46 index bits.
        var m1 = PackBits(w =>
        {
            w(0b10, 2);
            w(0, 6);
            w(63, 6); w(0, 6); w(0, 6); w(0, 6); // R
            w(0, 6); w(0, 6); w(63, 6); w(0, 6); // G
            w(0, 6); w(0, 6); w(0, 6); w(0, 6);  // B
            w(0b11, 2); // shared p-bits = 1 -> R0=(63<<1|1)=127->255, G0=B0=(0<<1|1)=1->2
            w(0, 24); w(0, 22);
        });
        var d1 = BlockTextureCodec.Decode(m1, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.Equal([255, 2, 2, 255], d1[0..4]);

        // Mode 2: 3 subsets, 6-bit part=0, 5-bit RGB, 29 index bits.
        var m2 = PackBits(w =>
        {
            w(0b100, 3);
            w(0, 6);
            w(31, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); // R
            w(0, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5);  // G
            w(31, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); // B
            w(0, 29);
        });
        var d2 = BlockTextureCodec.Decode(m2, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.Equal([255, 0, 255, 255], d2[0..4]);

        // Mode 3: 2 subsets, 6-bit part=0, 7-bit RGB, 4 epb, 30 index bits.
        var m3 = PackBits(w =>
        {
            w(0b1000, 4);
            w(0, 6);
            w(64, 7); w(0, 7); w(0, 7); w(0, 7); // R0 = 128
            w(32, 7); w(0, 7); w(0, 7); w(0, 7); // G0 = 64
            w(16, 7); w(0, 7); w(0, 7); w(0, 7); // B0 = 32
            w(0, 4);
            w(0, 30);
        });
        var d3 = BlockTextureCodec.Decode(m3, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.Equal([128, 64, 32, 255], d3[0..4]);

        // Mode 4: 1 subset, rot=1 (swap R<->A), isb=1 (color uses 3-bit idx2, alpha uses 2-bit idx1).
        var m4 = PackBits(w =>
        {
            w(0b10000, 5);
            w(1, 2); // rot = 1 (swap R and A)
            w(1, 1); // isb = 1
            w(0, 5); w(31, 5);   // R: 0 -> 255
            w(0, 5); w(0, 5);    // G: 0
            w(0, 5); w(0, 5);    // B: 0
            w(63, 6); w(0, 6);   // A: 255 -> 0
            // idx1 (31 bits, alpha since isb=1): all 0 -> pre-rot A = 255
            w(0, 31);
            // idx2 (47 bits, color since isb=1): texel 0 = 0 (2 bits), texel 1 = 7 (3 bits, -> pre-rot R = 255), rest 0
            w(0, 2); w(7, 3); w(0, 21); w(0, 21);
        });
        var d4 = BlockTextureCodec.Decode(m4, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        // After rot=1 (swap R and A): texel 0 had pre-rot (R=0, A=255) -> (255, 0, 0, 0); texel 1 had (R=255, A=255) -> (255, 0, 0, 255).
        Assert.Equal([255, 0, 0, 0], d4[0..4]);
        Assert.Equal([255, 0, 0, 255], d4[4..8]);

        // Mode 5: 1 subset, rot=2 (swap G<->A), 7-bit RGB, 8-bit A, 31+31 idx bits.
        var m5 = PackBits(w =>
        {
            w(0b100000, 6);
            w(2, 2); // swap G and A
            w(0, 7); w(0, 7);    // R = 0
            w(0, 7); w(0, 7);    // G = 0
            w(127, 7); w(127, 7);// B = 255
            w(200, 8); w(200, 8);// A = 200 -> swapped into G!
            w(0, 31);
            w(0, 31);
        });
        var d5 = BlockTextureCodec.Decode(m5, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.Equal([0, 200, 255, 0], d5[0..4]);

        // Mode 6: 1 subset, 7-bit RGBA + 2 epb, 63 index bits.
        var m6 = PackBits(w =>
        {
            w(0b1000000, 7);
            w(50, 7); w(100, 7);  // R0=100, R1=201
            w(25, 7); w(75, 7);   // G0=50,  G1=151
            w(10, 7); w(60, 7);   // B0=20,  B1=121
            w(127, 7); w(127, 7); // A0=254, A1=255
            w(0b10, 2); // p0=0, p1=1
            // texel 0 = 0 (3 bits), texel 1 = 15 (4 bits), rest 0
            w(0, 3); w(15, 4); w(0, 28); w(0, 28);
        });
        var d6 = BlockTextureCodec.Decode(m6, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        Assert.Equal([100, 50, 20, 254], d6[0..4]);
        Assert.Equal([201, 151, 121, 255], d6[4..8]);

        // Mode 7: 2 subsets, 6-bit part=0, 5-bit RGBA + 4 epb, 30 index bits.
        var m7 = PackBits(w =>
        {
            w(0b10000000, 8);
            w(0, 6);
            w(31, 5); w(0, 5); w(0, 5); w(0, 5); // R0 = 255 (with p0=1)
            w(0, 5); w(0, 5); w(0, 5); w(0, 5);  // G
            w(0, 5); w(0, 5); w(0, 5); w(0, 5);  // B
            w(16, 5); w(0, 5); w(0, 5); w(0, 5); // A0 = (16<<1|1)=33 -> (33<<2)|(33>>4) = 134
            w(0b0001, 4);
            w(0, 30);
        });
        var d7 = BlockTextureCodec.Decode(m7, 4, 4, GpuTextureFormat.Bc7RgbaUnorm);
        // Mode 7 endpoint 0 has p0=1 applied to all 4 RGBA channels: G0=B0=(0<<1|1)=1 -> 6-bit expand = 4.
        Assert.Equal([255, 4, 4, 134], d7[0..4]);
    }

    [Fact]
    public void Astc4x4DecodesSpecVoidExtentAndRejectsUnsupportedOrTruncatedBlocks()
    {
        // Void-Extent 2D solid color block: lo = 0xFFFF_FFFF_FFFF_FDFC, hi = R16, G16, B16, A16.
        var block = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0, 8), 0xFFFF_FFFF_FFFF_FDFCul);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8, 2), 0xC8C8);  // 200
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(10, 2), 0x6464); // 100
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(12, 2), 0x3232); // 50
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(14, 2), 0x8080); // 128

        var decoded = BlockTextureCodec.Decode(block, 4, 4, GpuTextureFormat.Astc4x4Unorm);
        for (var i = 0; i < 16; i++)
            Assert.Equal([200, 100, 50, 128], decoded[(i * 4)..(i * 4 + 4)]);

        // Multi-partition block (bits 11..12 != 0) must fail closed cleanly.
        var multiPart = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(multiPart.AsSpan(0, 2), 0x0853); // mode 0x053 + partCount=1 (2 partitions)
        Assert.Throws<InvalidDataException>(() => BlockTextureCodec.Decode(multiPart, 4, 4, GpuTextureFormat.Astc4x4Unorm));

        // Truncated buffer must fail closed.
        Assert.Throws<InvalidDataException>(() => BlockTextureCodec.Decode(new byte[8], 4, 4, GpuTextureFormat.Astc4x4Unorm));
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb, false, 46.0, 33.0)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, true, 46.0, 34.0)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb, true, 38.0, 33.0)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb, false, 36.0, 31.0)]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb, false, 42.0, 33.0)]
    [InlineData(GpuTextureFormat.Astc4x4Unorm, true, 38.0, 33.0)]
    public void BlockCodecRoundTripsSmoothGradientsWithHighPsnr(
        GpuTextureFormat format, bool varyingAlpha, double minSmoothPsnr, double minOrthogonalPsnr)
    {
        var smooth = MakeSmoothGradientRgba(32, 32, varyingAlpha);
        var encoded = BlockTextureCodec.Encode(smooth, 32, 32, format);
        Assert.Equal(BlockTextureCodec.EncodedByteLength(32, 32, format), encoded.Length);

        var decoded = BlockTextureCodec.Decode(encoded, 32, 32, format);
        var psnr = ComputePsnr(smooth, decoded, varyingAlpha ? 4 : 3);
        Assert.True(psnr >= minSmoothPsnr, $"{format} smooth PSNR was {psnr:F2} dB, expected >= {minSmoothPsnr:F1} dB");
        if (!varyingAlpha)
        {
            for (var i = 3; i < decoded.Length; i += 4)
                Assert.Equal(255, decoded[i]);
        }

        // 2D orthogonal RG ramp has a ~33.9 dB geometric limit for single-subset block formats.
        var ortho = MakeOrthogonalRampRgba(32, 32, varyingAlpha);
        var orthoDecoded = BlockTextureCodec.Decode(BlockTextureCodec.Encode(ortho, 32, 32, format), 32, 32, format);
        var orthoPsnr = ComputePsnr(ortho, orthoDecoded, varyingAlpha ? 4 : 3);
        Assert.True(orthoPsnr >= minOrthogonalPsnr, $"{format} orthogonal PSNR was {orthoPsnr:F2} dB, expected >= {minOrthogonalPsnr:F1} dB");
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc1RgbaUnorm)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnorm)]
    [InlineData(GpuTextureFormat.Bc4RUnorm)]
    [InlineData(GpuTextureFormat.Bc5RgUnorm)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm)]
    [InlineData(GpuTextureFormat.Astc4x4Unorm)]
    public void BlockCodecHandlesSolidColorsAndSub4x4Mips(GpuTextureFormat format)
    {
        foreach (var (w, h) in new[] { (1, 1), (2, 2), (3, 5), (8, 8) })
        {
            var src = MakeSolidRgba(w, h, 200, 100, 50, 255);
            var encoded = BlockTextureCodec.Encode(src, w, h, format);
            var decoded = BlockTextureCodec.Decode(encoded, w, h, format);
            Assert.Equal(w * h * 4, decoded.Length);
            var channels = format == GpuTextureFormat.Bc4RUnorm ? 1 : format == GpuTextureFormat.Bc5RgUnorm ? 2 : 4;
            for (var i = 0; i < decoded.Length; i += 4)
            {
                for (var c = 0; c < channels; c++)
                    Assert.InRange(Math.Abs(decoded[i + c] - src[i + c]), 0, 8);
            }
        }
    }

    private static BakedTexture MakeFullMipRgbaTexture(int size, TextureColorSpace cs, byte r, byte g, byte b, byte a = 255)
    {
        var levels = new List<byte[]>();
        for (var s = size; s >= 1; s >>= 1)
            levels.Add(MakeSolidRgba(s, s, r, g, b, a));
        return new BakedTexture
        {
            ColorSpace = cs,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (size, size),
            Width = size,
            Height = size,
            Levels = levels,
        };
    }

    private static BakedTexture MakeGradientMipRgbaTexture(int size, TextureColorSpace cs, bool varyingAlpha)
    {
        var levels = new List<byte[]>();
        for (var s = size; s >= 1; s >>= 1)
            levels.Add(MakeSmoothGradientRgba(s, s, varyingAlpha));
        return new BakedTexture
        {
            ColorSpace = cs,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (size, size),
            Width = size,
            Height = size,
            Levels = levels,
        };
    }

    [Fact]
    public void BakedTextureCodecV2RoundTripsCompressedAndRejectsTruncatedPayloads()
    {
        Assert.Equal(2, RenderAssets.Texture.BakedVersion);

        var rgbaTex = MakeFullMipRgbaTexture(8, TextureColorSpace.Srgb, 180, 90, 45, 255);
        Assert.Equal(GpuTextureFormat.Rgba8UnormSrgb, rgbaTex.EffectiveFormat);
        var rgbaBytes = BakedTextureCodec.Encode(rgbaTex);
        // Default RGBA8 omits "format" in JSON header for wire compatibility.
        var headerLen = BinaryPrimitives.ReadInt32LittleEndian(rgbaBytes);
        var headerJson = System.Text.Encoding.UTF8.GetString(rgbaBytes, 4, headerLen);
        Assert.DoesNotContain("\"format\"", headerJson, StringComparison.Ordinal);

        // Transcode to BC7 and verify v2 encode/decode round-trip (including 2x2 and 1x1 mips).
        var bc7Tex = BlockTextureCodec.TranscodeMipChain(rgbaTex, GpuTextureFormat.Bc7RgbaUnormSrgb);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, bc7Tex.Format);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, bc7Tex.EffectiveFormat);
        Assert.Same(bc7Tex, BlockTextureCodec.TranscodeMipChain(bc7Tex, GpuTextureFormat.Bc7RgbaUnormSrgb));

        var bc7Bytes = BakedTextureCodec.Encode(bc7Tex);
        var back = BakedTextureCodec.Decode(bc7Bytes);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, back.Format);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, back.EffectiveFormat);
        Assert.Equal(4, back.Levels.Count);
        Assert.Equal(64, back.Levels[0].Length); // 8x8 -> 2x2 blocks * 16 B
        Assert.Equal(16, back.Levels[1].Length); // 4x4 -> 1x1 block * 16 B
        Assert.Equal(16, back.Levels[2].Length); // 2x2 -> 1x1 block * 16 B
        Assert.Equal(16, back.Levels[3].Length); // 1x1 -> 1x1 block * 16 B
        for (var i = 0; i < 4; i++)
            Assert.Equal(bc7Tex.Levels[i], back.Levels[i]);

        // Truncated compressed payload must fail closed with InvalidDataException.
        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(bc7Bytes.AsSpan(0, bc7Bytes.Length - 1)));
    }

    [Fact]
    public void BakedTextureCodec_RejectsZeroAndExcessLevelCountsBeforeAllocating()
    {
        static byte[] BuildRawBaked(int width, int height, int levelCount)
        {
            var json = $$"""
                {"colorSpace":"srgb","usage":"wrap","sampler":"linear-repeat","sourceSize":[{{width}},{{height}}],"pixelsPerUnit":100,"anchor":[0.5,0.5],"width":{{width}},"height":{{height}},"levelCount":{{levelCount}}}
                """;
            var hdr = System.Text.Encoding.UTF8.GetBytes(json);
            var start = (4 + hdr.Length + 3) & ~3;
            var buf = new byte[start + 256];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)hdr.Length);
            hdr.CopyTo(buf, 4);
            return buf;
        }

        // Huge levelCount must fail closed with InvalidDataException before allocating new byte[levelCount][].
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(BuildRawBaked(4, 4, 1_000_000_000)));
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(allocDelta < 1024 * 1024, $"Expected rejection before level array allocation, allocated {allocDelta} bytes.");

        // Zero levels and levels exceeding log2(max(w,h))+1 must both fail closed.
        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(BuildRawBaked(4, 4, 0)));
        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(BuildRawBaked(4, 4, 4)));
    }

    [Theory]
    [InlineData("linear", "r8unorm")]
    [InlineData("linear", "etc2-rgb8unorm")]
    [InlineData("linear", "depth32float")]
    [InlineData("linear", "rgba16float")]
    [InlineData("srgb", "bc7-rgba-unorm")]
    [InlineData("linear", "bc7-rgba-unorm-srgb")]
    [InlineData("srgb", "rgba8unorm")]
    [InlineData("linear", "rgba8unorm-srgb")]
    [InlineData("srgb", "bc5-rg-unorm")]
    public void BakedTextureCodec_RejectsUnsupportedFormatsAndColorSpaceMismatches(string colorSpace, string format)
    {
        var json = $$"""
            {"colorSpace":"{{colorSpace}}","usage":"wrap","sampler":"linear-repeat","sourceSize":[4,4],"pixelsPerUnit":100,"anchor":[0.5,0.5],"width":4,"height":4,"levelCount":1,"format":"{{format}}"}
            """;
        var hdr = System.Text.Encoding.UTF8.GetBytes(json);
        var start = (4 + hdr.Length + 3) & ~3;
        var buf = new byte[start + 256];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)hdr.Length);
        hdr.CopyTo(buf, 4);

        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(buf));
    }

    [Fact]
    public async Task TextureThumbnailerAndLightmapBakerReadCompressedBakedTextures()
    {
        var rgbaTex = MakeFullMipRgbaTexture(16, TextureColorSpace.Srgb, 210, 60, 40, 255);
        var bc7Tex = BlockTextureCodec.TranscodeMipChain(rgbaTex, GpuTextureFormat.Bc7RgbaUnormSrgb);

        await using var app = App.Create(new AppOptions(Plugins: [RenderAssetsPlugin.Plugin]));
        await app.StartAsync();
        var handle = app.Assets.Create("icicle.texture:test/compressed.ktx2", bc7Tex);
        app.Step(1.0 / 60.0);
        var thumb = await Thumbnailers.TextureThumbnailer.DrawAsync(app, handle, 16);
        Assert.Equal(16, thumb.Width);
        Assert.Equal(16, thumb.Height);
        var png = PngEncoder.Encode(thumb);
        Assert.True(png.Length > 32);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
        Assert.InRange(thumb.Pixels[0], 208, 212);
        Assert.InRange(thumb.Pixels[1], 58, 62);
        Assert.InRange(thumb.Pixels[2], 38, 42);
        Assert.Equal(255, thumb.Pixels[3]);

        // LightmapBaker sampling compressed emissive/albedo textures produces non-zero radiance.
        var quad = Primitives.CreateQuad(2f, 2f);
        var bake = LightmapBaker.Bake(new LightmapBakeInput
        {
            Settings = new LightmapBakeSettings { AtlasSize = 16, Bounces = 1, Samples = 4, BakeDirect = true, Denoise = false },
            Instances =
            [
                new LightmapBakeInstance
                {
                    Id = 1,
                    Mesh = quad,
                    World = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
                    ReceiveLightmap = true,
                    SectionMaterials = [new LightmapBakeMaterial { Albedo = (1, 1, 1), BaseColorTexture = bc7Tex }],
                },
            ],
            SkyColor = (1f, 1f, 1f),
            GroundColor = (1f, 1f, 1f),
        });
        Assert.Single(bake.Atlases);
        Assert.Contains(bake.Atlases[0].Linear, static v => v > 0.01f);
    }

    [Fact]
    public void TexturePagesDefaultGroupsForSelectsNativeCompressionAndKeepsTenBindings()
    {
        var bc = TexturePages.DefaultGroupsFor(new HashSet<string>(StringComparer.Ordinal) { "texture-compression-bc" });
        Assert.Equal(9, bc.Count);
        Assert.Equal("wrap/rgba8unorm-srgb/256", bc[0].Key);
        Assert.Equal("wrap/rgba8unorm/256", bc[1].Key);
        Assert.Equal("wrap/bc7-rgba-unorm-srgb/512", bc[2].Key);
        Assert.Equal("wrap/bc7-rgba-unorm/512", bc[3].Key);
        Assert.Equal("wrap/bc7-rgba-unorm-srgb/1024", bc[4].Key);
        Assert.Equal("wrap/bc7-rgba-unorm/1024", bc[5].Key);
        Assert.Equal("wrap/bc7-rgba-unorm-srgb/2048", bc[6].Key);
        Assert.Equal("wrap/bc7-rgba-unorm/2048", bc[7].Key);
        Assert.Equal("atlas/rgba8unorm-srgb/2048", bc[8].Key);

        var astc = TexturePages.DefaultGroupsFor(new HashSet<string>(StringComparer.Ordinal) { "texture-compression-astc" });
        Assert.Equal(9, astc.Count);
        Assert.Equal("wrap/rgba8unorm-srgb/256", astc[0].Key);
        Assert.Equal("wrap/rgba8unorm/256", astc[1].Key);
        Assert.Equal("wrap/astc-4x4-unorm-srgb/512", astc[2].Key);
        Assert.Equal("wrap/astc-4x4-unorm/512", astc[3].Key);
        Assert.Equal("atlas/rgba8unorm-srgb/2048", astc[8].Key);

        var none = TexturePages.DefaultGroupsFor(new HashSet<string>(StringComparer.Ordinal));
        Assert.Equal(9, none.Count);
        Assert.Equal("wrap/rgba8unorm-srgb/512", none[2].Key);
        Assert.Equal("wrap/rgba8unorm/512", none[3].Key);

        // Verify ~4x VRAM reduction on 512 wrap tier (1,398,100 B uncompressed vs 349,552 B BC7/ASTC4x4).
        Assert.Equal(1_398_100UL, none[2].LayerBytes());
        Assert.Equal(349_552UL, bc[2].LayerBytes());
        Assert.Equal(349_552UL, astc[2].LayerBytes());
    }

    private sealed class StrippedFeaturesDevice(IGpuDevice inner, IReadOnlySet<string> features) : IGpuDevice
    {
        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => inner.Queue;
        public Task<GpuDeviceLostInfo> Lost => inner.Lost;
        public event Action<GpuError>? UncapturedError { add => inner.UncapturedError += value; remove => inner.UncapturedError -= value; }
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => inner.CreateTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
        public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
        public void Destroy() => inner.Destroy();
        public void Dispose() => inner.Dispose();
    }

    private static async Task<byte[]> SamplePageEntryOnGpuAsync(
        GpuSession session,
        TexturePages pages,
        TextureTable textures,
        uint handle,
        uint outW,
        uint outH,
        float lod)
    {
        var tableBuf = textures.Upload(session);
        var bg = pages.GetBindGroup(tableBuf, sampleRenderTargets: false);
        var libs = new ShaderLibraries();
        libs.Add(pages.Library);
        var wgsl = $$$"""
            import icicle_texture::sample_level;

            struct Params {
                handle: u32,
                lod: f32,
                _p0: u32,
                _p1: u32,
            }
            @group(0) @binding(0) var<uniform> u: Params;

            @vertex fn vs(@builtin(vertex_index) vi: u32) -> @builtin(position) vec4f {
                let x = f32((vi & 1u) * 4u) - 1.0;
                let y = f32((vi & 2u) * 2u) - 1.0;
                return vec4f(x, y, 0.0, 1.0);
            }

            @fragment fn fs(@builtin(position) pos: vec4f) -> @location(0) vec4f {
                let uv = pos.xy / vec2f({{{outW}}}.0, {{{outH}}}.0);
                return sample_level(u.handle, uv, u.lod);
            }
            """;
        libs.Add(new ShaderLibrary(
            "sample_compressed",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = wgsl }));
        var linked = libs.Link("sample_compressed::lib", session.Tier, session.Features);
        using var mod = session.Device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "sample.compressed", Code = linked.Code });
        using var paramBgl = session.Device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "sample.params.bgl",
            Entries = [new GpuBindGroupLayoutEntry { Binding = 0, Visibility = GpuShaderStage.Fragment, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } }],
        });
        using var pl = session.Device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { Label = "sample.pl", BindGroupLayouts = [paramBgl, pages.Layout] });
        using var pipe = session.Device.CreateRenderPipeline(new GpuRenderPipelineDescriptor
        {
            Label = "sample.pipe",
            Layout = pl,
            Vertex = new GpuVertexState { Module = mod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState { Module = mod, EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }] },
        });
        using var paramBuf = session.CreateBuffer(new GpuBufferDescriptor { Label = "sample.params", Size = 16, Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst });
        var paramBytes = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(paramBytes.AsSpan(0, 4), handle);
        BinaryPrimitives.WriteSingleLittleEndian(paramBytes.AsSpan(4, 4), lod);
        session.Device.Queue.WriteBuffer(paramBuf, 0, paramBytes);
        using var paramBg = session.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "sample.params.bg",
            Layout = paramBgl,
            Entries = [GpuBindGroupEntry.FromBuffer(0, paramBuf)],
        });
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "sample.rt",
            Size = new GpuExtent3D(outW, outH, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        using var targetView = target.CreateView();
        using var enc = session.Device.CreateCommandEncoder();
        using (var pass = enc.BeginRenderPass(new GpuRenderPassDescriptor
        {
            ColorAttachments = [new GpuRenderPassColorAttachment { View = targetView, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
        }))
        {
            pass.SetPipeline(pipe);
            pass.SetBindGroup(0, paramBg);
            pass.SetBindGroup(1, bg);
            pass.Draw(3);
            pass.End();
        }
        using var cmd = enc.Finish();
        session.Device.Queue.Submit([cmd]);
        var pixels = await session.ReadTextureAsync(target);
        target.Destroy();
        paramBuf.Destroy();
        return pixels;
    }

    [Fact]
    public async Task TexturePagesLlvmpipeUploadsSamplesAndGrowsBc7AndAstc512WithZeroValidationErrors()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        Assert.True(session.Features.Contains("texture-compression-bc"), "Expected llvmpipe to support texture-compression-bc");

        var errors = new List<GpuError>();
        session.Device.UncapturedError += errors.Add;
        session.Device.PushErrorScope(GpuErrorFilter.Validation);

        // 1) BC7 default page group (512 linear): upload two textures to trigger Reserve() CopyTextureToTexture across all 10 mips (512..1)!
        using (var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1))
        {
            Assert.Equal(10, pages.Groups.Count); // Hard WebGPU limit: strictly 10 texture_2d_array bindings.
            using var textures = new TextureTable(pages.White);

            var gradA = MakeGradientMipRgbaTexture(512, TextureColorSpace.Linear, varyingAlpha: true);
            var solidB = MakeFullMipRgbaTexture(512, TextureColorSpace.Linear, 40, 180, 220, 255);
            var eA = pages.Add(gradA);
            var eB = pages.Add(solidB); // Triggers Reserve() array growth + CopyTextureToTexture on sub-4x4 mips 2x2 and 1x1!

            var stat = pages.Stats().Single(s => s.Key == "wrap/bc7-rgba-unorm/512");
            Assert.Equal(2, stat.Layers.Used);
            Assert.Equal(2UL * 349_552UL, stat.Bytes.Used);
            Assert.True(stat.Bytes.Used * 4UL <= 2UL * 1_398_100UL + 1024UL);

            textures.Place("tex/gradA", eA);
            textures.Place("tex/solidB", eB);
            var hA = textures.HandleOf("tex/gradA");
            var hB = textures.HandleOf("tex/solidB");

            // Sample layer 0 (survived Reserve grow!) at mip 0 and mip 9 (1x1!), and layer 1 at mip 0.
            var sampledA = await SamplePageEntryOnGpuAsync(session, pages, textures, hA, 16, 16, lod: 0f);
            var sampledB = await SamplePageEntryOnGpuAsync(session, pages, textures, hB, 4, 4, lod: 0f);
            var sampledBMip9 = await SamplePageEntryOnGpuAsync(session, pages, textures, hB, 4, 4, lod: 9f);

            // Top-left and bottom-right of gradA should match smooth gradient endpoints accurately.
            Assert.InRange(sampledA[0], 15, 35);
            Assert.InRange(sampledA[1], 220, 245);
            Assert.InRange(sampledA[^4], 220, 245);
            Assert.InRange(sampledA[^3], 35, 60);

            // solidB mip 0 and mip 9 (1x1 sub-4x4 mip!) must decode to (40, 180, 220, 255) on llvmpipe!
            Assert.InRange(sampledB[0], 37, 43);
            Assert.InRange(sampledB[1], 177, 183);
            Assert.InRange(sampledB[2], 217, 223);
            Assert.Equal(255, sampledB[3]);
            Assert.InRange(sampledBMip9[0], 37, 43);
            Assert.InRange(sampledBMip9[1], 177, 183);
            Assert.InRange(sampledBMip9[2], 217, 223);
            Assert.Equal(255, sampledBMip9[3]);

            // Uploading an ASTC 4x4 512x512 full-mip BakedTexture onto a BC-only adapter transcodes cleanly to BC7 and renders on llvmpipe!
            var astcSource = BlockTextureCodec.TranscodeMipChain(
                MakeFullMipRgbaTexture(512, TextureColorSpace.Linear, 190, 75, 130, 210),
                GpuTextureFormat.Astc4x4Unorm);
            var eAstc = pages.Add(astcSource);
            textures.Place("tex/astcTranscoded", eAstc);
            var hAstc = textures.HandleOf("tex/astcTranscoded");
            var sampledAstc = await SamplePageEntryOnGpuAsync(session, pages, textures, hAstc, 4, 4, lod: 0f);
            Assert.InRange(sampledAstc[0], 186, 194);
            Assert.InRange(sampledAstc[1], 71, 79);
            Assert.InRange(sampledAstc[2], 126, 134);
            Assert.InRange(sampledAstc[3], 206, 214);
        }

        // 2) ASTC 4x4 page group (when llvmpipe advertises texture-compression-astc): verify GPU hardware ASTC decode & Reserve grow!
        if (session.Features.Contains("texture-compression-astc"))
        {
            var astcFeatures = new HashSet<string>(StringComparer.Ordinal) { "texture-compression-astc" };
            var astcGroups = TexturePages.DefaultGroupsFor(astcFeatures);
            using var astcPages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1, groups: astcGroups);
            using var astcTextures = new TextureTable(astcPages.White);

            var gradOpaque = MakeGradientMipRgbaTexture(512, TextureColorSpace.Linear, varyingAlpha: false);
            var gradAlpha = MakeGradientMipRgbaTexture(512, TextureColorSpace.Linear, varyingAlpha: true);
            var solidAstc = MakeFullMipRgbaTexture(512, TextureColorSpace.Linear, 190, 75, 130, 210);

            var e0 = astcPages.Add(gradOpaque);
            var e1 = astcPages.Add(gradAlpha);  // Triggers Reserve() grow 1 -> 2
            var e2 = astcPages.Add(solidAstc);  // Triggers Reserve() grow 2 -> 4 (tests Void-Extent!)

            var stat = astcPages.Stats().Single(s => s.Key == "wrap/astc-4x4-unorm/512");
            Assert.Equal(3, stat.Layers.Used);
            Assert.Equal(3UL * 349_552UL, stat.Bytes.Used);

            astcTextures.Place("astc/opaque", e0);
            astcTextures.Place("astc/alpha", e1);
            astcTextures.Place("astc/solid", e2);
            var h0 = astcTextures.HandleOf("astc/opaque");
            var h1 = astcTextures.HandleOf("astc/alpha");
            var h2 = astcTextures.HandleOf("astc/solid");

            var px0 = await SamplePageEntryOnGpuAsync(session, astcPages, astcTextures, h0, 8, 8, lod: 0f);
            var px1 = await SamplePageEntryOnGpuAsync(session, astcPages, astcTextures, h1, 8, 8, lod: 0f);
            var px2 = await SamplePageEntryOnGpuAsync(session, astcPages, astcTextures, h2, 4, 4, lod: 0f);
            var px2Mip9 = await SamplePageEntryOnGpuAsync(session, astcPages, astcTextures, h2, 4, 4, lod: 9f);

            // Opaque gradient CEM 8 3-bit weights decoded by llvmpipe Vulkan ASTC decoder.
            Assert.InRange(px0[0], 15, 45);
            Assert.InRange(px0[1], 205, 245);
            Assert.Equal(255, px0[3]);
            Assert.InRange(px0[^4], 210, 245);
            Assert.InRange(px0[^3], 35, 70);

            // Alpha gradient CEM 12 2-bit weights decoded by llvmpipe Vulkan ASTC decoder.
            Assert.InRange(px1[3], 25, 70);
            Assert.InRange(px1[^1], 210, 250);

            // Solid Void-Extent block decoded bit-exact on mip 0 and mip 9 (1x1).
            Assert.Equal([190, 75, 130, 210], px2[0..4]);
            Assert.Equal([190, 75, 130, 210], px2Mip9[0..4]);
        }

        var scopeErr = await session.Device.PopErrorScopeAsync();
        Assert.Null(scopeErr);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task TexturePagesFallsBackToRgba8WhenCompressionFeaturesAreStripped()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var stripped = new StrippedFeaturesDevice(native.Device, new HashSet<string>(StringComparer.Ordinal));
        using var session = GpuSession.CreateBorrowed(stripped);

        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        Assert.Contains(pages.Stats(), s => s.Key == "wrap/rgba8unorm-srgb/512");
        Assert.DoesNotContain(pages.Stats(), s => s.Key.Contains("bc7", StringComparison.Ordinal));

        // Uploading a pre-compressed BC7 BakedTexture transparently transcodes to RGBA8 without errors.
        var bc7 = BlockTextureCodec.TranscodeMipChain(
            MakeFullMipRgbaTexture(512, TextureColorSpace.Srgb, 120, 200, 80, 255),
            GpuTextureFormat.Bc7RgbaUnormSrgb);
        var entry = pages.Add(bc7);
        Assert.Equal(0, entry.Layer);
        var stat = pages.Stats().Single(s => s.Key == "wrap/rgba8unorm-srgb/512");
        Assert.Equal(1, stat.Layers.Used);
        Assert.Equal(1_398_100UL, stat.Bytes.Used);
    }

    [Fact]
    public async Task Bc7DecoderMatchesLlvmpipeAcrossAllSixtyFourTwoSubsetAndThreeSubsetPartitions()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        if (!session.Features.Contains("texture-compression-bc")) return;

        // Build a 32x64 (8x16 = 128 blocks) BC7 texture:
        // Rows 0..7 (blocks 0..63): Mode 3 (2-subset, 64 partitions), subset 0 = red, subset 1 = green, non-anchor idx=1 to exercise anchors too.
        // Rows 8..15 (blocks 64..127): Mode 2 (3-subset, 64 partitions), subset 0 = red, subset 1 = green, subset 2 = blue.
        static void PackBlock(byte[] buf, int offset, Action<Action<int, int>> emit)
        {
            Array.Clear(buf, offset, 16);
            var bitPos = 0;
            emit((val, count) =>
            {
                for (var i = 0; i < count; i++)
                {
                    if (((val >> i) & 1) != 0)
                        buf[offset + (bitPos >> 3)] |= (byte)(1 << (bitPos & 7));
                    bitPos++;
                }
            });
            Assert.Equal(128, bitPos);
        }

        const int width = 32;
        const int height = 64;
        var bc7Data = new byte[(width / 4) * (height / 4) * 16];
        for (var p = 0; p < 64; p++)
        {
            // Mode 3: 4 mode bits + 6 part + 2*2*3*7 (84 RGB) + 4 epb + 30 idx = 128 bits.
            // Subset 0: e0=(255,0,0), e1=(255,0,0); Subset 1: e0=(0,255,0), e1=(0,255,0).
            PackBlock(bc7Data, p * 16, w =>
            {
                w(0b1000, 4);
                w(p, 6);
                w(127, 7); w(127, 7); w(0, 7); w(0, 7);     // R
                w(0, 7); w(0, 7); w(127, 7); w(127, 7);     // G
                w(0, 7); w(0, 7); w(0, 7); w(0, 7);         // B
                w(0b1111, 4);                               // all p-bits 1
                w(0, 30);                                   // all indices 0
            });
            // Mode 2: 3 mode bits + 6 part + 3*2*3*5 (90 RGB) + 29 idx = 128 bits.
            // Subset 0 = red, Subset 1 = green, Subset 2 = blue.
            PackBlock(bc7Data, (64 + p) * 16, w =>
            {
                w(0b100, 3);
                w(p, 6);
                w(31, 5); w(31, 5); w(0, 5); w(0, 5); w(0, 5); w(0, 5); // R
                w(0, 5); w(0, 5); w(31, 5); w(31, 5); w(0, 5); w(0, 5); // G
                w(0, 5); w(0, 5); w(0, 5); w(0, 5); w(31, 5); w(31, 5); // B
                w(0, 29);
            });
        }

        var cpuDecoded = BlockTextureCodec.Decode(bc7Data, width, height, GpuTextureFormat.Bc7RgbaUnorm);

        using var bc7Tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "bc7.partitions.oracle",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Bc7RgbaUnorm,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        session.Device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = bc7Tex },
            bc7Data,
            new GpuTexelCopyBufferLayout { BytesPerRow = (width / 4) * 16, RowsPerImage = height / 4 },
            new GpuExtent3D(width, height, 1));

        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "bc7.partitions.rt",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        const string wgsl = """
            @group(0) @binding(0) var t: texture_2d<f32>;
            @vertex fn vs(@builtin(vertex_index) vi: u32) -> @builtin(position) vec4f {
                return vec4f(f32((vi & 1u) * 4u) - 1.0, f32((vi & 2u) * 2u) - 1.0, 0.0, 1.0);
            }
            @fragment fn fs(@builtin(position) pos: vec4f) -> @location(0) vec4f {
                return textureLoad(t, vec2i(pos.xy), 0);
            }
            """;
        using var mod = session.Device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "oracle.mod", Code = wgsl });
        using var bgl = session.Device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Entries = [new GpuBindGroupLayoutEntry { Binding = 0, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2 } }],
        });
        using var pl = session.Device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [bgl] });
        using var pipe = session.Device.CreateRenderPipeline(new GpuRenderPipelineDescriptor
        {
            Layout = pl,
            Vertex = new GpuVertexState { Module = mod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState { Module = mod, EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }] },
        });
        using var bc7View = bc7Tex.CreateView();
        using var targetView = target.CreateView();
        using var bg = session.Device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = bgl, Entries = [GpuBindGroupEntry.FromTextureView(0, bc7View)] });
        using var enc = session.Device.CreateCommandEncoder();
        using (var pass = enc.BeginRenderPass(new GpuRenderPassDescriptor
        {
            ColorAttachments = [new GpuRenderPassColorAttachment { View = targetView, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
        }))
        {
            pass.SetPipeline(pipe);
            pass.SetBindGroup(0, bg);
            pass.Draw(3);
            pass.End();
        }
        using var cmd = enc.Finish();
        session.Device.Queue.Submit([cmd]);
        var gpuDecoded = await session.ReadTextureAsync(target);
        bc7Tex.Destroy();
        target.Destroy();

        Assert.Equal(cpuDecoded.Length, gpuDecoded.Length);
        for (var i = 0; i < cpuDecoded.Length; i++)
            Assert.True(Math.Abs(cpuDecoded[i] - gpuDecoded[i]) <= 1, $"Mismatch at byte {i} (px {(i / 4) % width},{(i / 4) / width} ch {i % 4}): cpu={cpuDecoded[i]} gpu={gpuDecoded[i]}");
    }

    private sealed class RecordingAstcDevice(IGpuDevice inner, string feature = "texture-compression-astc") : IGpuDevice
    {
        private readonly HashSet<string> _features = new(StringComparer.Ordinal) { feature };
        public List<(GpuTextureFormat Format, uint Mip, uint BytesPerRow, uint RowsPerImage, GpuExtent3D Size)> Writes { get; } = [];
        public List<(GpuTextureFormat Format, uint Mip, GpuExtent3D Size)> Copies { get; } = [];
        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => _features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => new RecordingQueue(this);
        public Task<GpuDeviceLostInfo> Lost => inner.Lost;
        public event Action<GpuError>? UncapturedError { add { } remove { } }
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new StubTex(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => new RecordingEncoder(this);
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) { }
        public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);
        public void Destroy() { }
        public void Dispose() { }

        private sealed class StubTex(GpuTextureDescriptor d) : IGpuTexture, IGpuTextureView
        {
            public string Label { get; set; } = d.Label;
            public uint Width => d.Size.Width;
            public uint Height => d.Size.Height;
            public uint DepthOrArrayLayers => d.Size.DepthOrArrayLayers;
            public uint MipLevelCount => d.MipLevelCount;
            public uint SampleCount => d.SampleCount;
            public GpuTextureDimension Dimension => d.Dimension;
            public GpuTextureFormat Format => d.Format;
            public GpuTextureUsage Usage => d.Usage;
            public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => this;
            public void Destroy() { }
            public void Dispose() { }
        }

        private sealed class RecordingQueue(RecordingAstcDevice owner) : IGpuQueue
        {
            public string Label { get; set; } = string.Empty;
            public double TimestampPeriod => 1.0;
            public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) { }
            public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
            public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }
            public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size)
            {
                owner.Writes.Add((destination.Texture.Format, destination.MipLevel, dataLayout.BytesPerRow ?? 0u, dataLayout.RowsPerImage ?? 0u, size));
            }
            public void Dispose() { }
        }

        private sealed class RecordingCmd : IGpuCommandBuffer
        {
            public string Label { get; set; } = string.Empty;
            public void Dispose() { }
        }

        private sealed class RecordingEncoder(RecordingAstcDevice owner) : IGpuCommandEncoder
        {
            public string Label { get; set; } = string.Empty;
            public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => throw new NotSupportedException();
            public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => throw new NotSupportedException();
            public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) { }
            public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) { }
            public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) { }
            public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
            {
                owner.Copies.Add((destination.Texture.Format, destination.MipLevel, copySize));
            }
            public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) { }
            public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) { }
            public void PushDebugGroup(string label) { }
            public void PopDebugGroup() { }
            public void InsertDebugMarker(string label) { }
            public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => new RecordingCmd();
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task TexturePagesAstcOnlyDeviceUsesZeroCopyAstc4x4AndBlockAlignedSub4x4Mips()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var astcDev = new RecordingAstcDevice(native.Device);
        using var session = GpuSession.CreateBorrowed(astcDev);

        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        var astcTex = BlockTextureCodec.TranscodeMipChain(
            MakeFullMipRgbaTexture(512, TextureColorSpace.Srgb, 210, 140, 70, 255),
            GpuTextureFormat.Astc4x4UnormSrgb);

        pages.Add(astcTex);
        pages.Add(astcTex); // Triggers Reserve() grow + CopyTextureToTexture across all 10 mips (512..1)!

        var stat = pages.Stats().Single(s => s.Key == "wrap/astc-4x4-unorm-srgb/512");
        Assert.Equal(2, stat.Layers.Used);
        Assert.Equal(2UL * 349_552UL, stat.Bytes.Used);

        // Verify sub-4x4 mips 8 (2x2) and 9 (1x1) pass physical 4x4 extents & 16-byte row pitch in WriteTexture and CopyTextureToTexture.
        var mip8Write = astcDev.Writes.First(w => w.Format == GpuTextureFormat.Astc4x4UnormSrgb && w.Mip == 8);
        var mip9Write = astcDev.Writes.First(w => w.Format == GpuTextureFormat.Astc4x4UnormSrgb && w.Mip == 9);
        Assert.Equal((16u, 1u, new GpuExtent3D(4, 4, 1)), (mip8Write.BytesPerRow, mip8Write.RowsPerImage, mip8Write.Size));
        Assert.Equal((16u, 1u, new GpuExtent3D(4, 4, 1)), (mip9Write.BytesPerRow, mip9Write.RowsPerImage, mip9Write.Size));

        var mip8Copy = astcDev.Copies.Single(c => c.Format == GpuTextureFormat.Astc4x4UnormSrgb && c.Mip == 8);
        var mip9Copy = astcDev.Copies.Single(c => c.Format == GpuTextureFormat.Astc4x4UnormSrgb && c.Mip == 9);
        Assert.Equal(new GpuExtent3D(4, 4, 1), mip8Copy.Size);
        Assert.Equal(new GpuExtent3D(4, 4, 1), mip9Copy.Size);
    }

    [Fact]
    public async Task TexturePagesPreChecksBudgetBeforeTranscodingAndOnlyBumpsRevisionOnSuccess()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var bcDev = new RecordingAstcDevice(native.Device, "texture-compression-bc");
        using var session = GpuSession.CreateBorrowed(bcDev);

        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal)
        {
            ["wrap/bc7-rgba-unorm-srgb/512"] = 349_552UL, // exactly 1 layer
        };

        var rgba512 = MakeFullMipRgbaTexture(512, TextureColorSpace.Srgb, 120, 180, 90, 255);
        var bc7512 = BlockTextureCodec.TranscodeMipChain(rgba512, GpuTextureFormat.Bc7RgbaUnormSrgb);

        var rev0 = pages.Revision;
        pages.Add(bc7512);
        var revAfterSuccess = pages.Revision;
        Assert.Equal(rev0 + 1, revAfterSuccess);

        // Over-budget upload of an uncompressed 512x512 texture must reject BEFORE CPU BC7 transcoding (~350 KiB)
        // and must NOT increment Revision.
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(rgba512));
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(revAfterSuccess, pages.Revision);
        Assert.True(allocDelta < 32 * 1024, $"Expected pre-check before BC7 transcoding, allocated {allocDelta} bytes.");

        // Rejected upload to a missing group size must also leave Revision unchanged.
        var badSize = MakeFullMipRgbaTexture(128, TextureColorSpace.Srgb, 10, 20, 30, 255);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(badSize));
        Assert.Equal(revAfterSuccess, pages.Revision);
    }

    [Fact]
    public async Task TexturePagesRepackIncrementsRevisionEvenWhenSubsequentBudgetReserveThrows()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var dev = new RecordingAstcDevice(native.Device, "texture-compression-bc");
        using var session = GpuSession.CreateBorrowed(dev);

        var atlasGroup = new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 16, Layers: 1, TextureUsage.Atlas);
        using var pages = new TexturePages(
            session,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
            bindGroup: 1,
            groups: [atlasGroup]);
        pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal)
        {
            [atlasGroup.Key] = atlasGroup.LayerBytes(),
        };

        BakedTexture MakeAtlasSprite(int w, int h, byte r) => new()
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Atlas,
            Sampler = SamplerKind.NearestClamp,
            SourceSize = (w, h),
            Width = w,
            Height = h,
            Levels = [MakeSolidRgba(w, h, r, 128, 64, 255)],
        };

        var repacked = false;
        pages.OnRepack = moves => repacked = moves.Count > 0;

        // Pack two 12x4 sprites (14x6 with 1px nearest border -> tops[0] = 12), then remove the first to leave a hole.
        var first = pages.Add(MakeAtlasSprite(12, 4, 200));
        var second = pages.Add(MakeAtlasSprite(12, 4, 100));
        pages.Remove(first);
        Assert.Single(pages.Holes(0));

        var revBefore = pages.Revision;
        var texBefore = pages.Groups[0];

        // A 12x10 sprite (14x12 with border) triggers Repack (moving second from y=6 to y=0 and replacing the GPU atlas),
        // then still cannot fit in the 10px remaining height and fails Reserve due to the 1-layer budget.
        Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(MakeAtlasSprite(12, 10, 50)));

        Assert.True(repacked, "Expected AddPacked to repack the atlas before hitting the layer budget.");
        Assert.Empty(pages.Holes(0));
        Assert.NotSame(texBefore, pages.Groups[0]);
        Assert.True(pages.Revision > revBefore,
            $"Expected Revision to advance after Repack replaced the GPU atlas (before={revBefore}, after={pages.Revision}).");
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("texture-compression-bc", "wrap/bc7-rgba-unorm-srgb/512", "wrap/bc7-rgba-unorm/512", GpuTextureFormat.Bc7RgbaUnormSrgb, GpuTextureFormat.Bc7RgbaUnorm)]
    [InlineData("texture-compression-astc", "wrap/astc-4x4-unorm-srgb/512", "wrap/astc-4x4-unorm/512", GpuTextureFormat.Astc4x4UnormSrgb, GpuTextureFormat.Astc4x4Unorm)]
    public async Task TexturePagesBudgetLookupHonorsLogicalAndLegacyRgba8KeysOnCompressedGroups(
        string feature,
        string exactSrgbKey,
        string exactLinearKey,
        GpuTextureFormat srgbFmt,
        GpuTextureFormat linearFmt)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var dev = new RecordingAstcDevice(native.Device, feature);
        using var session = GpuSession.CreateBorrowed(dev);

        var srgbTex = BlockTextureCodec.TranscodeMipChain(MakeFullMipRgbaTexture(512, TextureColorSpace.Srgb, 200, 100, 50, 255), srgbFmt);
        var linearTex = BlockTextureCodec.TranscodeMipChain(MakeFullMipRgbaTexture(512, TextureColorSpace.Linear, 128, 128, 255, 255), linearFmt);

        // 1) Legacy uncompressed keys (wrap/rgba8unorm-srgb/512 and wrap/rgba8unorm/512) apply to compressed groups.
        using (var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1))
        {
            pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal)
            {
                ["wrap/rgba8unorm-srgb/512"] = 349_552UL,
                ["wrap/rgba8unorm/512"] = 349_552UL,
            };
            Assert.Equal(349_552UL, pages.Stats().Single(s => s.Key == exactSrgbKey).Bytes.Budget);
            Assert.Equal(349_552UL, pages.Stats().Single(s => s.Key == exactLinearKey).Bytes.Budget);
            pages.Add(srgbTex);
            Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(srgbTex));
            pages.Add(linearTex);
            Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(linearTex));
        }

        // 2) Format-agnostic logical keys (wrap/srgb/512 and wrap/linear/512) apply and exact keys override them.
        using (var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1))
        {
            pages.Budgets = new Dictionary<string, ulong>(StringComparer.Ordinal)
            {
                ["wrap/srgb/512"] = 349_552UL,
                ["wrap/linear/512"] = 349_552UL,
                [exactSrgbKey] = 2UL * 349_552UL,
            };
            Assert.Equal(2UL * 349_552UL, pages.Stats().Single(s => s.Key == exactSrgbKey).Bytes.Budget);
            Assert.Equal(349_552UL, pages.Stats().Single(s => s.Key == exactLinearKey).Bytes.Budget);
            pages.Add(srgbTex);
            pages.Add(srgbTex);
            Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(srgbTex));
            pages.Add(linearTex);
            Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(linearTex));
        }
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb)]
    [InlineData(GpuTextureFormat.Bc4RUnorm)]
    [InlineData(GpuTextureFormat.Bc5RgUnorm)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb)]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb)]
    public void BlockTextureCodecParallelEncodeIsBitExactWithSequentialBlockRows(GpuTextureFormat format)
    {
        // 130x130 spans 33x33 = 1089 blocks (>= 1024 parallel threshold) and exercises non-4-aligned edge clamping.
        const int w = 130;
        const int h = 130;
        var rgba = MakeSmoothGradientRgba(w, h, varyingAlpha: true);

        var parallel = BlockTextureCodec.Encode(rgba, w, h, format);

        // Encode each 4-pixel-tall strip individually (33 blocks < 1024 -> guaranteed sequential) and concatenate.
        var byCount = (h + 3) >> 2;
        var (_, _, blockBytesU) = format.BlockFootprint();
        var rowBytes = ((w + 3) >> 2) * (int)blockBytesU;
        var sequential = new byte[byCount * rowBytes];
        for (var by = 0; by < byCount; by++)
        {
            var stripH = Math.Min(4, h - by * 4);
            var strip = rgba.AsSpan(by * 4 * w * 4, stripH * w * 4);
            var rowEncoded = BlockTextureCodec.Encode(strip, w, stripH, format);
            rowEncoded.CopyTo(sequential, by * rowBytes);
        }

        Assert.Equal(sequential, parallel);
    }
}
