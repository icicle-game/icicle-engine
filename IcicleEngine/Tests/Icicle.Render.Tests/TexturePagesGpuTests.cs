using Icicle.Gpu;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

public sealed class TexturePagesGpuTests
{
    private const uint Side = 61;

    /// <summary>
    /// Every texel of every level is its own random color, so that a texel from the wrong place or level shows; with
    /// <paramref name="run"/>, that many in a row share one.
    /// </summary>
    internal static BakedTexture Noise(
        int width, int height, SamplerKind sampler, int seed = 1, TextureColorSpace space = TextureColorSpace.Linear, int run = 1)
    {
        var random = new Random(seed);
        var levels = new List<byte[]>();
        for (var (w, h) = (width, height); ; (w, h) = (Math.Max(1, w / 2), Math.Max(1, h / 2)))
        {
            var texels = new byte[4 * w * h];
            random.NextBytes(texels);
            for (var i = 0; i < w * h; i++) texels.AsSpan(4 * (i - i % w % run), 4).CopyTo(texels.AsSpan(4 * i));
            levels.Add(texels);
            if (w == 1 && h == 1) break;
        }
        return new BakedTexture
        {
            ColorSpace = space,
            Usage = TextureUsage.Wrap,
            Sampler = sampler,
            SourceSize = (width, height),
            Width = width,
            Height = height,
            Levels = levels,
        };
    }

    /// <summary>What a Texture shows at a point and a level of detail by the definition of its sampler, on RGBA8 levels.</summary>
    private static float[] Sampled(BakedTexture texture, float u, float v, float lod)
    {
        var nearest = texture.Sampler.IsNearest();
        lod = Math.Clamp(nearest ? MathF.Floor(lod + 0.5f) : lod, 0f, texture.Levels.Count - 1);
        var fine = (int)lod;
        var color = InLevel(fine);
        if (lod == fine) return color;
        var coarse = InLevel(fine + 1);
        return [.. color.Select((c, i) => float.Lerp(c, coarse[i], lod - fine))];

        float[] InLevel(int level)
        {
            var (w, h) = (Math.Max(1, texture.Width >> level), Math.Max(1, texture.Height >> level));
            if (nearest) return Texel((int)MathF.Floor(u * w), (int)MathF.Floor(v * h));
            var (x, y) = (u * w - 0.5f, v * h - 0.5f);
            var (left, top) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
            var (a, b, c, d) = (Texel(left, top), Texel(left + 1, top), Texel(left, top + 1), Texel(left + 1, top + 1));
            return [.. a.Select((_, i) => float.Lerp(float.Lerp(a[i], b[i], x - left), float.Lerp(c[i], d[i], x - left), y - top))];

            float[] Texel(int x, int y)
            {
                (x, y) = texture.Sampler.IsRepeat()
                    ? (((x % w) + w) % w, ((y % h) + h) % h)
                    : (Math.Clamp(x, 0, w - 1), Math.Clamp(y, 0, h - 1));
                return [.. texture.Levels[level].AsSpan(4 * (y * w + x), 4).ToArray().Select(static value => (float)value)];
            }
        }
    }

    internal static async Task AssertShowsAsync(GpuSession session, TexturePages pages, TextureTable table, string key, BakedTexture texture, float lod)
    {
        const float from = -1.03f;
        const float across = 3.1f;
        var pixels = await CompressedTextureTests.SamplePageEntryOnGpuAsync(session, pages, table, table.HandleOf(key), Side, Side, lod, from, across);
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var (u, v) = (from + across * (x + 0.5f) / Side, from + across * (y + 0.5f) / Side);
                var expected = Sampled(texture, u, v, lod);
                for (var i = 0; i < 4; i++)
                {
                    var actual = pixels[(int)(4 * (y * Side + x)) + i];
                    Assert.True(
                        MathF.Abs(expected[i] - actual) <= 3f,
                        $"{key} at ({u}, {v}), lod {lod}, channel {i}: {actual} instead of {expected[i]}");
                }
            }
        }
    }

    [Theory]
    [InlineData(512, 512, SamplerKind.LinearRepeat, false)]
    [InlineData(512, 512, SamplerKind.LinearClamp, false)]
    [InlineData(512, 512, SamplerKind.NearestRepeat, false)]
    [InlineData(512, 512, SamplerKind.NearestClamp, false)]
    [InlineData(512, 512, SamplerKind.LinearRepeat, true)]
    [InlineData(1024, 128, SamplerKind.LinearRepeat, false)]
    [InlineData(32, 512, SamplerKind.LinearClamp, false)]
    [InlineData(512, 2, SamplerKind.LinearRepeat, true)]
    [InlineData(64, 64, SamplerKind.LinearRepeat, false)]
    [InlineData(8, 4, SamplerKind.LinearRepeat, false)]
    [InlineData(1, 1, SamplerKind.LinearRepeat, false)]
    public async Task ATextureCutIntoPagesShowsWhatItsMipLevelsHold(int width, int height, SamplerKind sampler, bool compressed)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var session = GpuSession.CreateBorrowed(
            compressed ? native.Device : new CompressedTextureTests.StrippedFeaturesDevice(native.Device, new HashSet<string>()));
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1));
        using var table = new TextureTable(pages.White);
        // A level lower than a block is compressed anew with its rows repeated, which only two colors in the block survive unchanged.
        var texture = Noise(width, height, sampler, run: height < 4 ? 4 : 1);
        if (compressed) texture = BlockTextureCodec.TranscodeMipChain(texture, GpuTextureFormat.Bc7RgbaUnorm);
        session.Device.PushErrorScope(GpuErrorFilter.Validation);

        // The second and third Texture make the cache grow, and must leave the first one as it was.
        table.Place("first", pages.Add(texture));
        table.Place("second", pages.Add(Noise(512, 512, sampler, seed: 2)));
        table.Place("third", pages.Add(Noise(512, 512, sampler, seed: 3)));

        if (compressed) texture = BlockTextureCodec.TranscodeMipChain(texture, GpuTextureFormat.Rgba8Unorm);
        foreach (var lod in (float[])[-1f, 0f, 0.4f, 1f, 2.75f, 3f, 4.5f, 5f, 6.3f, 7f, 8.5f, 12f])
            await AssertShowsAsync(session, pages, table, "first", texture, lod);
        Assert.Null(await session.Device.PopErrorScopeAsync());
    }

    [Fact]
    public async Task AnSrgbTextureIsReadAsLinearLight()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1));
        using var table = new TextureTable(pages.White);
        foreach (var size in (int[])[256, 512])
        {
            var gray = Noise(size, size, SamplerKind.LinearRepeat) with { ColorSpace = TextureColorSpace.Srgb };
            foreach (var level in gray.Levels) level.AsSpan().Fill(188);
            table.Place($"gray{size}", pages.Add(gray));

            var pixels = await CompressedTextureTests.SamplePageEntryOnGpuAsync(session, pages, table, table.HandleOf($"gray{size}"), 1, 1, 0f);

            // 188 of 255 in sRGB is half the light.
            Assert.InRange(pixels[0], 126, 130);
            Assert.InRange(pixels[3], 187, 189);
        }
    }

    [Fact]
    public async Task ATextureTakesNoMorePagesThanItHasAndGivesThemBack()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        using var session = GpuSession.CreateBorrowed(new CompressedTextureTests.StrippedFeaturesDevice(native.Device, new HashSet<string>()));
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1));
        int Used() => pages.Stats().Single(static s => s.Key == "pages/rgba8unorm").Slots.Used;

        // 1024x256: 8x2, 4x1, 2 and 1 pages for the levels over 64 texels, and one for the rest.
        var wide = pages.Add(Noise(1024, 256, SamplerKind.LinearRepeat));
        Assert.Equal(16 + 4 + 2 + 1 + 1, Used());
        var small = pages.Add(Noise(64, 64, SamplerKind.LinearRepeat));
        Assert.Equal(25, Used());

        pages.Remove(wide);
        Assert.Equal(1, Used());
        pages.Remove(small);
        Assert.Equal(0, Used());
    }

    [Theory]
    [InlineData(300, 256)]
    [InlineData(32768, 16)]
    public async Task ATextureWithSidesTheCacheCannotCutIsRefused(int width, int height)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1));
        var texture = Noise(4, 4, SamplerKind.LinearRepeat) with { Width = width, Height = height };

        Assert.Contains($"{width}x{height}", Assert.Throws<ArgumentOutOfRangeException>(() => pages.Add(texture)).Message);
    }
}
