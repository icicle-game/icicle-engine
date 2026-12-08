using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Icicle.Core;
using Icicle.Render.Gi;

namespace Icicle.Importers.Tests;

public sealed class EnvMapImporterTests
{
    private static (byte R, byte G, byte B, byte E) FloatToRgbe(float r, float g, float b)
    {
        var max = MathF.Max(r, MathF.Max(g, b));
        if (max < 1e-32f) return (0, 0, 0, 0);
        var exp = (int)MathF.Floor(MathF.Log2(max)) + 1;
        var scale = MathF.ScaleB(256f, -exp);
        return (
            (byte)Math.Clamp((int)(r * scale), 0, 255),
            (byte)Math.Clamp((int)(g * scale), 0, 255),
            (byte)Math.Clamp((int)(b * scale), 0, 255),
            (byte)Math.Clamp(exp + 128, 1, 255));
    }

    private static byte[] BuildHdr(
        int width,
        int height,
        Func<int, int, (float R, float G, float B)> pixel,
        string format = "32-bit_rle_rgbe",
        bool adaptiveRle = true,
        bool legacyRle = false,
        float? exposure = null,
        string resolutionLine = "")
    {
        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        WriteAscii("#?RADIANCE\n");
        WriteAscii($"FORMAT={format}\n");
        if (exposure is { } ex) WriteAscii($"EXPOSURE={ex.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n");
        WriteAscii("\n");
        WriteAscii(resolutionLine.Length > 0 ? resolutionLine + "\n" : $"-Y {height} +X {width}\n");

        var expMul = exposure ?? 1f;
        var ch = new byte[4][];
        for (var c = 0; c < 4; c++) ch[c] = new byte[width];

        for (var y = 0; y < height; y++)
        {
            if (adaptiveRle && width >= 8)
            {
                ms.WriteByte(2);
                ms.WriteByte(2);
                ms.WriteByte((byte)((width >> 8) & 0xFF));
                ms.WriteByte((byte)(width & 0xFF));
                for (var x = 0; x < width; x++)
                {
                    var (r, g, b) = pixel(x, y);
                    var (br, bg, bb, be) = FloatToRgbe(r * expMul, g * expMul, b * expMul);
                    ch[0][x] = br; ch[1][x] = bg; ch[2][x] = bb; ch[3][x] = be;
                }
                for (var c = 0; c < 4; c++)
                {
                    var x = 0;
                    while (x < width)
                    {
                        var run = 1;
                        while (x + run < width && run < 127 && ch[c][x + run] == ch[c][x]) run++;
                        if (run >= 3)
                        {
                            ms.WriteByte((byte)(128 + run));
                            ms.WriteByte(ch[c][x]);
                            x += run;
                        }
                        else
                        {
                            var lit = 0;
                            while (x + lit < width && lit < 128)
                            {
                                if (x + lit + 2 < width && ch[c][x + lit] == ch[c][x + lit + 1] && ch[c][x + lit] == ch[c][x + lit + 2])
                                    break;
                                lit++;
                            }
                            ms.WriteByte((byte)lit);
                            ms.Write(ch[c], x, lit);
                            x += lit;
                        }
                    }
                }
            }
            else if (legacyRle)
            {
                var x = 0;
                while (x < width)
                {
                    var p0 = pixel(x, y);
                    var (br, bg, bb, be) = FloatToRgbe(p0.R * expMul, p0.G * expMul, p0.B * expMul);
                    ms.WriteByte(br); ms.WriteByte(bg); ms.WriteByte(bb); ms.WriteByte(be);
                    var run = 1;
                    while (x + run < width && run < 255)
                    {
                        var pn = pixel(x + run, y);
                        var q = FloatToRgbe(pn.R * expMul, pn.G * expMul, pn.B * expMul);
                        if (q != (br, bg, bb, be)) break;
                        run++;
                    }
                    if (run > 1)
                    {
                        ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte((byte)(run - 1));
                    }
                    x += run;
                }
            }
            else
            {
                for (var x = 0; x < width; x++)
                {
                    var (r, g, b) = pixel(x, y);
                    var (br, bg, bb, be) = FloatToRgbe(r * expMul, g * expMul, b * expMul);
                    ms.WriteByte(br); ms.WriteByte(bg); ms.WriteByte(bb); ms.WriteByte(be);
                }
            }
        }
        return ms.ToArray();
    }

    private static byte[] ExrApplyReorderAndPredictor(ReadOnlySpan<byte> raw)
    {
        var n = raw.Length;
        var outBuf = new byte[n];
        var half = (n + 1) / 2;
        var t1 = 0;
        var t2 = half;
        for (var i = 0; i < n; i++)
        {
            if ((i & 1) == 0) outBuf[t1++] = raw[i];
            else outBuf[t2++] = raw[i];
        }
        for (var i = n - 1; i >= 1; i--)
            outBuf[i] = unchecked((byte)(outBuf[i] - outBuf[i - 1] + 128));
        return outBuf;
    }

    private static byte[] ExrRleCompress(ReadOnlySpan<byte> src)
    {
        using var ms = new MemoryStream();
        var i = 0;
        while (i < src.Length)
        {
            var run = 1;
            while (i + run < src.Length && run < 127 && src[i + run] == src[i]) run++;
            if (run >= 3)
            {
                ms.WriteByte((byte)(run - 1));
                ms.WriteByte(src[i]);
                i += run;
            }
            else
            {
                var start = i;
                var lit = 0;
                while (i + lit < src.Length && lit < 127)
                {
                    if (i + lit + 2 < src.Length && src[i + lit] == src[i + lit + 1] && src[i + lit] == src[i + lit + 2])
                        break;
                    lit++;
                }
                ms.WriteByte(unchecked((byte)(sbyte)(-lit)));
                ms.Write(src.Slice(start, lit));
                i += lit;
            }
        }
        return ms.ToArray();
    }

    private static byte[] BuildExr(
        int width,
        int height,
        byte compression,
        int pixelType,
        (string Name, Func<int, int, float> Eval)[] channels,
        uint versionFlags = 2u)
    {
        // EXR channels must be sorted alphabetically by name.
        var sorted = channels.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
        using var ms = new MemoryStream();
        void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
        void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        void WriteU64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); ms.Write(b); }
        void WriteCStr(string s) { ms.Write(Encoding.ASCII.GetBytes(s)); ms.WriteByte(0); }

        WriteU32(20000630u); // magic
        WriteU32(versionFlags);

        // channels attribute
        WriteCStr("channels");
        WriteCStr("chlist");
        using var chMs = new MemoryStream();
        Span<byte> meta = stackalloc byte[16];
        foreach (var (name, _) in sorted)
        {
            chMs.Write(Encoding.ASCII.GetBytes(name));
            chMs.WriteByte(0);
            meta.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(0, 4), pixelType);
            meta[4] = 0; // pLinear
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(8, 4), 1); // xSampling
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(12, 4), 1); // ySampling
            chMs.Write(meta);
        }
        chMs.WriteByte(0);
        var chBytes = chMs.ToArray();
        WriteI32(chBytes.Length);
        ms.Write(chBytes);

        // compression attribute
        WriteCStr("compression");
        WriteCStr("compression");
        WriteI32(1);
        ms.WriteByte(compression);

        // dataWindow attribute
        WriteCStr("dataWindow");
        WriteCStr("box2i");
        WriteI32(16);
        WriteI32(0); WriteI32(0); WriteI32(width - 1); WriteI32(height - 1);

        // lineOrder attribute
        WriteCStr("lineOrder");
        WriteCStr("lineOrder");
        WriteI32(1);
        ms.WriteByte(0); // INCREASING_Y

        // End of header
        ms.WriteByte(0);

        var linesPerBlock = compression == 3 ? 16 : 1;
        var chunkCount = (height + linesPerBlock - 1) / linesPerBlock;
        var offsetTablePos = ms.Position;
        for (var i = 0; i < chunkCount; i++) WriteU64(0);

        var offsets = new ulong[chunkCount];
        var bpp = pixelType == 1 ? 2 : 4;
        for (var c = 0; c < chunkCount; c++)
        {
            offsets[c] = (ulong)ms.Position;
            var y0 = c * linesPerBlock;
            var lines = Math.Min(linesPerBlock, height - y0);
            var raw = new byte[lines * sorted.Length * width * bpp];
            var at = 0;
            for (var dy = 0; dy < lines; dy++)
            {
                var y = y0 + dy;
                foreach (var (_, eval) in sorted)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var val = eval(x, y);
                        if (pixelType == 1)
                        {
                            var hBits = BitConverter.HalfToUInt16Bits((Half)val);
                            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(at, 2), hBits);
                            at += 2;
                        }
                        else
                        {
                            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(at, 4), val);
                            at += 4;
                        }
                    }
                }
            }

            byte[] payload = compression switch
            {
                0 => raw,
                1 => TryCompress(ExrRleCompress(ExrApplyReorderAndPredictor(raw)), raw),
                2 or 3 => TryCompress(TestHelpers.ZlibCompress(ExrApplyReorderAndPredictor(raw)), raw),
                _ => raw,
            };

            WriteI32(y0);
            WriteI32(payload.Length);
            ms.Write(payload);
        }

        var result = ms.ToArray();
        for (var i = 0; i < chunkCount; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan((int)offsetTablePos + i * 8, 8), offsets[i]);
        return result;
    }

    private static byte[] TryCompress(byte[] compressed, byte[] raw) =>
        compressed.Length < raw.Length ? compressed : raw;

    [Fact]
    public void HdrCodec_DecodesAdaptiveRleLegacyRleUncompressedExposureAndXyze()
    {
        // Adaptive RLE + EXPOSURE=2.0 (divider)
        var adaptive = BuildHdr(16, 4, (x, y) => x < 8 ? (4.0f, 1.0f, 0.25f) : (0.5f, 8.0f, 2.0f), adaptiveRle: true, exposure: 2.0f);
        Assert.True(HdrCodec.IsHdr(adaptive));
        var decA = HdrCodec.Decode(adaptive);
        Assert.Equal(16, decA.Width);
        Assert.Equal(4, decA.Height);
        Assert.InRange(decA.Rgb[0], 3.8f, 4.2f);
        Assert.InRange(decA.Rgb[1], 0.9f, 1.1f);
        Assert.InRange(decA.Rgb[2], 0.2f, 0.3f);
        var rightIdx = (2 * 16 + 10) * 3;
        Assert.InRange(decA.Rgb[rightIdx], 0.45f, 0.55f);
        Assert.InRange(decA.Rgb[rightIdx + 1], 7.7f, 8.3f);
        Assert.InRange(decA.Rgb[rightIdx + 2], 1.9f, 2.1f);

        // Uncompressed small scanline (width < 8)
        var uncomp = BuildHdr(4, 2, (x, y) => (x + 1f, y + 0.5f, 2f), adaptiveRle: false);
        var decU = HdrCodec.Decode(uncomp);
        Assert.Equal(4, decU.Width);
        Assert.InRange(decU.Rgb[(1 * 4 + 3) * 3], 3.9f, 4.1f);

        // Legacy RLE scanline
        var legacy = BuildHdr(12, 2, (x, _) => x < 6 ? (2f, 0f, 0f) : (0f, 0f, 6f), adaptiveRle: false, legacyRle: true);
        var decL = HdrCodec.Decode(legacy);
        Assert.InRange(decL.Rgb[0], 1.9f, 2.1f);
        Assert.InRange(decL.Rgb[9 * 3 + 2], 5.8f, 6.2f);

        // XYZE -> Rec.709 RGB (D65 white XYZ = (0.95047, 1.0, 1.08883) -> RGB ≈ (1, 1, 1))
        var xyze = BuildHdr(8, 2, (_, _) => (0.95047f, 1.0f, 1.08883f), format: "32-bit_rle_xyze", adaptiveRle: true);
        var decX = HdrCodec.Decode(xyze);
        Assert.InRange(decX.Rgb[0], 0.95f, 1.05f);
        Assert.InRange(decX.Rgb[1], 0.95f, 1.05f);
        Assert.InRange(decX.Rgb[2], 0.95f, 1.05f);

        // Malformed inputs fail closed.
        Assert.Throws<InvalidDataException>(() => HdrCodec.Decode(Encoding.ASCII.GetBytes("NOT_HDR\n\n-Y 1 +X 1\n")));
        Assert.Throws<InvalidDataException>(() => HdrCodec.Decode(adaptive.AsSpan(0, adaptive.Length - 10)));
        Assert.Throws<InvalidDataException>(() => HdrCodec.Decode(BuildHdr(8, 2, (_, _) => (1f, 1f, 1f), format: "32-bit_rle_unknown")));
    }

    [Theory]
    [InlineData(0, 1)] // NONE, HALF
    [InlineData(0, 2)] // NONE, FLOAT
    [InlineData(1, 1)] // RLE, HALF
    [InlineData(1, 2)] // RLE, FLOAT
    [InlineData(2, 1)] // ZIPS, HALF
    [InlineData(2, 2)] // ZIPS, FLOAT
    [InlineData(3, 1)] // ZIP (16-line blocks), HALF
    [InlineData(3, 2)] // ZIP (16-line blocks), FLOAT
    public void ExrCodec_DecodesSupportedCompressionsAndHalfFloatChannels(byte compression, int pixelType)
    {
        const int w = 24;
        const int h = 20; // spans 2 ZIP blocks (16 + 4)
        var exr = BuildExr(
            w,
            h,
            compression,
            pixelType,
            [
                ("R", (x, y) => x < 12 ? 3.5f : 0.25f),
                ("G", (x, y) => y < 10 ? 1.5f : 6.0f),
                ("B", (x, y) => 0.5f + (x + y) * 0.05f),
                ("A", (_, _) => 1.0f),
            ]);

        Assert.True(ExrCodec.IsExr(exr));
        var decoded = ExrCodec.Decode(exr);
        Assert.Equal(w, decoded.Width);
        Assert.Equal(h, decoded.Height);

        var i0 = (2 * w + 4) * 3;
        Assert.InRange(decoded.Rgb[i0], 3.45f, 3.55f);
        Assert.InRange(decoded.Rgb[i0 + 1], 1.45f, 1.55f);
        Assert.InRange(decoded.Rgb[i0 + 2], 0.78f, 0.82f);

        var i1 = (18 * w + 18) * 3;
        Assert.InRange(decoded.Rgb[i1], 0.23f, 0.27f);
        Assert.InRange(decoded.Rgb[i1 + 1], 5.95f, 6.05f);
        Assert.InRange(decoded.Rgb[i1 + 2], 2.25f, 2.35f);
    }

    [Fact]
    public void ExrCodec_DecodesLuminanceYChannelSanitizesNonFiniteAndRejectsUnsupportedVariants()
    {
        // Luminance Y channel + NaN/Inf/negative sanitization
        var lumExr = BuildExr(8, 4, 2, 2, [
            ("Y", (x, _) => x switch { 0 => 4.25f, 1 => float.NaN, 2 => -3f, 3 => float.PositiveInfinity, _ => 1.5f }),
        ]);
        var dec = ExrCodec.Decode(lumExr);
        Assert.InRange(dec.Rgb[0], 4.2f, 4.3f);
        Assert.InRange(dec.Rgb[1], 4.2f, 4.3f);
        Assert.InRange(dec.Rgb[2], 4.2f, 4.3f);
        // NaN, negative, +Inf sanitized to finite non-negative (0 for NaN/negative, finite for +Inf)
        Assert.Equal(0f, dec.Rgb[3]);
        Assert.Equal(0f, dec.Rgb[6]);
        Assert.True(float.IsFinite(dec.Rgb[9]) && dec.Rgb[9] >= 0f);

        // Unsupported compression variants fail closed with explicit compression name.
        foreach (var (code, expectedName) in new (byte, string)[] { (4, "PIZ"), (5, "PXR24"), (6, "B44"), (7, "B44A"), (8, "DWAA"), (9, "DWAB") })
        {
            var badComp = BuildExr(4, 2, code, 1, [("R", (_, _) => 1f), ("G", (_, _) => 1f), ("B", (_, _) => 1f)]);
            var ex = Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(badComp));
            Assert.Contains(expectedName, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Tiled, deep, and multi-part flags fail closed explicitly.
        var tiled = BuildExr(4, 2, 0, 1, [("R", (_, _) => 1f), ("G", (_, _) => 1f), ("B", (_, _) => 1f)], versionFlags: 2u | 0x200u);
        Assert.Contains("tiled", Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(tiled)).Message, StringComparison.OrdinalIgnoreCase);

        var deep = BuildExr(4, 2, 0, 1, [("R", (_, _) => 1f), ("G", (_, _) => 1f), ("B", (_, _) => 1f)], versionFlags: 2u | 0x800u);
        Assert.Contains("deep", Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(deep)).Message, StringComparison.OrdinalIgnoreCase);

        var multi = BuildExr(4, 2, 0, 1, [("R", (_, _) => 1f), ("G", (_, _) => 1f), ("B", (_, _) => 1f)], versionFlags: 2u | 0x1000u);
        Assert.Contains("multi-part", Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(multi)).Message, StringComparison.OrdinalIgnoreCase);

        // Truncated payload fails closed.
        Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(lumExr.AsSpan(0, 20)));
    }

    [Fact]
    public async Task EnvMapImporter_ImportsHdrAndExrIntoBakedEnvMapArtifact()
    {
        var hdrBytes = BuildHdr(32, 16, (_, y) => y < 8 ? (0.2f, 0.6f, 2.4f) : (0.5f, 0.25f, 0.08f));
        var exrBytes = BuildExr(32, 16, 3, 1, [
            ("R", (_, y) => y < 8 ? 0.2f : 0.5f),
            ("G", (_, y) => y < 8 ? 0.6f : 0.25f),
            ("B", (_, y) => y < 8 ? 2.4f : 0.08f),
        ]);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]>
        {
            ["sky.hdr"] = hdrBytes,
            ["sky.exr"] = exrBytes,
        });

        Assert.Equal("icicle.envMap", EnvMapImporter.Definition.Id);
        Assert.Contains(".hdr", EnvMapImporter.Definition.Extensions);
        Assert.Contains(".exr", EnvMapImporter.Definition.Extensions);

        var hdrRes = await ImportPipeline.ImportAssetAsync(EnvMapImporter.Definition, "sky.hdr", p => source.ReadAsync(p));
        var exrRes = await ImportPipeline.ImportAssetAsync(EnvMapImporter.Definition, "sky.exr", p => source.ReadAsync(p));

        var hdrEnv = BakedEnvMapCodec.Decode(hdrRes.Assets[""]);
        var exrEnv = BakedEnvMapCodec.Decode(exrRes.Assets[""]);

        Assert.Equal(EnvMapCache.Size, hdrEnv.Size);
        Assert.Equal(9, hdrEnv.Levels.Count);
        Assert.True(hdrEnv.SkyAmbient.Z > hdrEnv.GroundAmbient.Z * 5f);
        Assert.True(Vector3.Distance(hdrEnv.SkyAmbient, exrEnv.SkyAmbient) < 0.05f,
            $"HDR ({hdrEnv.SkyAmbient}) and EXR ({exrEnv.SkyAmbient}) SkyAmbient should match");
        Assert.True(Vector3.Distance(hdrEnv.GroundAmbient, exrEnv.GroundAmbient) < 0.05f,
            $"HDR ({hdrEnv.GroundAmbient}) and EXR ({exrEnv.GroundAmbient}) GroundAmbient should match");
    }

    [Fact]
    public void ExrCodec_RejectsChannelBombsOverflowSizesAndTruncatedUncompressedBeforeAllocation()
    {
        // 1) 1000-channel EXR bomb must fail closed with InvalidDataException.
        var manyChannels = new (string Name, Func<int, int, float> Eval)[1000];
        manyChannels[0] = ("R", (_, _) => 1f);
        manyChannels[1] = ("G", (_, _) => 1f);
        manyChannels[2] = ("B", (_, _) => 1f);
        for (var i = 3; i < manyChannels.Length; i++)
            manyChannels[i] = ($"C{i:D4}", (_, _) => 0f);
        var bombExr = BuildExr(2, 2, 0, 1, manyChannels);
        Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(bombExr));

        // 2) attrSize = int.MaxValue must throw InvalidDataException (not ArgumentOutOfRangeException from signed int overflow).
        using (var ms = new MemoryStream())
        {
            Span<byte> b4 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b4, 20000630u); ms.Write(b4);
            BinaryPrimitives.WriteUInt32LittleEndian(b4, 2u); ms.Write(b4);
            ms.Write(Encoding.ASCII.GetBytes("bad\0"));
            ms.Write(Encoding.ASCII.GetBytes("raw\0"));
            BinaryPrimitives.WriteInt32LittleEndian(b4, int.MaxValue); ms.Write(b4);
            ms.WriteByte(0);
            var badAttr = ms.ToArray();
            Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(badAttr));
        }

        // 3) packedSize = int.MaxValue in scanline block must throw InvalidDataException (not ArgumentOutOfRangeException).
        var valid = BuildExr(4, 2, 0, 1, [("R", (_, _) => 1f), ("G", (_, _) => 1f), ("B", (_, _) => 1f)]);
        var badPacked = (byte[])valid.Clone();
        // Locate first scanline block from the offset table right after header null terminator.
        var p = 8;
        while (badPacked[p] != 0)
        {
            while (badPacked[p++] != 0) { }
            while (badPacked[p++] != 0) { }
            var sz = BinaryPrimitives.ReadInt32LittleEndian(badPacked.AsSpan(p, 4));
            p += 4 + sz;
        }
        p++; // skip header null terminator
        var firstOff = (int)BinaryPrimitives.ReadUInt64LittleEndian(badPacked.AsSpan(p, 8));
        BinaryPrimitives.WriteInt32LittleEndian(badPacked.AsSpan(firstOff + 4, 4), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(badPacked));

        // 4) Uncompressed EXR claiming 4096x4096 in a tiny buffer must reject BEFORE allocating a 192MB rgb buffer.
        using (var ms = new MemoryStream())
        {
            void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
            void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); ms.Write(b); }
            void WriteCStr(string s) { ms.Write(Encoding.ASCII.GetBytes(s)); ms.WriteByte(0); }
            WriteU32(20000630u);
            WriteU32(2u);
            WriteCStr("channels"); WriteCStr("chlist");
            using var chMs = new MemoryStream();
            Span<byte> meta = stackalloc byte[16];
            foreach (var name in new[] { "B", "G", "R" })
            {
                chMs.Write(Encoding.ASCII.GetBytes(name)); chMs.WriteByte(0);
                meta.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(0, 4), 1);
                BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(8, 4), 1);
                BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(12, 4), 1);
                chMs.Write(meta);
            }
            chMs.WriteByte(0);
            var chBytes = chMs.ToArray();
            WriteI32(chBytes.Length); ms.Write(chBytes);
            WriteCStr("compression"); WriteCStr("compression"); WriteI32(1); ms.WriteByte(0);
            WriteCStr("dataWindow"); WriteCStr("box2i"); WriteI32(16);
            WriteI32(0); WriteI32(0); WriteI32(4095); WriteI32(4095);
            ms.WriteByte(0);
            // Provide a valid-length offset table (4096 * 8 = 32768 bytes) but no pixel payloads.
            ms.Write(new byte[4096 * 8]);
            var tinyUncomp = ms.ToArray();

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<InvalidDataException>(() => ExrCodec.Decode(tinyUncomp));
            var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.True(allocDelta < 1024 * 1024, $"Expected CompNone rejection before rgb allocation, allocated {allocDelta} bytes.");
        }
    }

    [Fact]
    public void HdrCodec_RejectsLegacyRleShiftOverflowAndTruncatedLargeHeaderBeforeAllocation()
    {
        // 1) Legacy RLE 4th consecutive marker (rshift = 24) with e = 128 overflows signed int if shifted as 32-bit int.
        using (var ms = new MemoryStream())
        {
            ms.Write(Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 4\n"));
            ms.Write([128, 128, 128, 129]); // px 0 -> 1
            ms.Write([1, 1, 1, 1]);         // rshift=0: +1 (px -> 2)
            ms.Write([1, 1, 1, 0]);         // rshift=8: +0
            ms.Write([1, 1, 1, 0]);         // rshift=16: +0
            ms.Write([1, 1, 1, 128]);       // rshift=24: 128 << 24 overflows int32 negative!
            ms.Write([128, 128, 128, 129]); // px 2 -> 3
            ms.Write([128, 128, 128, 129]); // px 3 -> 4
            var badRle = ms.ToArray();
            Assert.Throws<InvalidDataException>(() => HdrCodec.Decode(badRle));
        }

        // 2) Tiny HDR claiming 16384x4096 (64M pixels -> 768 MB rgb) must reject before allocating rgb.
        var tinyBomb = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 16384 +X 4096\n12345678");
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => HdrCodec.Decode(tinyBomb));
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(allocDelta < 1024 * 1024, $"Expected HDR size pre-check before rgb allocation, allocated {allocDelta} bytes.");
    }

    [Fact]
    public async Task EnvMapImporter_ClampsExtremeExposureSoBakedRadianceStaysFiniteAndNonZero()
    {
        var hdrBytes = BuildHdr(16, 8, (_, _) => (0.5f, 0.5f, 0.5f));
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]>
        {
            ["sky.hdr"] = hdrBytes,
            ["sky.hdr.import"] = Encoding.UTF8.GetBytes("exposure = 200.0\nmaxLuminance = 32.0\n"),
        });

        var permissive = new ImporterDefinition(
            EnvMapImporter.Id,
            EnvMapImporter.Version,
            [".hdr"],
            ["icicle.envMap"],
            EnvMapImporter.Definition.ImportAsync,
            settingsSchema: new System.Text.Json.Nodes.JsonObject { ["type"] = "object" },
            defaults: new System.Text.Json.Nodes.JsonObject());

        var result = await ImportPipeline.ImportAssetAsync(
            permissive,
            "sky.hdr",
            p => source.ReadAsync(p));
        var baked = BakedEnvMapCodec.Decode(result.Assets[""]);

        Assert.True(float.IsFinite(baked.SkyAmbient.X) && baked.SkyAmbient.X > 10f,
            $"Expected clamped high exposure to saturate cleanly (not overflow to Infinity->0), got SkyAmbient={baked.SkyAmbient}");
        Assert.True(float.IsFinite(baked.GroundAmbient.X) && baked.GroundAmbient.X > 10f,
            $"Expected finite bright GroundAmbient, got {baked.GroundAmbient}");
        Assert.All(baked.Sh9, c => Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z)));
    }
}
