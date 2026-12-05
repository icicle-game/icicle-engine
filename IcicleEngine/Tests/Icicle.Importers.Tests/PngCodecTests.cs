using System.Buffers.Binary;
using System.Text;

namespace Icicle.Importers.Tests;

public sealed class PngCodecTests
{
    public static TheoryData<string, int, int, int, int, int, int, string> GoldenPngCases() => new()
    {
        { "png-0-8", 37, 29, 0, 8, 0, 1, "f8bd84dcc950dba2" },
        { "png-0-8-interlaced", 37, 29, 0, 8, 1, 3, "c31556f72f8c19b4" },
        { "png-0-16", 37, 29, 0, 16, 0, 1, "f32af81ebbfcf271" },
        { "png-0-16-interlaced", 37, 29, 0, 16, 1, 3, "b8578f0529c45dbb" },
        { "png-2-8", 37, 29, 2, 8, 0, 1, "9332319cbc5fdc7d" },
        { "png-2-8-interlaced", 37, 29, 2, 8, 1, 3, "1c9b0023553894c0" },
        { "png-2-16", 37, 29, 2, 16, 0, 1, "f4a625323a2b12ac" },
        { "png-2-16-interlaced", 37, 29, 2, 16, 1, 3, "aed2cfda0053e857" },
        { "png-3-1", 37, 29, 3, 1, 0, 1, "68896e23227fac2b" },
        { "png-3-2", 37, 29, 3, 2, 0, 1, "1ecbb0fe64bec5dc" },
        { "png-3-4", 37, 29, 3, 4, 0, 1, "872e47ba003470c6" },
        { "png-3-8", 37, 29, 3, 8, 0, 1, "440710a81c9386b6" },
        { "png-3-8-interlaced", 37, 29, 3, 8, 1, 3, "a5a9de200c84b6c6" },
        { "png-4-8", 37, 29, 4, 8, 0, 1, "b56ed82a47c3a718" },
        { "png-4-8-interlaced", 37, 29, 4, 8, 1, 3, "e8076a630974ec71" },
        { "png-4-16", 37, 29, 4, 16, 0, 1, "de4644933c25ffb1" },
        { "png-4-16-interlaced", 37, 29, 4, 16, 1, 3, "0ade38b0f2c054ee" },
        { "png-6-8", 37, 29, 6, 8, 0, 1, "9e1fe214b30f78be" },
        { "png-6-8-interlaced", 37, 29, 6, 8, 1, 3, "67ab376ca33035e9" },
        { "png-6-16", 37, 29, 6, 16, 0, 1, "56f7bae5e716a931" },
        { "png-6-16-interlaced", 37, 29, 6, 16, 1, 3, "7228d2f8f15aae60" },
        { "png-1x1", 1, 1, 6, 8, 0, 1, "1a0f564ddc603945" },
        { "png-1x300", 1, 300, 2, 8, 0, 1, "dcaf93caad7fd20b" },
        { "png-1x1-interlaced", 1, 1, 6, 8, 1, 1, "1a0f564ddc603945" },
        { "png-3x5-interlaced", 3, 5, 4, 8, 1, 1, "8daf87051e79624f" },
    };

    [Theory]
    [MemberData(nameof(GoldenPngCases))]
    public void DecodesAllColorTypesDepthsAndInterlaceMatchingGoldenDigests(
        string name, int width, int height, int colorType, int depth, int interlace, int chunks, string expectedDigest)
    {
        byte[]? palette = colorType == 3 ? TestHelpers.BuildPalette(1 << depth) : null;
        byte[] bytes = TestHelpers.BuildSyntheticPng(width, height, depth, colorType, interlace, palette, chunks: chunks);
        Assert.True(PngCodec.IsPng(bytes));
        DecodedImage img = PngCodec.Decode(bytes);
        Assert.Equal((name, width, height, expectedDigest), (name, img.Width, img.Height, TestHelpers.Sha256Prefix(img.Pixels)));
    }

    [Fact]
    public void DecodesTransparencyKeysAndPaletteAlphaMatchingGoldenDigests()
    {
        byte[] palAlpha = TestHelpers.BuildSyntheticPng(
            23, 9, 8, 3,
            palette: TestHelpers.BuildPalette(256),
            transparency: TestHelpers.BuildPalette(30));
        Assert.Equal("96eab9d47c7f11f7", TestHelpers.Sha256Prefix(PngCodec.Decode(palAlpha).Pixels));

        byte[] palAlpha1 = TestHelpers.BuildSyntheticPng(
            17, 5, 1, 3,
            palette: TestHelpers.BuildPalette(2),
            transparency: [7]);
        Assert.Equal("030ce8848bf7d9c9", TestHelpers.Sha256Prefix(PngCodec.Decode(palAlpha1).Pixels));

        byte[] rgbKey = TestHelpers.BuildSyntheticPng(
            9, 9, 8, 2,
            transparency: [0, 1, 0, 2, 0, 3]);
        Assert.Equal("fb852c4c049dc17f", TestHelpers.Sha256Prefix(PngCodec.Decode(rgbKey).Pixels));

        byte[] grayKey = TestHelpers.BuildSyntheticPng(
            21, 13, 2, 0, interlace: 1,
            transparency: [0, 1]);
        Assert.Equal("9ce5d53a4564087f", TestHelpers.Sha256Prefix(PngCodec.Decode(grayKey).Pixels));

        byte[] rgb16Key = TestHelpers.BuildSyntheticPng(
            3, 1, 16, 2,
            rows: [0, 1, 2, 3, 4, 5, 6, 1, 2, 3, 4, 5, 7, 1, 2, 3, 4, 5, 6],
            transparency: [1, 2, 3, 4, 5, 6]);
        DecodedImage decoded16 = PngCodec.Decode(rgb16Key);
        Assert.Equal("5d9debd1da527c06", TestHelpers.Sha256Prefix(decoded16.Pixels));
        Assert.Equal(new byte[] { 1, 3, 5, 0, 1, 3, 5, 255, 1, 3, 5, 0 }, decoded16.Pixels);
    }

    [Theory]
    [InlineData(1, new byte[] { 0b10110000 }, new byte[] { 255, 0, 255, 255, 0 })]
    [InlineData(2, new byte[] { 0b00011011, 0b01000000 }, new byte[] { 0, 85, 170, 255, 85 })]
    [InlineData(4, new byte[] { 0x01, 0x8f, 0x70 }, new byte[] { 0, 17, 136, 255, 119 })]
    public void ExpandsSubByteGrayscaleFullRange(int depth, byte[] row, byte[] expectedGrays)
    {
        byte[] rows = [0, .. row];
        byte[] png = TestHelpers.BuildSyntheticPng(5, 1, depth, colorType: 0, rows: rows);
        DecodedImage img = PngCodec.Decode(png);
        for (int i = 0; i < expectedGrays.Length; i++)
        {
            byte g = expectedGrays[i];
            Assert.Equal(g, img.Pixels[i * 4]);
            Assert.Equal(g, img.Pixels[i * 4 + 1]);
            Assert.Equal(g, img.Pixels[i * 4 + 2]);
            Assert.Equal(255, img.Pixels[i * 4 + 3]);
        }
    }

    [Fact]
    public void IgnoresSuggestedPaletteOnTrueColorPngAndIgnoresLateOrDuplicateTransparency()
    {
        var suggested = new byte[768];
        Array.Fill(suggested, (byte)9);
        byte[] rgb = TestHelpers.BuildSyntheticPng(2, 1, 8, 2, palette: suggested, rows: [0, 10, 20, 30, 40, 50, 60]);
        Assert.Equal(new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 }, PngCodec.Decode(rgb).Pixels);

        // Trailing data beyond image size is ignored.
        var bigRows = new byte[100_000];
        Array.Fill(bigRows, (byte)7);
        bigRows[0] = 0;
        byte[] extra = TestHelpers.BuildSyntheticPng(2, 1, 8, 6, chunks: 9, rows: bigRows);
        Assert.Equal(new byte[] { 7, 7, 7, 7, 7, 7, 7, 7 }, PngCodec.Decode(extra).Pixels);

        // Wrong-length tRNS and tRNS on color types with alpha are ignored.
        var zeroRows = new byte[4 * (4 * 4 + 1)];
        byte[] badLen = TestHelpers.BuildSyntheticPng(4, 4, 8, 2, transparency: [0, 0], rows: zeroRows);
        byte[] plain = TestHelpers.BuildSyntheticPng(4, 4, 8, 2, rows: zeroRows);
        Assert.Equal(PngCodec.Decode(plain).Pixels, PngCodec.Decode(badLen).Pixels);

        // tRNS after IDAT is ignored; second tRNS before IDAT is ignored.
        byte[] trnsChunk = TestHelpers.PngChunk("tRNS", [0, 0, 0, 0, 0, 0]);
        byte[] idatChunk = TestHelpers.PngChunk("IDAT", TestHelpers.ZlibCompress([0, 0, 0, 0]));
        byte[] lateTrns = TestHelpers.ConcatBytes(
            TestHelpers.PngSignature,
            TestHelpers.PngHeader(1, 1, 8, 2),
            idatChunk,
            trnsChunk,
            TestHelpers.PngChunk("IEND", []));
        Assert.Equal(255, PngCodec.Decode(lateTrns).Pixels[3]);

        byte[] secondTrns = TestHelpers.PngChunk("tRNS", [0, 1, 0, 1, 0, 1]);
        byte[] dupTrns = TestHelpers.ConcatBytes(
            TestHelpers.PngSignature,
            TestHelpers.PngHeader(1, 1, 8, 2),
            trnsChunk,
            secondTrns,
            idatChunk,
            TestHelpers.PngChunk("IEND", []));
        Assert.Equal(0, PngCodec.Decode(dupTrns).Pixels[3]);
    }

    [Fact]
    public void DecodesAllRepositoryRealPngFiles()
    {
        string root = TestHelpers.FindRepoRoot();
        var files = new List<string>();
        files.AddRange(Directory.GetFiles(Path.Combine(root, "Templates", "Particles", "Assets", "Textures"), "*.png"));
        files.AddRange(Directory.GetFiles(Path.Combine(root, "Templates", "Showcase", "Assets", "Textures"), "*.png"));
        foreach (string templateDir in Directory.GetDirectories(Path.Combine(root, "Templates")))
        {
            string goldenDir = Path.Combine(templateDir, "Golden");
            if (Directory.Exists(goldenDir))
                files.AddRange(Directory.GetFiles(goldenDir, "*.png"));
        }

        Assert.True(files.Count >= 10, $"Expected at least 10 repo PNGs, found {files.Count}.");
        foreach (string file in files)
        {
            byte[] raw = File.ReadAllBytes(file);
            Assert.True(PngCodec.IsPng(raw), file);
            DecodedImage img = PngCodec.Decode(raw);
            Assert.True(img.Width > 0 && img.Height > 0, file);
            Assert.Equal(img.Width * img.Height * 4, img.Pixels.Length);
        }
    }

    [Fact]
    public void EncodeRgba8ProducesValidStandardPngWithCrcAndLosslessRoundTrip()
    {
        int width = 37, height = 23;
        var rgba = new byte[width * height * 4];
        var next = TestHelpers.CreateRng(12345);
        for (int i = 0; i < rgba.Length; i++)
            rgba[i] = (byte)(next() >> 24);

        byte[] encoded = PngCodec.EncodeRgba8(width, height, rgba);
        Assert.True(PngCodec.IsPng(encoded));

        // Verify chunk structure and standard IEEE 802.3 CRC32 for every chunk.
        int at = 8;
        var types = new List<string>();
        while (at < encoded.Length)
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(at, 4));
            string type = Encoding.ASCII.GetString(encoded, at + 4, 4);
            types.Add(type);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(at + 8 + len, 4));
            uint computedCrc = ComputeCrc32(encoded.AsSpan(at + 4, 4 + len));
            Assert.Equal(computedCrc, storedCrc);
            at += 12 + len;
        }
        Assert.Equal(encoded.Length, at);
        Assert.Equal("IHDR", types[0]);
        Assert.Contains("IDAT", types);
        Assert.Equal("IEND", types[^1]);

        DecodedImage decoded = PngCodec.Decode(encoded);
        Assert.Equal(width, decoded.Width);
        Assert.Equal(height, decoded.Height);
        Assert.Equal(rgba, decoded.Pixels);
    }

    [Fact]
    public void RejectsMalformedAndBombPngInputs()
    {
        byte[] valid = TestHelpers.BuildSyntheticPng(37, 29, 8, 6);
        byte[] ihdrTag = "IHDR"u8.ToArray();
        byte[] idatTag = "IDAT"u8.ToArray();

        Assert.False(PngCodec.IsPng([]));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode([]));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(valid.AsSpan(0, 8)));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(valid.AsSpan(0, valid.Length - 12)));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.PatchFirst(valid, idatTag, -4, [255, 255, 255, 255])));

        // No IDAT chunks.
        byte[] noPixels = TestHelpers.ConcatBytes(TestHelpers.PngSignature, TestHelpers.PngHeader(37, 29), TestHelpers.PngChunk("IEND", []));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(noPixels));

        // 2B x 2B overflow, 65536 x 65536 bomb (exceeds 1032x deflate ratio), and 0x0 size.
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.PatchFirst(valid, ihdrTag, 4, [127, 255, 255, 255, 127, 255, 255, 255])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.PatchFirst(valid, ihdrTag, 4, [0, 1, 0, 0, 0, 1, 0, 0])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.PatchFirst(valid, ihdrTag, 4, [0, 0, 0, 0])));

        // Invalid bit depth, color type, interlace.
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, depth: 3, compressedData: new byte[9])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, colorType: 5, compressedData: new byte[9])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, interlace: 2, compressedData: new byte[9])));

        // Non-zlib stream, damaged zlib stream, truncated zlib stream, too few rows, unknown filter.
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(37, 29, compressedData: new byte[900])));
        byte[] compressed = TestHelpers.ZlibCompress(TestHelpers.BuildSyntheticPngRows(37, 29, 8, 6, 0, 1));
        var damaged = (byte[])compressed.Clone();
        for (int i = 49; i < damaged.Length; i += 50)
            damaged[i] = (byte)~damaged[i];
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(37, 29, compressedData: damaged)));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(37, 29, compressedData: compressed[..^200])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(37, 29, rows: TestHelpers.BuildSyntheticPngRows(37, 28, 8, 6, 0, 1))));
        var badFilter = new byte[29 * (37 * 4 + 1)];
        Array.Fill(badFilter, (byte)5);
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(37, 29, rows: badFilter)));

        // Palette errors.
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(2, 1, 8, 3, palette: [1, 2, 3], rows: [0, 0, 1])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, 8, 3)));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, 8, 3, palette: [1, 2, 3, 4])));
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(TestHelpers.BuildSyntheticPng(4, 4, 8, 3, palette: [1, 2, 3], transparency: [1, 2])));

        // Every truncation of a valid PNG fails cleanly.
        for (int len = 0; len < valid.Length; len += 1 + (len >> 5))
            Assert.Throws<InvalidDataException>(() => PngCodec.Decode(valid.AsSpan(0, len)));

        // EncodeRgba8 argument validation.
        Assert.Throws<ArgumentOutOfRangeException>(() => PngCodec.EncodeRgba8(0, 1, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => PngCodec.EncodeRgba8(1, 0, []));
        Assert.Throws<ArgumentException>(() => PngCodec.EncodeRgba8(2, 2, new byte[4]));
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffffu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        return ~crc;
    }
}
