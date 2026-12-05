using System.Buffers.Binary;

namespace Icicle.Importers.Tests;

public sealed class JpegCodecTests
{
    private static byte[] ReadFixture(string name)
    {
        string path = Path.Combine(TestHelpers.FindRepoRoot(), "tests", "Icicle.Importers.Tests", "Fixtures", "Jpeg", $"{name}.jpg");
        return File.ReadAllBytes(path);
    }

    private static (int Start, int End) FindSegment(byte[] jpeg, byte marker)
    {
        int at = 2;
        while (at + 4 <= jpeg.Length)
        {
            int end = at + 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2, 2));
            if (jpeg[at + 1] == marker)
                return (at, end);
            at = end;
        }
        throw new InvalidOperationException($"Marker 0x{marker:x2} not found.");
    }

    private static byte[] Resample(byte[] jpeg, params byte[] factors)
    {
        byte[] outBytes = (byte[])jpeg.Clone();
        for (int i = 0; i < factors.Length; i++)
            outBytes = TestHelpers.PatchFirst(outBytes, [0xff, 0xc0], 11 + i * 3, [factors[i]]);
        return outBytes;
    }

    private static byte[] JpegWith(string name, byte marker, int offset, params byte[] values)
    {
        byte[] bytes = ReadFixture(name);
        (int start, _) = FindSegment(bytes, marker);
        values.CopyTo(bytes.AsSpan(start + offset));
        return bytes;
    }

    private static byte[] SkippingScans(int side, int scans)
    {
        int blocks = ((side + 7) / 8) * ((side + 7) / 8);
        byte hi = (byte)(side >> 8);
        byte lo = (byte)(side & 0xff);
        var bytes = new List<byte> { 0xff, 0xd8 };
        void Marker(byte type, params byte[] data)
        {
            bytes.Add(0xff);
            bytes.Add(type);
            bytes.Add((byte)((data.Length + 2) >> 8));
            bytes.Add((byte)((data.Length + 2) & 0xff));
            bytes.AddRange(data);
        }

        byte[] q = new byte[65];
        Array.Fill(q, (byte)1, 1, 64);
        Marker(0xdb, q);
        Marker(0xc2, 8, hi, lo, hi, lo, 1, 1, 0x11, 0);

        byte[] dcHuff = new byte[18];
        dcHuff[0] = 0;
        dcHuff[1] = 1;
        dcHuff[17] = 0;
        Marker(0xc4, dcHuff);

        byte[] acHuff = new byte[18];
        acHuff[0] = 0x10;
        acHuff[1] = 1;
        acHuff[17] = 0xe0;
        Marker(0xc4, acHuff);

        Marker(0xda, 1, 1, 0, 0, 0, 0);
        for (int i = 0; i < (blocks + 7) / 8; i++)
            bytes.Add(0);

        var runBits = new List<byte>();
        for (int left = blocks; left > 0; left -= 0x7ffe)
        {
            runBits.Add(0);
            for (int k = 0; k < 13; k++)
                runBits.Add(1);
            runBits.Add(0);
        }
        while (runBits.Count % 8 != 0)
            runBits.Add(0);
        var run = new List<byte>();
        for (int i = 0; i < runBits.Count; i += 8)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++)
                val = (byte)((val << 1) | runBits[i + b]);
            run.Add(val);
            if (val == 0xff)
                run.Add(0);
        }

        for (int i = 0; i < scans; i++)
        {
            Marker(0xda, 1, 1, 0, 1, 63, 0);
            bytes.AddRange(run);
        }
        bytes.Add(0xff);
        bytes.Add(0xd9);
        return [.. bytes];
    }

    public static TheoryData<string, int, int, string> GoldenFixtureCases() => new()
    {
        { "24x48-420", 24, 48, "ddf7f56266c064ea" },
        { "420-optimized", 61, 43, "640dab786c153408" },
        { "420-progressive-restarts", 61, 43, "e3c5d943cc8ca19a" },
        { "420-progressive", 61, 43, "b528f337683e5a4b" },
        { "420-restarts", 61, 43, "e3c5d943cc8ca19a" },
        { "420-worst", 61, 43, "5b5b5980fcb74c67" },
        { "420", 61, 43, "e3c5d943cc8ca19a" },
        { "422", 61, 43, "e319a3e1a3d740a0" },
        { "444-best", 61, 43, "f4895ef80e3ec28a" },
        { "444-progressive", 61, 43, "796e4446a8f0cf06" },
        { "444", 61, 43, "796e4446a8f0cf06" },
        { "64-420", 64, 64, "9af91d22bdb0e977" },
        { "64-422", 64, 64, "ca68f2183cb41f09" },
        { "cmyk-progressive", 61, 43, "b50a890fdd2135c7" },
        { "cmyk", 61, 43, "b50a890fdd2135c7" },
        { "gray-progressive", 61, 43, "5f8a9a379d6931fc" },
        { "gray", 61, 43, "5f8a9a379d6931fc" },
    };

    [Theory]
    [MemberData(nameof(GoldenFixtureCases))]
    public void DecodesAllFixtureJpegsMatchingGoldenDigests(string name, int width, int height, string expectedDigest)
    {
        byte[] bytes = ReadFixture(name);
        Assert.True(JpegCodec.IsJpeg(bytes));
        DecodedImage img = JpegCodec.Decode(bytes);
        Assert.Equal((name, width, height, expectedDigest), (name, img.Width, img.Height, TestHelpers.Sha256Prefix(img.Pixels)));
    }

    [Fact]
    public void DecodesAllDerivedSamplingColorAndMarkerVariantsMatchingGoldenDigests()
    {
        byte[] f64_420 = ReadFixture("64-420");
        byte[] f64_422 = ReadFixture("64-422");
        byte[] f24x48 = ReadFixture("24x48-420");
        byte[] cmyk = ReadFixture("cmyk");
        byte[] f444 = ReadFixture("444");
        byte[] f444Prog = ReadFixture("444-progressive");
        byte[] f420 = ReadFixture("420");
        byte[] gray = ReadFixture("gray");

        Assert.Equal("496f6cda4a92f62d", TestHelpers.Sha256Prefix(JpegCodec.Decode(Resample(f64_420, 0x41, 0x11, 0x11)).Pixels));
        Assert.Equal("644d2c61332c25e5", TestHelpers.Sha256Prefix(JpegCodec.Decode(Resample(f64_420, 0x14, 0x11, 0x11)).Pixels));
        Assert.Equal("662a96f6e4874880", TestHelpers.Sha256Prefix(JpegCodec.Decode(Resample(f64_422, 0x12, 0x11, 0x11)).Pixels));
        Assert.Equal("e8d2342ed81e08f7", TestHelpers.Sha256Prefix(JpegCodec.Decode(Resample(f64_422, 0x11, 0x21, 0x11)).Pixels));
        Assert.Equal("ae35149581b94765", TestHelpers.Sha256Prefix(JpegCodec.Decode(Resample(f24x48, 0x13, 0x12, 0x11)).Pixels));

        byte[] ycck = TestHelpers.PatchFirst(cmyk, "Adobe"u8, 11, [2]);
        Assert.Equal("3038322d3b21f94d", TestHelpers.Sha256Prefix(JpegCodec.Decode(ycck).Pixels));

        byte[] adobeTransform0 = [0xff, 0xd8, 0xff, 0xee, 0, 14, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, 0];
        // JFIF overrides Adobe transform=0 -> still YCbCr.
        byte[] adobeWithJfif = TestHelpers.ConcatBytes(adobeTransform0, f444[2..]);
        Assert.Equal("796e4446a8f0cf06", TestHelpers.Sha256Prefix(JpegCodec.Decode(adobeWithJfif).Pixels));

        // Without JFIF, Adobe transform=0 -> RGB.
        (_, int app0End) = FindSegment(f444Prog, 0xe0);
        byte[] adobeRgb = TestHelpers.ConcatBytes(adobeTransform0, f444Prog[app0End..]);
        Assert.Equal("67147f382cdab27d", TestHelpers.Sha256Prefix(JpegCodec.Decode(adobeRgb).Pixels));

        // Without JFIF or Adobe, component IDs 'R', 'G', 'B' -> RGB (same pixels as adobeRgb).
        byte[] bareRgb = TestHelpers.ConcatBytes([0xff, 0xd8], f444Prog[app0End..]);
        byte[] rgbIds = [(byte)'R', (byte)'G', (byte)'B'];
        for (int at = 2; at + 4 < bareRgb.Length; at++)
        {
            if (bareRgb[at] != 0xff)
                continue;
            byte marker = bareRgb[at + 1];
            if (marker is not (0xda or 0xc0 or 0xc2))
                continue;
            int list = marker == 0xda ? at + 5 : at + 10;
            int step = marker == 0xda ? 2 : 3;
            int n = bareRgb[list - 1];
            for (int c = 0; c < n; c++)
                bareRgb[list + c * step] = rgbIds[bareRgb[list + c * step] - 1];
        }
        Assert.Equal("67147f382cdab27d", TestHelpers.Sha256Prefix(JpegCodec.Decode(bareRgb).Pixels));

        // 16-bit quantization table.
        (int dqtStart, _) = FindSegment(f420, 0xdb);
        var wide = new byte[128];
        for (int i = 0; i < 64; i++)
        {
            byte v = f420[dqtStart + 5 + i];
            wide[i * 2] = (byte)(v >> 4);
            wide[i * 2 + 1] = (byte)((v * 16) & 0xff);
        }
        byte[] wideJpeg = TestHelpers.ConcatBytes(f420[..dqtStart], [0xff, 0xdb, 0, 131, 0x10], wide, f420[(dqtStart + 69)..]);
        Assert.Equal("67a6c88b0287f8e8", TestHelpers.Sha256Prefix(JpegCodec.Decode(wideJpeg).Pixels));

        // Separate scan per component.
        (int sof, int afterSof) = FindSegment(gray, 0xc0);
        (int sos, int afterSos) = FindSegment(gray, 0xda);
        byte[] sizePart = gray[(sof + 4)..(sof + 9)];
        byte[] scanData = gray[afterSos..^2];
        byte[] multiScan = TestHelpers.ConcatBytes(
            gray[..sof],
            [0xff, 0xc0, 0, 17], sizePart, [3, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0],
            gray[afterSof..sos],
            [0xff, 0xda, 0, 8, 1, 1, 0, 0, 63, 0], scanData,
            [0xff, 0xda, 0, 8, 1, 2, 0, 0, 63, 0], scanData,
            [0xff, 0xda, 0, 8, 1, 3, 0, 0, 63, 0], scanData,
            [0xff, 0xd9]);
        Assert.Equal("400b35da2cc5d97f", TestHelpers.Sha256Prefix(JpegCodec.Decode(multiScan).Pixels));

        // Marker 0xff fill bytes.
        byte[] filled = TestHelpers.ConcatBytes([0xff, 0xd8, 0xff, 0xff, 0xff], f444[2..]);
        Assert.Equal("796e4446a8f0cf06", TestHelpers.Sha256Prefix(JpegCodec.Decode(filled).Pixels));

        // 99 skipping scans on a small 256x256 JPEG is allowed (total 100 scans including DC scan).
        DecodedImage smallManyScans = JpegCodec.Decode(SkippingScans(256, 99));
        Assert.Equal(256, smallManyScans.Width);
        Assert.Equal(128, smallManyScans.Pixels[0]);
    }

    [Fact]
    public void RejectsMalformedOversizedAndScanBombJpegs()
    {
        byte[] f420 = ReadFixture("420");
        byte[] f420Prog = ReadFixture("420-progressive");
        byte[] grayProg = ReadFixture("gray-progressive");

        Assert.False(JpegCodec.IsJpeg([]));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode([]));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode("not a jpeg"u8));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420.AsSpan(0, 4)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420.AsSpan(0, 100)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420.AsSpan(0, 1200)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420.AsSpan(0, f420.Length - 2)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420Prog.AsSpan(0, FindSegment(f420Prog, 0xda).Start)));

        // > 100M pixels, short data for 9999x9999, 0x0 size.
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 5, 255, 255, 255, 255)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 5, 39, 15, 39, 15)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 5, 0, 0)));

        // Unsupported bit depth, component count, sampling factors, missing tables, bad Huffman, arithmetic.
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 4, 12)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 9, 2)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 11, 0x20)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 11, 0xf1)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 12, 7)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xda, 6, 0x33)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc4, 5, 3, 1, 2)));
        var manyCodes = new byte[16];
        Array.Fill(manyCodes, (byte)255);
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc4, 5, manyCodes)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xda, 5, 9)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xda, 4, 7)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("420", 0xc0, 1, 0xc9)));
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(JpegWith("cmyk", 0xee, 4, (byte)'a')));

        // > 100 scans rejected.
        (int sosStart, _) = FindSegment(grayProg, 0xda);
        byte[] emptyScan = [0xff, 0xda, 0, 8, 1, 1, 0, 1, 0, 0];
        var tooMany = new List<byte>(grayProg[..sosStart]);
        for (int i = 0; i < 101; i++)
            tooMany.AddRange(emptyScan);
        tooMany.Add(0xff);
        tooMany.Add(0xd9);
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode([.. tooMany]));

        // > 2B coefficient visits rejected.
        Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(SkippingScans(10_000, 30)));

        // Every truncation fails cleanly.
        for (int len = 0; len < f420.Length; len += 1 + (len >> 5))
            Assert.Throws<InvalidDataException>(() => JpegCodec.Decode(f420.AsSpan(0, len)));
    }

    [Fact]
    public void MutatedPngAndJpegBytesEitherDecodeValidSizeOrThrowInvalidData()
    {
        byte[][] seeds =
        [
            TestHelpers.BuildSyntheticPng(37, 29, 8, 6),
            TestHelpers.BuildSyntheticPng(37, 29, 8, 3, interlace: 1, palette: TestHelpers.BuildPalette(256)),
            ReadFixture("420"),
            ReadFixture("420-progressive-restarts"),
            ReadFixture("cmyk"),
        ];
        var next = TestHelpers.CreateRng(792);
        int failed = 0;
        foreach (byte[] seed in seeds)
        {
            for (int round = 0; round < 60; round++)
            {
                int cut = round % 8 == 0 ? (int)(next() % (uint)seed.Length) : seed.Length;
                byte[] mutated = seed[..cut].ToArray();
                for (int k = (int)(next() % 6); k >= 0 && mutated.Length > 0; k--)
                    mutated[next() % (uint)mutated.Length] = (byte)next();

                try
                {
                    DecodedImage img = PngCodec.IsPng(mutated) ? PngCodec.Decode(mutated) : JpegCodec.Decode(mutated);
                    Assert.Equal(img.Width * img.Height * 4, img.Pixels.Length);
                }
                catch (InvalidDataException)
                {
                    failed++;
                }
            }
        }
        Assert.True(failed > 100);
    }
}
