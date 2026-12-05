using System.Buffers.Binary;
using System.Security.Cryptography;
using Icicle.Text.Fonts;

namespace Icicle.Text.Tests;

public sealed class SfntAndFontsTests
{
    [Fact]
    public void IcicleTextAssemblyContainsNoEmbeddedFontsAndStaysSmall()
    {
        var textAsm = typeof(BundledFonts).Assembly;
        Assert.Empty(textAsm.GetManifestResourceNames());
        var dllPath = Path.Combine(AppContext.BaseDirectory, "Icicle.Text.dll");
        var size = new FileInfo(dllPath).Length;
        Assert.True(size < 512 * 1024, $"Expected Icicle.Text.dll < 512 KiB, got {size} bytes.");
    }

    [Fact]
    public void BuiltInFontsEmbedsAllAssetsAndRegistersProvider()
    {
        var fontsAsm = typeof(BuiltInFonts).Assembly;
        var resources = fontsAsm.GetManifestResourceNames();
        Assert.Contains("Icicle.Text.Fonts.fonts.json", resources);
        foreach (var file in BundledFonts.FontFileNames)
        {
            Assert.Contains("Icicle.Text.Fonts." + file, resources);
            var embedded = BuiltInFonts.TryReadEmbedded(file);
            Assert.NotNull(embedded);
            Assert.NotEmpty(embedded);
        }
        Assert.Null(BuiltInFonts.TryReadEmbedded("DoesNotExist.ttf"));

        BuiltInFonts.Register();
        try
        {
            byte[] sentinel = [1, 2, 3, 4];
            BundledFonts.RegisterProvider(name =>
                string.Equals(name, "__virtual__.ttf", StringComparison.Ordinal)
                    ? sentinel
                    : BuiltInFonts.TryReadEmbedded(name));
            Assert.Same(sentinel, BundledFonts.ReadBytes("__virtual__.ttf"));
        }
        finally
        {
            BuiltInFonts.Register();
        }

        using var engine = TextEngine.Create(new NativeTextBackend());
        Assert.NotEqual(0, engine.Shape("A", new ShapeStyle("ui", 13))[0].Glyph);
        Assert.NotEqual(0, engine.Shape("中", new ShapeStyle("ui", 13))[0].Glyph);
        Assert.NotEqual(0, engine.Shape("0", new ShapeStyle("mono", 13))[0].Glyph);
        Assert.NotEqual(0, engine.GlyphFor(engine.Primary(new ShapeStyle("icon", 16)), 0xF0000));
    }

    [Fact]
    public void BundledManifestMatchesEmbeddedFontBytesSha256AndAxes()
    {
        var manifest = BundledFonts.ReadManifest();
        Assert.Equal(4, manifest.Count);
        Assert.Equal(
            ["Inter.ttf", "JetBrainsMono.ttf", "NotoSansSC-GB2312.ttf", "icicle-icons.ttf"],
            manifest.Select(m => m.File).ToArray());

        foreach (var entry in manifest)
        {
            var bytes = BundledFonts.ReadBytes(entry.File);
            Assert.Equal(entry.Bytes, bytes.Length);
            Assert.Equal(entry.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));

            var axes = SfntInspector.SfntAxes(bytes);
            Assert.Equal(entry.Axes.Count, axes.Count);
            foreach (var (tag, expected) in entry.Axes)
            {
                Assert.True(axes.TryGetValue(tag, out var actual), $"{entry.File} missing axis {tag}");
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void ReadBytesThrowsFileNotFoundForUnknownFont()
    {
        Assert.Throws<FileNotFoundException>(() => BundledFonts.ReadBytes("DoesNotExist.ttf"));
    }

    [Fact]
    public void SfntCoversInterNotoSansScAndIcons()
    {
        var inter = BundledFonts.ReadBytes("Inter.ttf");
        var noto = BundledFonts.ReadBytes("NotoSansSC-GB2312.ttf");
        var icons = BundledFonts.ReadBytes("icicle-icons.ttf");
        var mono = BundledFonts.ReadBytes("JetBrainsMono.ttf");

        Assert.True(SfntInspector.SfntCovers(inter, 0, 'A'));
        Assert.False(SfntInspector.SfntCovers(inter, 0, 0x4E2D)); // 中
        Assert.False(SfntInspector.SfntCovers(inter, 0, 0xF0000));
        Assert.False(SfntInspector.SfntCovers(inter, 1, 'A')); // out-of-range index for single font

        Assert.True(SfntInspector.SfntCovers(noto, 0, 0x4E2D)); // 中
        Assert.True(SfntInspector.SfntCovers(noto, 0, 0x3002)); // 。
        Assert.False(SfntInspector.SfntCovers(noto, 0, 'A'));

        Assert.True(SfntInspector.SfntCovers(icons, 0, 0xF0000)); // format 12 supplementary PUA
        Assert.False(SfntInspector.SfntCovers(icons, 0, 'A'));

        Assert.True(SfntInspector.SfntCovers(mono, 0, 0x2591)); // ░
        Assert.False(SfntInspector.SfntCovers(inter, 0, 0x2591));
    }

    [Fact]
    public void SfntFontCountHandlesSingleFontTtcAndTruncatedOrInvalidBounds()
    {
        var inter = BundledFonts.ReadBytes("Inter.ttf");
        Assert.Equal(1, SfntInspector.SfntFontCount(inter));
        Assert.Equal(0, SfntInspector.SfntFontCount([]));
        Assert.Equal(0, SfntInspector.SfntFontCount(new byte[11]));

        // Valid minimal TTC header declaring 2 fonts with offset table present.
        var ttc = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(0, 4), 0x74746366u); // ttcf
        BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(8, 4), 2u);
        Assert.Equal(2, SfntInspector.SfntFontCount(ttc));

        // TTC claiming more fonts than the offset array fits returns 0 safely.
        var badTtc = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(badTtc.AsSpan(0, 4), 0x74746366u);
        BinaryPrimitives.WriteUInt32BigEndian(badTtc.AsSpan(8, 4), 0xFFFFFFFFu);
        Assert.Equal(0, SfntInspector.SfntFontCount(badTtc));

        // Real two-font TTC concatenating Inter and JetBrainsMono.
        var mono = BundledFonts.ReadBytes("JetBrainsMono.ttf");
        var combined = BuildTwoFontTtc(inter, mono);
        Assert.Equal(2, SfntInspector.SfntFontCount(combined));
        Assert.True(SfntInspector.SfntCovers(combined, 0, 'A'));
        Assert.False(SfntInspector.SfntCovers(combined, 0, 0x2591));
        Assert.True(SfntInspector.SfntCovers(combined, 1, 0x2591));
        Assert.False(SfntInspector.SfntCovers(combined, 2, 'A'));
        Assert.False(SfntInspector.SfntCovers(combined, -1, 'A'));
    }

    [Fact]
    public void MalformedAndTruncatedInputsNeverCrash()
    {
        var mono = BundledFonts.ReadBytes("JetBrainsMono.ttf");
        var lengths = new[] { 0, 1, 4, 11, 12, 16, 64, 256, 1024 };
        foreach (var len in lengths)
        {
            var slice = mono.AsSpan(0, len);
            _ = SfntInspector.SfntFontCount(slice);
            _ = SfntInspector.SfntCovers(slice, 0, 'A');
            _ = SfntInspector.SfntCovers(slice, 0, 0xF0000);
            _ = SfntInspector.SfntAxes(slice, 0);
            Assert.False(SfntInspector.HasValidStructure(slice, 0));
        }

        var badCmap = CorruptFormat4SegCount(mono);
        Assert.False(SfntInspector.HasValidStructure(badCmap, 0));
        Assert.False(SfntInspector.SfntCovers(badCmap, 0, 'A'));

        // Random garbage bytes of length 512.
        var garbage = new byte[512];
        new Random(42).NextBytes(garbage);
        Assert.False(SfntInspector.SfntCovers(garbage, 0, 'A'));
        Assert.False(SfntInspector.HasValidStructure(garbage, 0));
    }

    [Fact]
    public void BundledFontsPassStructureValidation()
    {
        foreach (var name in BundledFonts.FontFileNames)
        {
            Assert.True(SfntInspector.HasValidStructure(BundledFonts.ReadBytes(name), 0), name);
        }
    }

    internal static byte[] CorruptFormat4SegCount(byte[] fontBytes)
    {
        var copy = (byte[])fontBytes.Clone();
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(copy.AsSpan(4, 2));
        for (var i = 0; i < numTables; i++)
        {
            var record = 12 + i * 16;
            if (copy[record] == 'c' && copy[record + 1] == 'm' && copy[record + 2] == 'a' && copy[record + 3] == 'p')
            {
                var cmap = (int)BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(record + 8, 4));
                var subtables = BinaryPrimitives.ReadUInt16BigEndian(copy.AsSpan(cmap + 2, 2));
                for (var s = 0; s < subtables; s++)
                {
                    var at = cmap + (int)BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(cmap + 8 + s * 8, 4));
                    if (BinaryPrimitives.ReadUInt16BigEndian(copy.AsSpan(at, 2)) == 4)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(at + 6, 2), 0xFFFE);
                    }
                }
            }
        }
        return copy;
    }

    private static byte[] BuildTwoFontTtc(byte[] first, byte[] second)
    {
        const int headerSize = 20;
        var offset0 = headerSize;
        var offset1 = headerSize + first.Length;
        var output = new byte[offset1 + second.Length];
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), 0x74746366u);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8, 4), 2u);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(12, 4), (uint)offset0);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(16, 4), (uint)offset1);
        CopyAndRebaseSfnt(first, output, offset0);
        CopyAndRebaseSfnt(second, output, offset1);
        return output;
    }

    private static void CopyAndRebaseSfnt(byte[] src, byte[] dst, int baseOffset)
    {
        src.CopyTo(dst, baseOffset);
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(src.AsSpan(4, 2));
        for (var i = 0; i < numTables; i++)
        {
            var record = baseOffset + 12 + i * 16;
            var oldOff = BinaryPrimitives.ReadUInt32BigEndian(dst.AsSpan(record + 8, 4));
            BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(record + 8, 4), oldOff + (uint)baseOffset);
        }
    }
}
