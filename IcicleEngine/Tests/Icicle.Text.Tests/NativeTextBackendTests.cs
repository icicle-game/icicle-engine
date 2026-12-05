using System.Runtime.InteropServices;

// Raw C ABI guard tests call into libicicle_text (HB_NO_MT) directly outside NativeTextBackend's lock.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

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

    [Fact]
    public void ProbeFaceAndUnloadFaceReuseNativeSlotsWithoutLeaking()
    {
        var mono = BundledFonts.ReadBytes("JetBrainsMono.ttf");
        var baseline = Backend.LoadFace(mono, 0, Hinting.Light);
        Assert.True(baseline >= 0);
        Backend.UnloadFace(baseline);

        // Repeated probes (both Ok and Uncovered paths) must unload their temporary face and instance.
        for (var i = 0; i < 160; i++)
        {
            Assert.Equal(ProbeVerdict.Ok, Backend.ProbeFace(mono, 0, Hinting.Light, 'A'));
            Assert.Equal(ProbeVerdict.Uncovered, Backend.ProbeFace(mono, 0, Hinting.Light, 0x13000));
        }

        var maxFace = -1;
        var maxInst = -1;
        var firstInst = -1;
        for (var i = 0; i < 160; i++)
        {
            var face = Backend.LoadFace(mono, 0, Hinting.Light);
            Assert.True(face >= 0);
            var inst = Backend.GetInstance(face, 400f, 14f);
            Assert.True(inst >= 0);
            Assert.NotEqual(0, Backend.GlyphFor(inst, 'A'));
            if (firstInst < 0) firstInst = inst;
            if (face > maxFace) maxFace = face;
            if (inst > maxInst) maxInst = inst;
            Backend.UnloadFace(face);
        }

        // Without slot reuse, 320 probes + 160 load/unload cycles would advance handles by >= 480.
        Assert.True(maxFace < baseline + 100, $"Expected face slot reuse near {baseline}, saw max {maxFace}.");
        Assert.True(maxInst < firstInst + 100, $"Expected instance slot reuse near {firstInst}, saw max {maxInst}.");

        // Invalid / out-of-range unload and instance queries are safe no-ops.
        Backend.UnloadFace(-1);
        Backend.UnloadFace(int.MaxValue);
        Assert.Equal(-1, Backend.GetInstance(int.MaxValue, 400f, 14f));
        Assert.Equal(0, Backend.GlyphFor(int.MaxValue, 'A'));
        Assert.Empty(Backend.Shape(int.MaxValue, "A", string.Empty, 0, "en"));
    }

    [Fact]
    public void AnalyzeCodePointsMatchesSingleCodePointQueries()
    {
        var interFace = Backend.LoadFace(BundledFonts.ReadBytes("Inter.ttf"), 0, Hinting.Light);
        var notoFace = Backend.LoadFace(BundledFonts.ReadBytes("NotoSansSC-GB2312.ttf"), 0, Hinting.Light);
        try
        {
            int[] insts =
            [
                Backend.GetInstance(interFace, 400f, 14f),
                Backend.GetInstance(notoFace, 400f, 14f),
                int.MaxValue,
            ];
            uint[] cps = ['A', '5', ' ', 0x0301, 0x4E2D, 0x3002, 0xF0000, 0x13000];
            var scripts = new uint[cps.Length];
            var coverage = new byte[cps.Length * insts.Length];

            Backend.AnalyzeCodePoints(cps, insts, scripts, coverage);

            for (var c = 0; c < cps.Length; c++)
            {
                Assert.Equal(Backend.ScriptFor(cps[c]), scripts[c]);
                for (var i = 0; i < insts.Length; i++)
                {
                    var expected = Backend.GlyphFor(insts[i], cps[c]) != 0 ? (byte)1 : (byte)0;
                    Assert.Equal(expected, coverage[c * insts.Length + i]);
                }
            }

            // Optional outputs and empty inputs work safely.
            var scriptsOnly = new uint[cps.Length];
            Backend.AnalyzeCodePoints(cps, [], scriptsOnly, []);
            Assert.Equal(scripts, scriptsOnly);

            var coverageOnly = new byte[cps.Length * insts.Length];
            Backend.AnalyzeCodePoints(cps, insts, [], coverageOnly);
            Assert.Equal(coverage, coverageOnly);

            Backend.AnalyzeCodePoints([], insts, [], []);

            Assert.Throws<ArgumentException>(() => Backend.AnalyzeCodePoints(cps, insts, new uint[cps.Length - 1], coverage));
            Assert.Throws<ArgumentException>(() => Backend.AnalyzeCodePoints(cps, insts, scripts, new byte[coverage.Length - 1]));
        }
        finally
        {
            Backend.UnloadFace(interFace);
            Backend.UnloadFace(notoFace);
        }
    }

    [Fact]
    public void ShapeIntoAndLongRunsMatchShape()
    {
        var interFace = Backend.LoadFace(BundledFonts.ReadBytes("Inter.ttf"), 0, Hinting.Light);
        try
        {
            var inst = Backend.GetInstance(interFace, 400f, 14f);
            const string sample = "Hamburgefonstiv AV To 0123456789";
            var expected = Backend.Shape(sample.Length > 0 ? inst : -1, sample, "tnum", 0, "en");

            var exact = new ShapedGlyph[expected.Length];
            var written = Backend.ShapeInto(inst, sample, "tnum", 0, "en", exact);
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, exact);

            var small = new ShapedGlyph[4];
            var total = Backend.ShapeInto(inst, sample, "tnum", 0, "en", small);
            Assert.Equal(expected.Length, total);
            Assert.Equal(expected[..4], small);

            // Long string (> 256 glyphs) exercises fallback past the stackalloc fast path.
            var longText = string.Concat(Enumerable.Repeat("AV0123456789 ", 30));
            var longShaped = Backend.Shape(inst, longText, string.Empty, 0, "en");
            Assert.Equal(longText.Length, longShaped.Length);
            Assert.Equal(longText.Length - 1, longShaped[^1].Cluster);
        }
        finally
        {
            Backend.UnloadFace(interFace);
        }
    }

    [Fact]
    public unsafe void NativeTextCApiRejectsNullPointersAndOversizedLengths()
    {
        // Ensure libicicle_text is resolved and loaded via the backend first.
        Assert.False(string.IsNullOrEmpty(Backend.Version));

        var libPath = Environment.GetEnvironmentVariable("ICICLE_TEXT_LIB");
        if (string.IsNullOrEmpty(libPath) || !File.Exists(libPath))
            libPath = ResolveRepoTextLib();
        Assert.True(NativeLibrary.TryLoad(libPath, out var lib), $"Failed to load {libPath}");

        var interFace = Backend.LoadFace(BundledFonts.ReadBytes("Inter.ttf"), 0, Hinting.Light);
        try
        {
            Assert.True(interFace >= 0);
            var inst = Backend.GetInstance(interFace, 400f, 14f);
            Assert.True(inst >= 0);

            var itxMetrics = (delegate* unmanaged[Cdecl]<int, int*, void>)NativeLibrary.GetExport(lib, "itx_metrics");
            var itxShape = (delegate* unmanaged[Cdecl]<int, char*, uint, byte*, uint, byte*, int>)NativeLibrary.GetExport(lib, "itx_shape");
            var itxShapeInto = (delegate* unmanaged[Cdecl]<int, char*, uint, byte*, uint, byte*, int*, uint, int>)NativeLibrary.GetExport(lib, "itx_shape_into");

            // itx_metrics(inst, null) must be a safe no-op.
            itxMetrics(inst, null);
            var metrics = stackalloc int[6];
            itxMetrics(inst, metrics);
            Assert.Equal(2048, metrics[0]);

            var empty = stackalloc byte[1];
            empty[0] = 0;
            var lang = stackalloc byte[3];
            lang[0] = (byte)'e';
            lang[1] = (byte)'n';
            lang[2] = 0;
            var outGlyphs = stackalloc int[8 * 5];
            var sample = 'A';

            // Null UTF-16 pointer with non-zero length returns -1 cleanly.
            Assert.Equal(-1, itxShape(inst, null, 4u, empty, 0u, lang));
            Assert.Equal(-1, itxShapeInto(inst, null, 4u, empty, 0u, lang, outGlyphs, 8u));

            // Lengths exceeding INT32_MAX return -1 without crashing or looping.
            const uint OverInt32Max = (uint)int.MaxValue + 1u;
            Assert.Equal(-1, itxShape(inst, &sample, OverInt32Max, empty, 0u, lang));
            Assert.Equal(-1, itxShapeInto(inst, &sample, OverInt32Max, empty, 0u, lang, outGlyphs, 8u));
            Assert.Equal(-1, itxShape(inst, &sample, uint.MaxValue, empty, 0u, lang));
            Assert.Equal(-1, itxShapeInto(inst, &sample, uint.MaxValue, empty, 0u, lang, outGlyphs, 8u));
        }
        finally
        {
            Backend.UnloadFace(interFace);
            NativeLibrary.Free(lib);
        }
    }

    private static string ResolveRepoTextLib()
    {
        var fileName = OperatingSystem.IsWindows() ? "icicle_text.dll"
            : OperatingSystem.IsMacOS() ? "libicicle_text.dylib"
            : "libicicle_text.so";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Native", "Build", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return fileName;
    }
}
