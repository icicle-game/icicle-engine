using System.Text;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Importers.Tests;

public sealed class ImageImporterTests
{
    private static byte[] MakeSolidPng(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return PngCodec.EncodeRgba8(width, height, rgba);
    }

    [Fact]
    public async Task SquarePowerOfTwoPngDefaultsToWrapWithFullMipChain()
    {
        byte[] png = MakeSolidPng(16, 16, 200, 100, 50, 255);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["tile.png"] = png });

        ImportResult result = await ImportPipeline.ImportAssetAsync(
            ImageImporter.Definition,
            "tile.png",
            p => source.ReadAsync(p));

        Assert.Equal("icicle.image", ImageImporter.Definition.Id);
        Assert.Equal(6, ImageImporter.Definition.Version);
        Assert.True(result.Assets.TryGetValue("", out byte[]? bakedBytes));

        BakedTexture tex = BakedTextureCodec.Decode(bakedBytes);
        Assert.Equal(TextureUsage.Wrap, tex.Usage);
        Assert.Equal(TextureColorSpace.Srgb, tex.ColorSpace);
        Assert.Equal(SamplerKind.LinearRepeat, tex.Sampler);
        Assert.Equal((16, 16), tex.SourceSize);
        Assert.Equal(256, tex.Width);
        Assert.Equal(256, tex.Height);
        // 256 -> 128 -> 64 -> 32 -> 16 -> 8 -> 4 -> 2 -> 1 = 9 mip levels
        Assert.Equal(9, tex.Levels.Count);
        Assert.Equal(256 * 256 * 4, tex.Levels[0].Length);
        Assert.Equal(4, tex.Levels[^1].Length);
        Assert.Equal(200, tex.Levels[^1][0]);
        Assert.Equal(100, tex.Levels[^1][1]);
        Assert.Equal(50, tex.Levels[^1][2]);
        Assert.Equal(255, tex.Levels[^1][3]);
    }

    [Fact]
    public async Task NonSquarePngDefaultsToAtlasKeepingSourceSize()
    {
        byte[] png = MakeSolidPng(12, 8, 10, 20, 30, 255);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["ui.png"] = png });

        ImportResult result = await ImportPipeline.ImportAssetAsync(
            ImageImporter.Definition,
            "ui.png",
            p => source.ReadAsync(p));

        BakedTexture tex = BakedTextureCodec.Decode(result.Assets[""]);
        Assert.Equal(TextureUsage.Atlas, tex.Usage);
        Assert.Equal(SamplerKind.LinearClamp, tex.Sampler);
        Assert.Equal((12, 8), tex.SourceSize);
        Assert.Equal(12, tex.Width);
        Assert.Equal(8, tex.Height);
        Assert.Single(tex.Levels);
    }

    [Fact]
    public async Task ImportsJpegFixture()
    {
        string jpgPath = Path.Combine(TestHelpers.FindRepoRoot(), "Tests", "Icicle.Importers.Tests", "Fixtures", "Jpeg", "24x48-420.jpg");
        byte[] jpg = await File.ReadAllBytesAsync(jpgPath);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["photo.jpg"] = jpg });

        ImportResult result = await ImportPipeline.ImportAssetAsync(
            ImageImporter.Definition,
            "photo.jpg",
            p => source.ReadAsync(p));

        BakedTexture tex = BakedTextureCodec.Decode(result.Assets[""]);
        Assert.Equal(TextureUsage.Atlas, tex.Usage);
        Assert.Equal((24, 48), tex.SourceSize);
        Assert.Equal(24, tex.Width);
        Assert.Equal(48, tex.Height);
    }

    [Fact]
    public async Task ImportSettingsSidecarOverridesColorSpaceUsageSamplerNineSliceAndSlices()
    {
        byte[] rgba = new byte[6 * 4 * 4];
        // Distinct pixel at (2, 1)
        int at = (1 * 6 + 2) * 4;
        rgba[at] = 250; rgba[at + 1] = 125; rgba[at + 2] = 60; rgba[at + 3] = 200;
        byte[] png = PngCodec.EncodeRgba8(6, 4, rgba);

        string toml = """
        id = "abc1234567"
        colorSpace = "linear"
        usage = "wrap"
        sampler = "nearest-clamp"
        pixelsPerUnit = 32
        anchor = [0.25, 0.75]
        nineSlice = [1, 2, 1, 2]
        slices = [
          { name = "hero", rect = [2, 1, 2, 2], anchor = [0.0, 1.0], nineSlice = [0, 1, 0, 1] }
        ]
        """;

        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]>
        {
            ["sheet.png"] = png,
            ["sheet.png.import"] = Encoding.UTF8.GetBytes(toml),
        });

        ImportResult r1 = await ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "sheet.png", p => source.ReadAsync(p));
        ImportResult r2 = await ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "sheet.png", p => source.ReadAsync(p));

        Assert.Equal(r1.Key, r2.Key);

        BakedTexture whole = BakedTextureCodec.Decode(r1.Assets[""]);
        Assert.Equal(TextureColorSpace.Linear, whole.ColorSpace);
        Assert.Equal(TextureUsage.Wrap, whole.Usage);
        Assert.Equal(SamplerKind.NearestClamp, whole.Sampler);
        Assert.Equal(32f, whole.PixelsPerUnit);
        Assert.Equal((0.25f, 0.75f), whole.Anchor);
        Assert.Equal((1, 2, 1, 2), whole.NineSlice);

        Assert.True(r1.Assets.TryGetValue("frame/hero", out byte[]? frameBytes));
        BakedTexture frame = BakedTextureCodec.Decode(frameBytes);
        Assert.Equal(TextureUsage.Atlas, frame.Usage);
        Assert.Equal(SamplerKind.NearestClamp, frame.Sampler);
        Assert.Equal((2, 2), frame.SourceSize);
        Assert.Equal((0f, 1f), frame.Anchor);
        Assert.Equal((0, 1, 0, 1), frame.NineSlice);
        Assert.Equal([250, 125, 60, 200], frame.Levels[0][..4]);
    }

    [Fact]
    public async Task ImportKeyChangesWhenSettingsChange()
    {
        byte[] png = MakeSolidPng(8, 8, 128, 128, 128);
        var srgbSource = new MemoryAssetSource("a", new Dictionary<string, byte[]> { ["a.png"] = png });
        var linSource = new MemoryAssetSource("b", new Dictionary<string, byte[]>
        {
            ["a.png"] = png,
            ["a.png.import"] = Encoding.UTF8.GetBytes("colorSpace = \"linear\"\n"),
        });

        ImportResult r1 = await ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "a.png", p => srgbSource.ReadAsync(p));
        ImportResult r2 = await ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "a.png", p => linSource.ReadAsync(p));

        Assert.NotEqual(r1.Key, r2.Key);
    }

    [Theory]
    [InlineData("slices = [{ name = \"bad\", rect = [3, 0, 2, 2] }]", "slices[0].rect")]
    [InlineData("pixelsPerUnit = 0", "\"pixelsPerUnit\"")]
    [InlineData("pixelsPerUnit = 1e300", "\"pixelsPerUnit\"")]
    [InlineData("anchor = [0.5, 1e300]", "\"anchor[1]\"")]
    [InlineData("slices = [{ name = \"a\", rect = [0, 0, 2, 2], anchor = [1e300, 0] }]", "\"slices[0].anchor[0]\"")]
    public async Task ASettingTheTextureCannotHoldIsRefusedByItsKey(string settings, string named)
    {
        var source = new MemoryAssetSource("a", new Dictionary<string, byte[]>
        {
            ["a.png"] = MakeSolidPng(4, 4, 1, 2, 3),
            ["a.png.import"] = Encoding.UTF8.GetBytes(settings + "\n"),
        });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "a.png", p => source.ReadAsync(p)));
        Assert.Contains(named, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsSliceRectWhoseEndOverflowsInt()
    {
        var source = new MemoryAssetSource("a", new Dictionary<string, byte[]>
        {
            ["a.png"] = MakeSolidPng(4, 4, 1, 2, 3),
            ["a.png.import"] = Encoding.UTF8.GetBytes("slices = [{ name = \"a\", rect = [2147483000, 0, 1000, 1] }]\n"),
        });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportPipeline.ImportAssetAsync(ImageImporter.Definition, "a.png", p => source.ReadAsync(p)));
        Assert.Contains("slices[0].rect must lie within the 4x4 image", ex.Message, StringComparison.Ordinal);
    }
}
