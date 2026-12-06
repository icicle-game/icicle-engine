using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Text;
using Icicle.UI.Tokens;

namespace Icicle.UI.Tests;

public sealed class PaintAndTextTests
{
    private static readonly Lazy<TextEngine> SharedEngine =
        new(() => TextEngine.LoadAsync().GetAwaiter().GetResult());

    private static TextEngine Engine => SharedEngine.Value;

    // --- Snapping, Radii, Clips, Outline, Shadow ---

    [Fact]
    public void SnapRectRoundsEachEdgeIndependentlyAndPreservesPositiveMinimum()
    {
        Assert.Equal(new DeviceRect(13, 0, 13, 5), UiPaint.SnapRect(10.3, 0, 10.3, 4, 1.25));
        var a = UiPaint.SnapRect(0, 0, 10.3, 4, 1.5);
        var b = UiPaint.SnapRect(10.3, 0, 7, 4, 1.5);
        Assert.Equal(a.X + a.Width, b.X);
        Assert.Equal(new DeviceRect(2, 2, 6, 6), UiPaint.SnapRect(1, 1, 3, 3, 2));
        Assert.Equal(new DeviceRect(4, 4, 1, 1), UiPaint.SnapRect(4, 4, 0.2, 0.2, 1));
        Assert.Equal(new DeviceRect(4, 4, 0, 3), UiPaint.SnapRect(4, 4, 0, 3, 1));
    }

    [Theory]
    [InlineData(0, 1.5, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 1.25, 1)]
    [InlineData(1, 1.5, 1)]
    [InlineData(1, 2, 2)]
    [InlineData(2, 1.25, 2)]
    [InlineData(2, 1.5, 3)]
    [InlineData(0.5, 1, 1)]
    [InlineData(1.5, 1, 1)]
    public void SnapStrokeRoundsHalfTowardZeroWithMinimumOne(double w, double scale, double expected)
    {
        Assert.Equal(expected, UiPaint.SnapStroke(w, scale));
    }

    [Fact]
    public void SnapLineCentersOddWidthsAndEdgesEvenWidths()
    {
        var (h0, h1) = UiPaint.SnapLine(new DevicePoint(1.2, 5.0), new DevicePoint(10.6, 5.0), 1, 1.0);
        Assert.Equal(new DevicePoint(1, 5.5), h0);
        Assert.Equal(new DevicePoint(11, 5.5), h1);

        var (v0, v1) = UiPaint.SnapLine(new DevicePoint(5.0, 2.0), new DevicePoint(5.0, 8.0), 2, 1.0);
        Assert.Equal(new DevicePoint(5, 2), v0);
        Assert.Equal(new DevicePoint(5, 8), v1);

        var (d0, d1) = UiPaint.SnapLine(new DevicePoint(1.5, 2.5), new DevicePoint(4.5, 6.5), 1, 2.0);
        Assert.Equal(new DevicePoint(3.0, 5.0), d0);
        Assert.Equal(new DevicePoint(9.0, 13.0), d1);
    }

    [Fact]
    public void FitRadiiScalesOverlappingCornersAndCapsAtHalfShorterSide()
    {
        var r = UiPaint.FitRadii(new Radii(80, 40, 0, 0), 100, 200);
        Assert.Equal(50.0, r.TopLeft, 9);
        Assert.Equal(40.0 * 100.0 / 120.0, r.TopRight, 9);
        Assert.Equal(0.0, r.BottomRight);
        Assert.Equal(0.0, r.BottomLeft);

        Assert.Equal(new Radii(10, 0, 0, 0), UiPaint.FitRadii(new Radii(30, 0, 0, 0), 100, 20));
    }

    [Fact]
    public void IntersectClipPreservesOnlySharedCornerRadiiWithHalfPixelTolerance()
    {
        var island = UiPaint.IntersectClip(null, new DeviceRect(0, 0, 100, 100), Radii.All(8));
        var scroll = UiPaint.IntersectClip(island, new DeviceRect(0, 20, 100, 80), Radii.Zero);
        Assert.Equal(new UiClip(new DeviceRect(0, 20, 100, 80), new Radii(0, 0, 8, 8)), scroll);

        var outer = UiPaint.IntersectClip(null, new DeviceRect(10, 10, 50, 50), Radii.All(4));
        var near = UiPaint.IntersectClip(outer, new DeviceRect(0, 10.4, 30, 100), new Radii(6, 0, 0, 0));
        Assert.Equal(10, near.Rect.X, 9);
        Assert.Equal(10.4, near.Rect.Y, 9);
        Assert.Equal(20, near.Rect.Width, 9);
        Assert.Equal(49.6, near.Rect.Height, 9);
        Assert.Equal(new Radii(4, 0, 0, 4), near.Radii);

        var exact = UiPaint.IntersectClip(outer, new DeviceRect(10, 10, 20, 20), new Radii(6, 0, 0, 0));
        Assert.Equal(new Radii(6, 0, 0, 0), exact.Radii);

        var disjoint = UiPaint.IntersectClip(outer, new DeviceRect(100, 0, 5, 5), Radii.Zero);
        Assert.Equal(new DeviceRect(100, 10, 0, 0), disjoint.Rect);
    }

    [Fact]
    public void OutlineRectAndSnapShadowFollowDevicePixelRules()
    {
        var outline = UiPaint.OutlineRect(new DeviceRect(10, 10, 20, 20), new Radii(4, 0, 0, 0), 2, 1);
        Assert.Equal(new UiClip(new DeviceRect(7, 7, 26, 26), new Radii(7, 0, 0, 0)), outline);

        var black = new UiColor(0, 0, 0, 0.5);
        var snapped = UiPaint.SnapShadow(new UiShadow(0.5, 1, 2.5, 1, black), 1.5);
        Assert.Equal(new DeviceShadow(1, 2, 3.75, 2, black, false), snapped);
    }

    // --- UiInstanceList 128 B layout, gradients, batching, backdrop ---

    [Fact]
    public void InstanceListPacksExactly128BytesPerInstanceAndStoresSlotFAsUInt32()
    {
        Assert.Equal(128, UiInstanceList.InstanceBytes);
        var list = new UiInstanceList();
        list.Rect(new DeviceRect(1, 2, 3, 4), new Radii(5, 6, 7, 8), new UiColor(0.1, 0.2, 0.3, 0.4));
        var clip = list.Clip(new UiClip(new DeviceRect(5, 6, 50, 60), Radii.All(2)));
        list.Segment(new DevicePoint(10, 11), new DevicePoint(12, 13), 3, new UiColor(1, 0, 0, 1), clip, round: true);
        list.Bezier(new DevicePoint(0, 0), new DevicePoint(5, 10), new DevicePoint(10, 0), 2, UiColor.White, clip);

        Assert.Equal(3, list.Count);
        Assert.Equal(3 * 128, list.InstanceBytesSpan.Length);
        var f32 = list.Instances;
        var u32 = MemoryMarshal.Cast<float, uint>(f32);

        Assert.Equal([1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f], f32[..8].ToArray());
        Assert.Equal(0.1f, f32[8], 5);
        Assert.Equal(0u, u32[20]);
        Assert.Equal(0u, u32[21]);

        Assert.Equal([10f, 11f, 12f, 13f], f32.Slice(32, 4).ToArray());
        Assert.Equal((uint)UiPrimitive.Segment | (1u << 8), u32[52]);
        Assert.Equal(1u, u32[53]);
        Assert.Equal(3f, f32[56]);

        Assert.Equal((uint)UiPrimitive.Bezier, u32[84]);
        Assert.Equal([0f, 0f, 10f, 0f], f32.Slice(64, 4).ToArray());
        Assert.Equal([5f, 10f, 0f, 0f], f32.Slice(68, 4).ToArray());

        // Entry 0 is "no clip"; entry 1 holds [x0, y0, x1, y1, tl, tr, br, bl].
        Assert.Equal(2, list.ClipCount);
        Assert.Equal([5f, 6f, 55f, 66f, 2f, 2f, 2f, 2f], list.Clips.Slice(8, 8).ToArray());
    }

    [Fact]
    public void InstanceListPacksDropAndInsetShadowsCorrectly()
    {
        var box = new DeviceRect(10, 10, 40, 20);
        var radii = new Radii(4, 4, 4, 0);
        var black = new UiColor(0, 0, 0, 0.5);
        var list = new UiInstanceList();
        list.Shadow(box, radii, new DeviceShadow(0, 4, 12, 2, black, Inset: false));
        list.Shadow(box, radii, new DeviceShadow(1, 2, 8, 2, black, Inset: true));

        var f = list.Instances;
        var u = MemoryMarshal.Cast<float, uint>(f);
        Assert.Equal((uint)UiPrimitive.Shadow, u[20]);
        Assert.Equal([8f, 12f, 44f, 24f], f.Slice(0, 4).ToArray());
        Assert.Equal([6f, 6f, 6f, 0f], f.Slice(4, 4).ToArray());
        Assert.Equal([8f - 18f, 12f - 18f, 44f + 36f, 24f + 36f], f.Slice(12, 4).ToArray());
        Assert.Equal([10f, 10f, 40f, 20f], f.Slice(16, 4).ToArray());
        Assert.Equal([4f, 4f, 4f, 0f], f.Slice(24, 4).ToArray());
        Assert.Equal([6f, 0f, 0f, 0f], f.Slice(28, 4).ToArray());

        Assert.Equal((uint)UiPrimitive.Shadow | (1u << 8), u[52]);
        Assert.Equal([10f, 10f, 40f, 20f], f.Slice(32, 4).ToArray());
        Assert.Equal([13f, 14f, 36f, 16f], f.Slice(48, 4).ToArray());
        Assert.Equal([2f, 2f, 2f, 0f], f.Slice(56, 4).ToArray());
    }

    [Fact]
    public void InstanceListPacksOklabAndSrgbGradientsAndEnforcesMaxStops()
    {
        var list = new UiInstanceList();
        var c0 = new UiColor(1, 0, 0, 0.5);
        var c1 = new UiColor(0, 0, 1, 1.0);
        var gradOklab = UiGradient.Linear(90, [new(0, c0), new(1, c1)], UiGradientSpace.Oklab);
        var gradSrgb = UiGradient.Radial((0.5, 0.5), (0.5, 0.25), [new(0, c0), new(1, c1)], UiGradientSpace.Srgb);

        list.Rect(new DeviceRect(0, 0, 100, 40), Radii.Zero, gradOklab);
        list.Rect(new DeviceRect(10, 20, 80, 40), Radii.Zero, gradSrgb);

        var f = list.Instances;
        var u = MemoryMarshal.Cast<float, uint>(f);
        // Linear Oklab: flags = 1 | 8 = 9
        Assert.Equal((9u << 8) | (uint)UiPrimitive.Rect, u[20]);
        Assert.Equal(0u, u[22]);
        Assert.Equal(2u, u[23]);
        Assert.Equal(0f, f[24], 4);
        Assert.Equal(20f, f[25], 4);
        Assert.Equal(100f, f[26], 4);
        Assert.Equal(20f, f[27], 4);

        // Radial sRGB: flags = 2 | 4 | 8 = 14
        Assert.Equal((14u << 8) | (uint)UiPrimitive.Rect, u[52]);
        Assert.Equal(2u, u[54]);
        Assert.Equal(2u, u[55]);
        Assert.Equal([50f, 40f, 40f, 10f], f.Slice(56, 4).ToArray());

        // Stop 0 is premultiplied Oklab
        var lab = ColorMath.ToOklab(c0);
        Assert.Equal((float)(lab.L * 0.5), list.Stops[0], 5);
        Assert.Equal((float)(lab.A * 0.5), list.Stops[1], 5);
        Assert.Equal((float)(lab.B * 0.5), list.Stops[2], 5);
        Assert.Equal(0.5f, list.Stops[3], 5);
        Assert.Equal(0f, list.Stops[4], 5);

        // Stop 2 is premultiplied sRGB
        Assert.Equal([0.5f, 0f, 0f, 0.5f, 0f], list.Stops.Slice(16, 5).ToArray());

        var tooMany = Enumerable.Range(0, 17).Select(i => new UiColorStop(i / 16.0, UiColor.White)).ToArray();
        Assert.Throws<ArgumentException>(() =>
            list.Rect(new DeviceRect(0, 0, 10, 10), Radii.Zero, UiGradient.Linear(0, tooMany)));
    }

    [Fact]
    public void InstanceListBreaksBatchesOnlyOnImageTextureSwitchOrFirstBackdrop()
    {
        var list = new UiInstanceList();
        var texA = new FakeGpuTexture("a", 32, 32);
        var texB = new FakeGpuTexture("b", 32, 32);

        list.Rect(new DeviceRect(0, 0, 1, 1), Radii.Zero, UiColor.White);
        list.Image(new DeviceRect(0, 0, 1, 1), texA);
        list.Glyph(new DeviceRect(0, 0, 1, 1), Sides.UnitUv, UiColor.White);
        list.Image(new DeviceRect(0, 0, 1, 1), texA);
        list.Image(new DeviceRect(0, 0, 1, 1), texB);
        list.Rect(new DeviceRect(0, 0, 1, 1), Radii.Zero, UiColor.White);
        // First backdrop breaks batch; second does not.
        list.Backdrop(new DeviceRect(10, 10, 20, 20), Radii.All(4), 12);
        list.Backdrop(new DeviceRect(25, 15, 20, 20), Radii.All(4), 16);

        Assert.Equal(3, list.Batches.Count);
        Assert.Equal((0, 4, (IGpuTexture?)texA), (list.Batches[0].First, list.Batches[0].Count, list.Batches[0].Texture));
        Assert.Equal((4, 2, (IGpuTexture?)texB), (list.Batches[1].First, list.Batches[1].Count, list.Batches[1].Texture));
        Assert.Equal((6, 2, (IGpuTexture?)null), (list.Batches[2].First, list.Batches[2].Count, list.Batches[2].Texture));

        var area = Assert.IsType<UiBackdropArea>(list.BackdropArea);
        Assert.Equal(6, area.First);
        Assert.Equal(new DeviceRect(10, 10, 35, 25), area.Rect);
        Assert.Equal(16, area.Radius);

        var cap = UiPaint.BackdropCapture(area, 100, 100);
        Assert.Equal(new DeviceRect(0, 0, 69, 59), cap.Rect);
        Assert.Equal(3, cap.Levels);

        list.Reset();
        Assert.Equal(0, list.Count);
        Assert.Empty(list.Batches);
        Assert.Null(list.BackdropArea);
    }

    // --- UiImageCache & FitImage ---

    [Fact]
    public void ImageCacheUploadsOncePerKeyEvictsAfter120UndrawnFramesAndResolvesWindowTextures()
    {
        var device = new FakeGpuDevice();
        var winTex = new FakeGpuTexture("win", 64, 64);
        using var cache = new UiImageCache(device, (app, win) => app == "game" && win == "main" ? winTex : null);

        Assert.Same(winTex, cache.Resolve(UiImageSource.FromWindowTexture("game", "main")));
        Assert.Null(cache.Resolve(UiImageSource.FromWindowTexture("other", "main")));

        var pixels = new RgbaImage(2, 2, new byte[16]);
        var src = UiImageSource.FromPixels(pixels, "thumb:1");
        var first = cache.Resolve(src);
        var second = cache.Resolve(src);
        Assert.Same(first, second);
        Assert.Single(device.CreatedTextures);
        Assert.Single(device.FakeQueue.Writes);

        for (var i = 0; i < 120; i++)
        {
            cache.EndFrame();
        }
        Assert.False(device.CreatedTextures[0].Destroyed);

        // 120 frames undrawn (drawn=0, endFrame at frame=120 releases).
        cache.EndFrame();
        Assert.True(device.CreatedTextures[0].Destroyed);
    }

    [Fact]
    public void FitImageComputesFillContainCoverAndNone()
    {
        var box = new DeviceRect(0, 0, 100, 50);

        var fill = UiImageCache.FitImage(box, 100, 50, UiImageFit.Fill);
        Assert.Equal(box, fill.Rect);
        Assert.Equal(Sides.UnitUv, fill.Uv);
        Assert.True(fill.TexelExact);

        var contain = UiImageCache.FitImage(box, 20, 20, UiImageFit.Contain);
        Assert.Equal(new DeviceRect(25, 0, 50, 50), contain.Rect);
        Assert.False(contain.TexelExact);

        var cover = UiImageCache.FitImage(box, 20, 20, UiImageFit.Cover);
        Assert.Equal(box, cover.Rect);
        Assert.Equal(0.25, cover.Uv.Right, 9); // v0
        Assert.Equal(0.75, cover.Uv.Left, 9);  // v1

        var none = UiImageCache.FitImage(box, 40, 20, UiImageFit.None);
        Assert.Equal(new DeviceRect(30, 15, 40, 20), none.Rect);
        Assert.True(none.TexelExact);
    }

    // --- UiText, GlyphAtlas, TextRun ---

    [Fact]
    public void UiTextLayoutAndMeasureRespectLocaleAndModes()
    {
        var style = new TextStyle("ui", 12, 16);
        var text = new UiText("Hello world from icicle", style, Wrap: TextWrap.Word);
        var laid = UiText.LayoutUiText(Engine, text, maxWidth: 60, locale: "en-US");
        Assert.True(laid.LineCount >= 2);

        var measure = UiText.UiTextMeasure(Engine, text, "en-US");
        var (minW, minH) = measure(null, MeasureMode.MinContent);
        var (maxW, maxH) = measure(null, MeasureMode.MaxContent);
        var (exactW, _) = measure(80, MeasureMode.Exact);
        Assert.True(minW < maxW);
        Assert.True(minH >= maxH);
        Assert.Equal(80, exactW);
    }

    [Fact]
    public void UiTextCachesSingleLayoutSlotWithoutBreakingEqualityOrWithCopies()
    {
        using var engine = TextEngine.Create(new NativeTextBackend());
        using var otherEngine = TextEngine.Create(new NativeTextBackend());
        var style = new TextStyle("ui", 12, 16);
        var textA = new UiText("Cached label text", style, Wrap: TextWrap.Word);
        var textB = new UiText("Cached label text", style, Wrap: TextWrap.Word);

        var first = UiText.LayoutUiText(engine, textA, maxWidth: 80, locale: "en-US");
        Assert.Equal(textB, textA);
        Assert.Equal(textB.GetHashCode(), textA.GetHashCode());

        var before = GC.GetAllocatedBytesForCurrentThread();
        var hit = UiText.LayoutUiText(engine, textA, maxWidth: 80, locale: "en-US");
        var alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(first, hit);
        Assert.Equal(0, alloc);

        // With-copy must never serve the source instance's cached layout.
        var copy = textA with { Text = "Different text" };
        var copyLayout = UiText.LayoutUiText(engine, copy, maxWidth: 80, locale: "en-US");
        Assert.NotSame(first, copyLayout);
        Assert.NotEqual(first.Width, copyLayout.Width);

        // Changing maxWidth, locale, engine, or font revision invalidates the slot.
        Assert.NotSame(first, UiText.LayoutUiText(engine, textA, maxWidth: 40, locale: "en-US"));
        var zh = UiText.LayoutUiText(engine, textA, maxWidth: 80, locale: "zh-CN");
        Assert.NotSame(first, zh);
        Assert.NotSame(zh, UiText.LayoutUiText(otherEngine, textA, maxWidth: 80, locale: "zh-CN"));

        var zero = UiText.LayoutUiText(engine, textA, maxWidth: 0.0, locale: "en-US");
        var zeroBefore = GC.GetAllocatedBytesForCurrentThread();
        var negZero = UiText.LayoutUiText(engine, textA, maxWidth: -0.0, locale: "en-US");
        Assert.Same(zero, negZero);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - zeroBefore);

        var beforeReg = UiText.LayoutUiText(engine, textA, maxWidth: 80, locale: "en-US");
        engine.RegisterFace(BundledFonts.ReadBytes("Inter.ttf"), "ui", Hinting.Light);
        Assert.NotSame(beforeReg, UiText.LayoutUiText(engine, textA, maxWidth: 80, locale: "en-US"));
    }

    [Fact]
    public void GlyphAtlasPacksSubpixelBinsEvictsLruPageSkipsWhenAllUsedThisFrameAndSyncsGpu()
    {
        var warnings = 0;
        using var atlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 8), _ => warnings++);

        // Empty glyph (space) takes no atlas page.
        var space = Engine.Shape(" ", new ShapeStyle("ui", 12))[0];
        var empty = atlas.Glyph(space.Instance, space.Glyph, 12 * 64, 0);
        Assert.NotNull(empty);
        Assert.Equal(0, empty.Value.Width);
        Assert.Equal(0, atlas.Pages);

        // Separate subpixel bins pack separately.
        var letter = Engine.Shape("l", new ShapeStyle("ui", 12))[0];
        using var binAtlas = new GlyphAtlas(Engine);
        var b0 = binAtlas.Glyph(letter.Instance, letter.Glyph, 12 * 64, 0);
        var b1 = binAtlas.Glyph(letter.Instance, letter.Glyph, 12 * 64, 1);
        Assert.NotNull(b0);
        Assert.NotNull(b1);
        Assert.NotEqual((b0.Value.X, b0.Value.Y), (b1.Value.X, b1.Value.Y));
        Assert.Equal(b1, binAtlas.Glyph(letter.Instance, letter.Glyph, 12 * 64, 1));
        Assert.Equal(2, binAtlas.Glyphs);

        // Fill all 8 32x32 pages with 20px CJK glyphs across consecutive frames.
        var hanzi = Engine.Shape("中文排版测试字体图集", new ShapeStyle("ui", 20));
        const int size = 20 * 64;
        var pages = new int[8];
        for (var i = 0; i < 8; i++)
        {
            atlas.NextFrame();
            var g = atlas.Glyph(hanzi[i].Instance, hanzi[i].Glyph, size, 0);
            Assert.NotNull(g);
            pages[i] = g.Value.Page;
        }
        Assert.Equal(8, pages.Distinct().Count());
        Assert.Equal(8, atlas.Pages);

        // Sync to GPU device uploads pending glyphs to an r8unorm texture array.
        var device = new FakeGpuDevice();
        var gpuTex = atlas.Sync(device);
        Assert.Equal(GpuTextureFormat.R8Unorm, gpuTex.Format);
        Assert.Equal(8u, gpuTex.DepthOrArrayLayers);
        Assert.Equal(8, device.FakeQueue.Writes.Count);

        // Touch page 0 this frame so page 1 is LRU and gets evicted for glyph 8.
        atlas.NextFrame();
        var kept = atlas.Glyph(hanzi[0].Instance, hanzi[0].Glyph, size, 0);
        var ninth = atlas.Glyph(hanzi[8].Instance, hanzi[8].Glyph, size, 0);
        Assert.Equal(1, atlas.Evictions);
        Assert.Equal(1, atlas.Generation);
        Assert.Equal(pages[1], ninth!.Value.Page);
        Assert.Equal(kept, atlas.Glyph(hanzi[0].Instance, hanzi[0].Glyph, size, 0));

        // When every page is touched in the same frame, a new glyph is skipped and warned once.
        using var fullAtlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 8), _ => warnings++);
        for (var i = 0; i < 8; i++)
        {
            Assert.NotNull(fullAtlas.Glyph(hanzi[i].Instance, hanzi[i].Glyph, size, 0));
        }
        Assert.Null(fullAtlas.Glyph(hanzi[8].Instance, hanzi[8].Glyph, size, 0));
        Assert.Null(fullAtlas.Glyph(hanzi[9].Instance, hanzi[9].Glyph, size, 0));
        Assert.Equal(1, warnings);
        fullAtlas.NextFrame();
        Assert.NotNull(fullAtlas.Glyph(hanzi[8].Instance, hanzi[8].Glyph, size, 0));

        // Growing texture copies old layers and retires previous texture on nextFrame.
        var growDevice = new FakeGpuDevice();
        using var growAtlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 4));
        growAtlas.Glyph(hanzi[0].Instance, hanzi[0].Glyph, size, 0);
        var t1 = (FakeGpuTexture)growAtlas.Sync(growDevice);
        growAtlas.Glyph(hanzi[1].Instance, hanzi[1].Glyph, size, 0);
        var t2 = (FakeGpuTexture)growAtlas.Sync(growDevice);
        Assert.NotSame(t1, t2);
        Assert.Single(growDevice.Copies);
        Assert.False(t1.Destroyed);
        growAtlas.NextFrame();
        Assert.True(t1.Destroyed);
    }

    [Fact]
    public void GlyphLargerThanAPageIsSkippedWithOneWarningWithoutAddingOrEvictingPages()
    {
        var warnings = new List<string>();
        using var atlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 2), warnings.Add);
        var w = Engine.Shape("W", new ShapeStyle("ui", 64))[0];
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(atlas.Glyph(w.Instance, w.Glyph, 64 * 64, 0));
            atlas.NextFrame();
        }
        Assert.Equal(0, atlas.Pages);
        Assert.Equal(0, atlas.Evictions);
        Assert.Equal(0, atlas.Generation);
        Assert.Equal(0, atlas.Dropped);
        Assert.Single(warnings);
        Assert.Contains("larger than", warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void CachedSpaceDoesNotKeepItsPageFromBeingEvicted()
    {
        using var atlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 1), _ => { });
        var space = Engine.Shape(" ", new ShapeStyle("ui", 20))[0];
        var hanzi = Engine.Shape("中文", new ShapeStyle("ui", 20));
        Assert.NotNull(atlas.Glyph(space.Instance, space.Glyph, 20 * 64, 0));
        Assert.NotNull(atlas.Glyph(hanzi[0].Instance, hanzi[0].Glyph, 20 * 64, 0));
        atlas.NextFrame();

        Assert.NotNull(atlas.Glyph(space.Instance, space.Glyph, 20 * 64, 0));
        Assert.NotNull(atlas.Glyph(hanzi[1].Instance, hanzi[1].Glyph, 20 * 64, 0));
        Assert.Equal(1, atlas.Evictions);
    }

    [Fact]
    public void TextRunSelectsFourSubpixelBinsAndSnapsBaselineToWholePixels()
    {
        using var atlas = new GlyphAtlas(Engine);
        var layout = Engine.Layout("A", new TextStyle("ui", 12, 16));
        var list = new UiInstanceList();

        // Fractions 0.0, 0.25, 0.5, 0.75 should pick 4 distinct bins; 0.99 wraps to whole+1, bin 0.
        TextRun.PaintTextLayout(list, atlas, layout, 1.0, 10.0, 20.3, UiColor.White, 0);
        TextRun.PaintTextLayout(list, atlas, layout, 1.0, 10.25, 20.3, UiColor.White, 0);
        TextRun.PaintTextLayout(list, atlas, layout, 1.0, 10.5, 20.3, UiColor.White, 0);
        TextRun.PaintTextLayout(list, atlas, layout, 1.0, 10.75, 20.3, UiColor.White, 0);
        Assert.Equal(4, atlas.Glyphs);

        TextRun.PaintTextLayout(list, atlas, layout, 1.0, 10.99, 20.3, UiColor.White, 0);
        Assert.Equal(4, atlas.Glyphs); // Reused bin 0 at x=11
        Assert.Equal(5, list.Count);
        Assert.Equal(list.Instances[0] + 1f, list.Instances[4 * 32]);
        Assert.Equal(MathF.Floor(list.Instances[1]), list.Instances[1]); // Whole device pixel y
    }
}
