using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Icicle.Core;

namespace Icicle.Text.Tests;

public sealed class TextEngineTests
{
    private static readonly ShapeStyle Ui = new("ui", 13);
    private static readonly TextStyle Body = new("ui", 13, 20);
    private const uint FirstIcon = 0xF0000;

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx.");
    }

    private static int Advance(TextEngine engine, string text, ShapeStyle? style = null) =>
        engine.Shape(text, style ?? Ui).Sum(g => g.XAdvance);

    [Fact]
    public async Task LoadAsyncReturnsSingletonWithExpectedVersion()
    {
        var a = await TextEngine.LoadAsync();
        var b = await TextEngine.LoadAsync();
        Assert.Same(a, b);
        Assert.Equal("freetype 2.15.0; harfbuzz 15.1.0", a.Version);
    }

    [Fact]
    public void KerningAndDigitRunOnlyTabularFigures()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        Assert.True(Advance(engine, "AV") < Advance(engine, "A") + Advance(engine, "V"));

        var defaultDigitWidths = "0123456789".Select(c => Advance(engine, c.ToString(), Ui)).ToHashSet();
        Assert.Single(defaultDigitWidths);

        var propStyle = Ui with { Features = ["-tnum"] };
        var propDigitWidths = "0123456789".Select(c => Advance(engine, c.ToString(), propStyle)).ToHashSet();
        Assert.True(propDigitWidths.Count > 1);

        var forcedTnum = Ui with { Features = ["tnum"] };
        Assert.Equal(Advance(engine, "back-wall"), Advance(engine, "back-wall", propStyle));
        Assert.NotEqual(Advance(engine, "back-wall"), Advance(engine, "back-wall", forcedTnum));
        Assert.Equal(
            Advance(engine, "-", propStyle) + Advance(engine, "1.25:30", forcedTnum),
            Advance(engine, "-1.25:30"));
    }

    [Fact]
    public void CjkFallbackScriptRunPunctuationAndChineseQuotes()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var inter = engine.Shape("A", Ui)[0].Instance;
        var noto = engine.Shape("中", Ui)[0].Instance;
        Assert.NotEqual(inter, noto);
        Assert.NotEqual(0, engine.Shape("中", Ui)[0].Glyph);

        var cjkQuotes = engine.Shape("“中文”", Ui).Select(g => g.Instance).ToArray();
        Assert.Equal([noto, noto, noto, noto], cjkQuotes);

        var latinQuotes = engine.Shape("Hello “world”", Ui).Select(g => g.Instance).ToHashSet();
        Assert.Equal([inter], latinQuotes);

        var zh = engine.Shape("无法保存“main.scene”", Ui with { Lang = "zh-CN" }).Select(g => g.Instance).ToArray();
        Assert.Equal(noto, zh[4]);
        Assert.Equal(noto, zh[^1]);
        Assert.Equal(inter, zh[5]);

        var en = engine.Shape("无法保存“main.scene”", Ui with { Lang = "en" }).Select(g => g.Instance).ToArray();
        Assert.Equal(noto, en[4]);
        Assert.Equal(inter, en[^1]);

        Assert.Equal([0, 1, 2], engine.Shape("a中b", Ui).Select(g => g.Cluster).ToArray());
    }

    [Fact]
    public void MissingCodePointsDrawNotdefDeduplicateAndCapAt64()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var inter = engine.Shape("A", Ui)[0].Instance;
        const uint hieroglyph = 0x13000;
        var s = char.ConvertFromUtf32((int)hieroglyph);

        var shaped = engine.Shape(s, Ui);
        Assert.Single(shaped);
        Assert.Equal(inter, shaped[0].Instance);
        Assert.Equal(0, shaped[0].Glyph);
        Assert.Equal(0, shaped[0].Cluster);
        Assert.Equal(hieroglyph, engine.Missing[^1]);

        engine.Shape(s, Ui);
        Assert.Single(engine.Missing, cp => cp == hieroglyph);

        for (uint cp = 0x13001; cp <= 0x13050; cp++)
            engine.Shape(char.ConvertFromUtf32((int)cp), Ui);

        Assert.Equal(64, engine.Missing.Count);
        Assert.DoesNotContain(hieroglyph, engine.Missing);
        Assert.Equal(0x13050u, engine.Missing[^1]);
    }

    [Fact]
    public void PrimaryMetricsBaselineLayoutCacheEllipsisAndCaretRoundTrip()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var inter = engine.Primary(Body.ToShapeStyle());
        var interMetrics = engine.Metrics(inter);
        Assert.Equal((2048, 1984, 494), (interMetrics.Upem, interMetrics.Ascender, interMetrics.Descender));

        var mono = engine.Primary(new ShapeStyle("mono", 12));
        var monoMetrics = engine.Metrics(mono);
        Assert.Equal((1000, 1020, 300), (monoMetrics.Upem, monoMetrics.Ascender, monoMetrics.Descender));

        var laid = engine.Layout("中文 AV", Body);
        Assert.Equal(14.72900390625, laid.Lines[0].Baseline, precision: 9);
        Assert.All(laid.Glyphs, g => Assert.Equal(laid.Lines[0].Baseline, g.Y));

        Assert.Equal(Advance(engine, "A") * 13.0 / 2048.0, engine.Layout("A", Body).Width, precision: 9);

        var cachedA = engine.Layout("Cached", Body, new TextLayoutOptions(MaxWidth: 40));
        var cachedB = engine.Layout("Cached", Body with { }, new TextLayoutOptions(MaxWidth: 40));
        var cachedC = engine.Layout("Cached", Body, new TextLayoutOptions(MaxWidth: 41));
        Assert.Same(cachedA, cachedB);
        Assert.NotSame(cachedA, cachedC);

        var noto = engine.Shape("中", Ui)[0].Instance;
        var zhEllipsis = engine.Layout("中文排版测试", Body with { Lang = "zh-CN" }, new TextLayoutOptions(MaxWidth: 40));
        Assert.True(zhEllipsis.Truncated);
        Assert.Equal(noto, zhEllipsis.Glyphs[^1].Instance);

        var enEllipsis = engine.Layout("Hamburgefonstiv", Body, new TextLayoutOptions(MaxWidth: 40));
        Assert.Equal(inter, enEllipsis.Glyphs[^1].Instance);

        const string sample = "Hello 中文排版，「测试」 AV To 0123 e\u0301 office";
        var wrapped = engine.Layout(sample, Body, new TextLayoutOptions(MaxWidth: 90, Wrap: TextWrap.Word));
        Assert.True(wrapped.LineCount > 2);
        var enumerator = StringInfo.GetTextElementEnumerator(sample);
        var boundaries = new List<int>();
        while (enumerator.MoveNext())
            boundaries.Add(enumerator.ElementIndex);
        boundaries.Add(sample.Length);
        foreach (var i in boundaries)
        {
            var r = wrapped.CaretRect(i);
            Assert.Equal(i, wrapped.HitTest(r.X, r.Y + r.Height / 2.0));
        }
    }

    [Fact]
    public void NotoSansScClampsWeightAt400AndThickensAt600()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        int Ink(double? weight)
        {
            var g = engine.Shape("一", Ui with { Weight = weight })[0];
            var r = engine.Rasterize(g.Instance, (uint)g.Glyph, 16u * 64u, 0u);
            var sum = 0;
            foreach (var b in r.Coverage)
                sum += b;
            return sum;
        }

        var w400 = Ink(400);
        Assert.Equal(w400, Ink(null));
        Assert.Equal(w400, Ink(100));
        Assert.True(Ink(600) > w400 * 1.2);
    }

    [Fact]
    public async Task IconFamilyMapsPrivateUseCodePointsUnhintedAndDisallowsSystemFallback()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var icon = engine.Primary(new ShapeStyle("icon", 16));
        var inter = engine.Primary(Ui);

        Assert.NotEqual(0, engine.GlyphFor(icon, FirstIcon));
        Assert.Equal(0, engine.GlyphFor(icon, 'A'));
        Assert.Equal(0, engine.GlyphFor(inter, FirstIcon));

        var m = engine.Metrics(icon);
        Assert.Equal((1920, 1920, 0), (m.Upem, m.Ascender, m.Descender));

        var iconBytes = BundledFonts.ReadBytes("icicle-icons.ttf");
        engine.RegisterFace(iconBytes, "icon-hinted", Hinting.Light);

        string Raster(string family, uint cp)
        {
            var inst = engine.Primary(new ShapeStyle(family, 12));
            var glyph = (uint)engine.GlyphFor(inst, cp);
            return Convert.ToBase64String(engine.Rasterize(inst, glyph, 12u * 64u, 0u).Coverage);
        }

        Assert.Contains(
            Enumerable.Range(0, 10),
            i => Raster("icon", FirstIcon + (uint)i) != Raster("icon-hinted", FirstIcon + (uint)i));

        // System fallback must never be asked or appended for icon family.
        var fallbackCalled = false;
        engine.UseFallback(_ =>
        {
            fallbackCalled = true;
            return Task.FromResult<HostFontFile?>(new HostFontFile(BundledFonts.ReadBytes("Inter.ttf"), 0, "Inter", "/sys/inter.ttf"));
        });
        Assert.Equal(0, engine.Shape("A", new ShapeStyle("icon", 16))[0].Glyph);
        await engine.SettledAsync();
        Assert.False(fallbackCalled);
    }

    [Fact]
    public void EverySampleGlyphMatchesOriginal384EntryGoldenSha256()
    {
        var goldenPath = Path.Combine(FindRepoRoot(), "Tests", "Icicle.Text.Tests", "Fixtures", "glyphs.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(goldenPath));
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
            expected[prop.Name] = prop.Value.GetString()!;
        Assert.Equal(384, expected.Count);

        const string sampleText = "Hamburgefonstiv AV To 0123456789 中文排版，。「测试」";
        string[] families = ["ui", "mono"];
        double[] weights = [400, 500, 600];
        double[] sizes = [11, 12, 13, 15];
        double[] scales = [1, 1.25, 1.5, 2];

        var engine = TextEngine.Create(new NativeTextBackend());
        var mismatches = new List<string>();
        var buffer = new MemoryStream(4096);
        Span<byte> header = stackalloc byte[36];

        foreach (var family in families)
        {
            foreach (var weight in weights)
            {
                foreach (var size in sizes)
                {
                    var glyphs = engine.Shape(sampleText, new ShapeStyle(family, size, weight));
                    foreach (var scale in scales)
                    {
                        var scaleLabel = scale.ToString(CultureInfo.InvariantCulture);
                        var size26_6 = (uint)Math.Floor(size * scale * 64.0 + 0.5);
                        for (uint bin = 0; bin < 4; bin++)
                        {
                            buffer.SetLength(0);
                            foreach (var g in glyphs)
                            {
                                var r = engine.Rasterize(g.Instance, (uint)g.Glyph, size26_6, bin);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(0, 4), g.Glyph);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), g.Cluster);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), g.XAdvance);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12, 4), g.XOffset);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), g.YOffset);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20, 4), r.Width);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), r.Height);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), r.Left);
                                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(32, 4), r.Top);
                                buffer.Write(header);
                                buffer.Write(r.Coverage);
                            }

                            var key = $"{family} {weight.ToString(CultureInfo.InvariantCulture)} {size.ToString(CultureInfo.InvariantCulture)}px @{scaleLabel}x bin {bin}";
                            var actual = Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
                            if (!string.Equals(expected[key], actual, StringComparison.Ordinal))
                                mismatches.Add($"{key}: expected {expected[key]}, actual {actual}");
                        }
                    }
                }
            }
        }

        Assert.True(mismatches.Count == 0, $"{mismatches.Count}/384 mismatches. First 5:\n{string.Join('\n', mismatches.Take(5))}");
    }

    [Fact]
    public async Task FallbackDeduplicatesSerializesIncrementsRevisionFiresListenersAndReports()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var monoBytes = BundledFonts.ReadBytes("JetBrainsMono.ttf");
        const uint shade = 0x2591; // ░
        const uint uncovered = shade + 0x1000;
        var uiStyle = new TextStyle("ui", 13, 16);

        var asked = new List<uint>();
        var file = new HostFontFile(monoBytes, 0, "JetBrains Mono", "/sys/mono.ttf");
        engine.UseFallback(async cp =>
        {
            await Task.Yield();
            asked.Add(cp);
            return cp == shade ? file : null;
        });

        var changed = 0;
        var unsubscribe = engine.OnFacesChanged(() => changed++);
        var initialRev = engine.Revision;

        Assert.Equal(0, engine.Layout(char.ConvertFromUtf32((int)shade), uiStyle).Glyphs[0].Glyph);
        Assert.Contains(shade, engine.Missing);
        _ = engine.Layout(char.ConvertFromUtf32((int)uncovered), uiStyle);
        await engine.SettledAsync();

        Assert.Equal([shade, uncovered], asked);
        Assert.Equal(1, changed);
        Assert.Equal(initialRev + 1, engine.Revision);
        Assert.NotEqual(0, engine.Layout(char.ConvertFromUtf32((int)shade), uiStyle).Glyphs[0].Glyph);
        Assert.DoesNotContain(shade, engine.Missing);

        // Deduplication: shaping uncovered again must not re-query.
        _ = engine.Layout(char.ConvertFromUtf32((int)uncovered), uiStyle);
        await engine.SettledAsync();
        Assert.Equal(2, asked.Count);

        // Unsubscribe stops further notifications.
        unsubscribe();

        // Fallback file that lacks the requested code point is ignored.
        var beforeCount = engine.Report().Faces.Count;
        engine.UseFallback(_ => Task.FromResult<HostFontFile?>(
            new HostFontFile(BundledFonts.ReadBytes("Inter.ttf"), 0, "Inter", "/sys/inter.ttf")));
        _ = engine.Layout(char.ConvertFromUtf32(0x25E2), uiStyle);
        await engine.SettledAsync();
        Assert.Equal(beforeCount, engine.Report().Faces.Count);

        // Malformed fallback font is quarantined by path#index and never retried.
        var brokenBytes = SfntAndFontsTests.CorruptFormat4SegCount(monoBytes);
        engine.UseFallback(_ => Task.FromResult<HostFontFile?>(new HostFontFile(brokenBytes, 0, "Broken", "/sys/broken.ttf")));
        _ = engine.Layout(char.ConvertFromUtf32(0x23BD), uiStyle);
        await engine.SettledAsync();
        Assert.Equal(beforeCount, engine.Report().Faces.Count);

        brokenBytes = BundledFonts.ReadBytes("Inter.ttf");
        _ = engine.Layout("Ɓ", uiStyle with { Family = "mono" });
        await engine.SettledAsync();
        Assert.Equal(beforeCount, engine.Report().Faces.Count);
        Assert.Equal(0, engine.Layout("Ɓ", uiStyle with { Family = "mono" }).Glyphs[0].Glyph);

        var report = engine.Report();
        Assert.Equal("2.15.0", report.Engine.Freetype);
        Assert.Equal("15.1.0", report.Engine.Harfbuzz);
        Assert.Equal(5, report.Faces.Count);
        Assert.Equal(FaceSource.Bundled, report.Faces[0].Source);
        Assert.Equal("Inter", report.Faces[0].Family);
        Assert.Equal(FaceSource.System, report.Faces[4].Source);
        Assert.Equal("/sys/mono.ttf", report.Faces[4].Path);
        Assert.Equal("mono.ttf", report.Faces[4].Name);
        Assert.True(report.Instances > 0);
        Assert.Contains(0x25E2u, report.Missing);
    }

    [Fact]
    public void RegisterFaceRejectsMalformedWithoutChangingRevision()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var rev = engine.Revision;
        var bad = SfntAndFontsTests.CorruptFormat4SegCount(BundledFonts.ReadBytes("JetBrainsMono.ttf"));

        var ex = Assert.Throws<InvalidOperationException>(() => engine.RegisterFace(bad, "broken", Hinting.Light));
        Assert.Equal("The font could not be read.", ex.Message);
        Assert.Equal(rev, engine.Revision);
        Assert.Throws<InvalidOperationException>(() => engine.Shape("A", new ShapeStyle("broken", 13)));
    }

    [Fact]
    public async Task TrappingNonBundledFaceIsIsolatedAndRebuilt()
    {
        var backend = new TrappingStubBackend();
        var engine = TextEngine.Create(backend);
        var interBytes = BundledFonts.ReadBytes("Inter.ttf");
        var badFace = engine.RegisterFace(interBytes, "ui", Hinting.Light);
        backend.TrapFaceOnShape = badFace;

        var changed = 0;
        engine.OnFacesChanged(() => changed++);
        var rev = engine.Revision;

        // Shaping a code point only covered by badFace triggers a trap, isolates badFace, rebuilds, and retries with primary (.notdef).
        var glyphs = engine.Shape("★", new ShapeStyle("ui", 13));
        Assert.Single(glyphs);
        Assert.Equal(0, glyphs[0].Glyph);
        Assert.Equal(1, backend.RebuildCount);
        Assert.Equal(1, changed);
        Assert.Equal(rev + 1, engine.Revision);
        Assert.Equal(4, engine.Report().Faces.Count);

        // Stale instance belonging to the blocked face yields glyph 0 and empty raster bitmap.
        var staleBadInst = backend.GetInstance(badFace, 400f, 13f);
        Assert.Equal(0, engine.GlyphFor(staleBadInst, '★'));
        var emptyRaster = engine.Rasterize(staleBadInst, 7, 13u * 64u, 0u);
        Assert.Equal(0, emptyRaster.Width);
        Assert.Empty(emptyRaster.Coverage);

        // Verify RegisterDefaultBackendFactory hook works and restore default native factory afterward.
        try
        {
            TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(new TrappingStubBackend()));
            var custom = await TextEngine.LoadAsync();
            Assert.Equal("freetype 0.0.0; harfbuzz 0.0.0", custom.Version);
        }
        finally
        {
            TextEngine.RegisterDefaultBackendFactory(null);
        }
    }

    [Fact]
    public async Task OnlyUncoveredCjkClusterUsesFallbackFaceAndPreviouslyMissingTriggersOnAttach()
    {
        var (bytes, rare) = BuildNotoPlusOne();
        var rareText = char.ConvertFromUtf32((int)rare);
        var engine = TextEngine.Create(new NativeTextBackend());

        // Missing code point recorded before UseFallback is registered.
        Assert.Equal(0, engine.Shape(rareText, Ui)[0].Glyph);
        Assert.Contains(rare, engine.Missing);

        engine.UseFallback(cp => Task.FromResult(
            cp == rare ? new HostFontFile(bytes, 0, "Noto Sans SC", @"C:\Fonts\noto-full.ttf") : null));
        await engine.SettledAsync();

        var noto = engine.Shape("中", Ui)[0].Instance;
        var full = engine.Shape(rareText, Ui)[0].Instance;
        Assert.NotEqual(noto, full);

        var line = engine.Layout($"中文{rareText}排版。", Body with { Lang = "zh-CN" });
        Assert.Equal([noto, noto, full, noto, noto, noto], line.Glyphs.Select(g => g.Instance).ToArray());
        Assert.All(line.Glyphs, g => Assert.NotEqual(0, g.Glyph));
        Assert.Equal("noto-full.ttf", engine.Report().Faces[^1].Name);
    }

    [Fact]
    public void SpanLayoutCacheUsesValueEqualityForFeaturesAndDecoration()
    {
        var engine = TextEngine.Create(new NativeTextBackend());
        var styleA = Body with { Features = ["-tnum"] };
        var styleB = Body with { Features = ["-tnum"] };
        var spansA = new[] { new TextSpan("123", Decoration: TextDecoration.Underline) };
        var spansB = new[] { new TextSpan("123", Decoration: TextDecoration.Underline) };
        var spansC = new[] { new TextSpan("123", Decoration: TextDecoration.Composition) };

        Assert.Same(engine.Layout(spansA, styleA), engine.Layout(spansB, styleB));
        Assert.NotSame(engine.Layout(spansA, styleA), engine.Layout(spansC, styleA));
    }

    [Fact]
    public void DisposeUnloadsAllLoadedFacesOnce()
    {
        var backend = new TrappingStubBackend();
        var engine = TextEngine.Create(backend);
        var extra = engine.RegisterFace(BundledFonts.ReadBytes("Inter.ttf"), "custom", Hinting.Light);

        engine.Dispose();
        engine.Dispose();

        Assert.Equal([0, 1, 2, 3, extra], backend.UnloadedFaces);
    }

    [Fact]
    public void RegisterFaceNewFamilyBumpsRevisionAndClearsFallbackCache()
    {
        using var engine = TextEngine.Create(new CountingNativeBackend());
        var style = new TextStyle("ui", 16, 20);
        var before = engine.Layout("hello", style);
        var revBefore = engine.Revision;

        engine.RegisterFace(BundledFonts.ReadBytes("Inter.ttf"), "late-registered", Hinting.Light);

        Assert.True(engine.Revision > revBefore);
        Assert.NotSame(before, engine.Layout("hello", style));
    }

    [Fact]
    public void ShapeUsesSingleBatchAnalyzeCallWhenBackendCannotRebuild()
    {
        var counting = new CountingNativeBackend();
        using var engine = TextEngine.Create(counting);
        const string sample = "Hello world 0123456789 无法保存“main.scene” 中文排版，。「测试」 AV To!";
        var style = Ui with { Lang = "zh-CN" };

        counting.ResetCounts();
        var actual = engine.Shape(sample, style);

        Assert.Equal(1, counting.AnalyzeCalls);
        Assert.Equal(0, counting.ScriptForCalls);
        Assert.Equal(0, counting.GlyphForCalls);
        Assert.True(actual.Count > 50);

        // Sliced run lookup matches full-string cache key without re-invoking backend Shape.
        counting.ResetCounts();
        var sub = engine.Shape("中文排版", style);
        var full = engine.Shape("abc中文排版def", style);
        Assert.NotEmpty(sub);
        Assert.NotEmpty(full);
        var shapeCallsBefore = counting.ShapeCalls;
        _ = engine.Shape("xyz中文排版uvw", style);
        // Only "xyz" and "uvw" miss; "中文排版" hits via alternate ReadOnlySpan<char> lookup.
        Assert.Equal(shapeCallsBefore + 2, counting.ShapeCalls);
    }

    [Fact]
    public void CacheHitsAllocateZeroBytesAndIsolateCallerMutations()
    {
        using var engine = TextEngine.Create(new NativeTextBackend());
        var inst = engine.Primary(Ui);
        _ = engine.Metrics(inst);

        var features = new List<string> { "-tnum" };
        var style = Body with { Features = features };
        var cachedText = engine.Layout("Cached line", style);
        var spans = new[] { new TextSpan("Span 123", new TextStyleOverride(Weight: 600, Features: ["-tnum"]), TextDecoration.Underline) };
        var cachedSpans = engine.Layout(spans, Body);

        var mBefore = GC.GetAllocatedBytesForCurrentThread();
        _ = engine.Metrics(inst);
        var mAlloc = GC.GetAllocatedBytesForCurrentThread() - mBefore;
        Assert.Equal(0, mAlloc);

        var lBefore = GC.GetAllocatedBytesForCurrentThread();
        var hitText = engine.Layout("Cached line", style);
        var lAlloc = GC.GetAllocatedBytesForCurrentThread() - lBefore;
        Assert.Same(cachedText, hitText);
        Assert.Equal(0, lAlloc);

        var sBefore = GC.GetAllocatedBytesForCurrentThread();
        var hitSpans = engine.Layout(spans, Body);
        var sAlloc = GC.GetAllocatedBytesForCurrentThread() - sBefore;
        Assert.Same(cachedSpans, hitSpans);
        Assert.Equal(0, sAlloc);

        // Mutating caller's feature list after caching must not corrupt the stored key.
        features[0] = "tnum";
        Assert.NotSame(cachedText, engine.Layout("Cached line", style));
        Assert.Same(cachedText, engine.Layout("Cached line", Body with { Features = ["-tnum"] }));

        // -0.0 and +0.0 normalize to the same layout cache key.
        Assert.Same(
            engine.Layout("zero", Body, new TextLayoutOptions(MaxWidth: 0.0)),
            engine.Layout("zero", Body, new TextLayoutOptions(MaxWidth: -0.0)));
    }

    [Fact]
    public void NonRebuildingBackendDropsFontBytesWhilePreservingReportSha256()
    {
        var stub = new TrappingStubBackend { RebuildEnabled = false };
        using var engine = TextEngine.Create(stub);
        var inter = BundledFonts.ReadBytes("Inter.ttf");
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(inter));
        Assert.Equal(expectedSha, engine.Report().Faces[0].Sha256);

        var payload = new byte[4 * 1024 * 1024];
        new Random(7).NextBytes(payload);
        var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 8; i++)
            engine.RegisterFace(payload, $"big-{i}", Hinting.Light);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(payloadSha, engine.Report().Faces[^1].Sha256);
        // Retaining 8 copies of a 4 MiB font allocates >= 32 MiB; dropping bytes allocates < 1 MiB.
        Assert.True(allocated < 1024 * 1024, $"Expected no managed font byte copy retention, allocated {allocated} bytes.");
    }

    [Fact]
    public void LayoutCacheRetainsOver2048EntriesAndOptionsAllocateZeroOnHit()
    {
        var defaults = new TextLayoutOptions();
        Assert.Equal(TextOverflow.Ellipsis, defaults.Overflow);
        Assert.Equal(TextAlign.Start, defaults.Align);
        Assert.Null(defaults.MaxWidth);

        using var engine = TextEngine.Create(new NativeTextBackend());
        var first = engine.Layout("item-0", Body);
        for (var i = 1; i < 2500; i++)
            _ = engine.Layout($"item-{i}", Body);

        Assert.Same(first, engine.Layout("item-0", Body));

        var withWidth = engine.Layout("item-0", Body, new TextLayoutOptions(MaxWidth: 80));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var hit = engine.Layout("item-0", Body, new TextLayoutOptions(MaxWidth: 80));
        var alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(withWidth, hit);
        Assert.Equal(0, alloc);

        var revBefore = engine.Revision;
        engine.RegisterFace(BundledFonts.ReadBytes("Inter.ttf"), "ui", Hinting.Light);
        Assert.True(engine.Revision > revBefore);
        Assert.NotSame(first, engine.Layout("item-0", Body));
    }

    private static (byte[] Bytes, uint Rare) BuildNotoPlusOne()
    {
        var bytes = BundledFonts.ReadBytes("NotoSansSC-GB2312.ttf");
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4, 2));
        var cmap = 0;
        for (var i = 0; i < numTables; i++)
        {
            var r = 12 + i * 16;
            if (bytes[r] == 'c' && bytes[r + 1] == 'm' && bytes[r + 2] == 'a' && bytes[r + 3] == 'p')
            {
                cmap = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(r + 8, 4));
                break;
            }
        }

        var subCount = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cmap + 2, 2));
        var seen = new HashSet<int>();
        uint rare = 0;
        for (var s = 0; s < subCount; s++)
        {
            var at = cmap + (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(cmap + 8 + s * 8, 4));
            if (!seen.Add(at) || BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at, 2)) != 4)
                continue;
            var segCount = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 6, 2)) / 2;
            for (var i = 0; i < segCount - 1; i++)
            {
                var endPos = at + 14 + i * 2;
                var nextStartPos = at + 16 + segCount * 2 + (i + 1) * 2;
                var rangePos = at + 16 + segCount * 6 + i * 2;
                var last = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(endPos, 2));
                var nextStart = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(nextStartPos, 2));
                if (last < 0x4E00 || last + 1 >= nextStart)
                    continue;
                if (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(rangePos, 2)) != 0)
                    continue;
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(endPos, 2), (ushort)(last + 1));
                rare = (uint)(last + 1);
                break;
            }
        }

        Assert.NotEqual(0u, rare);
        return (bytes, rare);
    }

    private sealed class TrappingStubBackend : ITextRasterBackend
    {
        private readonly List<(uint Index, Hinting Hinting)> _faces = [];
        private readonly List<(int Face, float Wght, float Opsz)> _instances = [];

        public int TrapFaceOnShape { get; set; } = -1;
        public int RebuildCount { get; private set; }
        public bool RebuildEnabled { get; set; } = true;
        public List<int> UnloadedFaces { get; } = [];
        public string Version => "freetype 0.0.0; harfbuzz 0.0.0";
        public bool CanRebuild => RebuildEnabled;

        public void UnloadFace(int face) => UnloadedFaces.Add(face);

        public int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting)
        {
            _faces.Add((index, hinting));
            return _faces.Count - 1;
        }

        public int GetInstance(int face, float wght, float opsz)
        {
            for (var i = 0; i < _instances.Count; i++)
            {
                if (_instances[i] == (face, wght, opsz))
                    return i;
            }
            _instances.Add((face, wght, opsz));
            return _instances.Count - 1;
        }

        public ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang)
        {
            var face = _instances[inst].Face;
            if (face == TrapFaceOnShape)
                throw new TextBackendTrapException("Simulated trap on corrupt face.");
            return [new ShapedGlyph(inst, face == 0 && utf16[0] == 'A' ? 1 : 0, 0, 500, 0, 0)];
        }

        public int GlyphFor(int inst, uint codePoint)
        {
            var face = _instances[inst].Face;
            if (face == 0 && codePoint == 'A') return 1;
            if (face == 4 && codePoint == '★') return 7;
            return 0;
        }

        public uint ScriptFor(uint codePoint) => 0x5A797979u; // Zyyy

        public FontMetrics GetMetrics(int inst) => new(1000, 800, 200, 0, 500, 700);

        public RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin) =>
            new(0, 0, 0, 0, []);

        public ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null) =>
            ProbeVerdict.Ok;

        public void Rebuild()
        {
            RebuildCount++;
            _faces.Clear();
            _instances.Clear();
        }
    }

    private sealed class CountingNativeBackend : ITextRasterBackend
    {
        private readonly NativeTextBackend _inner = new();

        public int AnalyzeCalls { get; private set; }
        public int ScriptForCalls { get; private set; }
        public int GlyphForCalls { get; private set; }
        public int ShapeCalls { get; private set; }

        public void ResetCounts() => (AnalyzeCalls, ScriptForCalls, GlyphForCalls, ShapeCalls) = (0, 0, 0, 0);

        public string Version => _inner.Version;
        public string BackendSha256 => _inner.BackendSha256;
        public int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting) => _inner.LoadFace(bytes, index, hinting);
        public void UnloadFace(int face) => _inner.UnloadFace(face);
        public int GetInstance(int face, float wght, float opsz) => _inner.GetInstance(face, wght, opsz);
        public ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang)
        {
            ShapeCalls++;
            return _inner.Shape(inst, utf16, features, script, lang);
        }
        public int GlyphFor(int inst, uint codePoint)
        {
            GlyphForCalls++;
            return _inner.GlyphFor(inst, codePoint);
        }
        public uint ScriptFor(uint codePoint)
        {
            ScriptForCalls++;
            return _inner.ScriptFor(codePoint);
        }
        public void AnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
        {
            AnalyzeCalls++;
            _inner.AnalyzeCodePoints(codePoints, instances, scripts, coverage);
        }
        public FontMetrics GetMetrics(int inst) => _inner.GetMetrics(inst);
        public RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin) => _inner.Rasterize(inst, glyphId, size26_6, bin);
        public ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null) =>
            _inner.ProbeFace(bytes, index, hinting, testCodePoint);
    }
}
