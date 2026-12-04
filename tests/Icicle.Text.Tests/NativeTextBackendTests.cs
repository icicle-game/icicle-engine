namespace Icicle.Text.Tests;

public sealed class NativeTextBackendTests
{
    private static readonly NativeTextBackend Backend = new();

    [Fact]
    public void VersionMatchesPinnedFreeTypeAndHarfBuzz()
    {
        Assert.Equal("freetype 2.15.0; harfbuzz 15.1.0", Backend.Version);
        Assert.Equal(64, Backend.BackendSha256.Length);
    }

    [Fact]
    public void LoadsFaceClampsAndCachesVariationInstances()
    {
        var inter = BundledFonts.ReadBytes("Inter.ttf");
        var face = Backend.LoadFace(inter, 0, Hinting.Light);
        Assert.True(face >= 0);

        // Inter wght range is 100..900, opsz range is 14..32.
        var clampedLow = Backend.GetInstance(face, 10f, 8f);
        var atMin = Backend.GetInstance(face, 100f, 14f);
        Assert.Equal(atMin, clampedLow);

        var clampedHigh = Backend.GetInstance(face, 1200f, 96f);
        var atMax = Backend.GetInstance(face, 900f, 32f);
        Assert.Equal(atMax, clampedHigh);
        Assert.NotEqual(atMin, atMax);

        var metrics = Backend.GetMetrics(atMin);
        Assert.Equal(2048, metrics.Upem);
        Assert.Equal(1984, metrics.Ascender);
        Assert.Equal(494, metrics.Descender);
    }

    [Fact]
    public void SubpixelBinsZeroThroughThreeProduceDistinctBitmaps()
    {
        var inter = BundledFonts.ReadBytes("Inter.ttf");
        var face = Backend.LoadFace(inter, 0, Hinting.Light);
        var inst = Backend.GetInstance(face, 400f, 12f);
        var glyph = (uint)Backend.GlyphFor(inst, 'l');
        Assert.NotEqual(0u, glyph);

        var bitmaps = new HashSet<string>(StringComparer.Ordinal);
        for (uint bin = 0; bin < 4; bin++)
        {
            var r = Backend.Rasterize(inst, glyph, 12u * 64u, bin);
            Assert.Equal(r.Width * r.Height, r.Coverage.Length);
            Assert.True(r.Width > 0 && r.Height > 0);
            bitmaps.Add(Convert.ToBase64String(r.Coverage));
        }

        Assert.Equal(4, bitmaps.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => Backend.Rasterize(inst, glyph, 12u * 64u, 4u));
    }

    [Fact]
    public void ScriptForReturnsIso15924Tags()
    {
        static uint Tag(string s) =>
            ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];

        Assert.Equal(Tag("Latn"), Backend.ScriptFor('A'));
        Assert.Equal(Tag("Hani"), Backend.ScriptFor(0x4E2D)); // 中
        Assert.Equal(Tag("Zyyy"), Backend.ScriptFor(' '));
    }

    [Fact]
    public void ProbeAndLoadSafelyRejectMalformedAndUncoveredFonts()
    {
        var mono = BundledFonts.ReadBytes("JetBrainsMono.ttf");
        var badCmap = SfntAndFontsTests.CorruptFormat4SegCount(mono);

        Assert.Equal(ProbeVerdict.Broken, Backend.ProbeFace([], 0, Hinting.Light));
        Assert.Equal(ProbeVerdict.Broken, Backend.ProbeFace(new byte[64], 0, Hinting.Light));
        Assert.Equal(ProbeVerdict.Broken, Backend.ProbeFace(badCmap, 0, Hinting.Light));
        Assert.Equal(ProbeVerdict.Uncovered, Backend.ProbeFace(mono, 0, Hinting.Light, 0x13000));
        Assert.Equal(ProbeVerdict.Ok, Backend.ProbeFace(mono, 0, Hinting.Light, 0x2591));

        // LoadFace rejects empty and garbage bytes cleanly (returns -1 and frees allocated buffer).
        Assert.Equal(-1, Backend.LoadFace([], 0, Hinting.Light));
        Assert.Equal(-1, Backend.LoadFace(new byte[32], 0, Hinting.Light));
    }
}
