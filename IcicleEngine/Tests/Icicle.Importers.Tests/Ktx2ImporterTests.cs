using System.Buffers.Binary;
using System.Text;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Textures;

namespace Icicle.Importers.Tests;

public sealed class Ktx2ImporterTests
{
    private static byte[] MakeSolidRgba(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return rgba;
    }

    private static byte[][] MakeCompressedMipChain(int size, GpuTextureFormat format, byte r, byte g, byte b, byte a = 255)
    {
        var levels = new List<byte[]>();
        for (var s = size; s >= 1; s >>= 1)
        {
            var rgba = MakeSolidRgba(s, s, r, g, b, a);
            levels.Add(format.IsCompressed() ? BlockTextureCodec.Encode(rgba, s, s, format) : rgba);
        }
        return [.. levels];
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb, false)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, true)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb, false)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnorm, true)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb, false)]
    [InlineData(GpuTextureFormat.Bc4RUnorm, false)]
    [InlineData(GpuTextureFormat.Bc5RgUnorm, true)]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb, false)]
    [InlineData(GpuTextureFormat.Astc4x4Unorm, true)]
    [InlineData(GpuTextureFormat.Rgba8UnormSrgb, false)]
    [InlineData(GpuTextureFormat.Rgba8Unorm, true)]
    public void Ktx2CodecRoundTripsAllSupportedFormatsWithAndWithoutZlib(GpuTextureFormat format, bool zlib)
    {
        var levels = MakeCompressedMipChain(16, format, 190, 110, 45, 255);
        var encoded = Ktx2Codec.Encode(16, 16, format, levels, zlibCompress: zlib);
        Assert.True(Ktx2Codec.IsKtx2(encoded));

        if (zlib)
        {
            var raw = Ktx2Codec.Encode(16, 16, format, levels, zlibCompress: false);
            Assert.True(encoded.Length < raw.Length, $"Expected ZLIB KTX2 ({encoded.Length} B) < raw ({raw.Length} B)");
        }

        var decoded = Ktx2Codec.Decode(encoded);
        Assert.Equal(16, decoded.Width);
        Assert.Equal(16, decoded.Height);
        Assert.Equal(format, decoded.Format);
        Assert.Equal(levels.Length, decoded.Levels.Count);
        for (var i = 0; i < levels.Length; i++)
            Assert.Equal(levels[i], decoded.Levels[i]);
    }

    [Fact]
    public void Ktx2CodecFailsClosedOnUnsupportedSupercompressionDimensionsAndTruncation()
    {
        var valid = Ktx2Codec.Encode(8, 8, GpuTextureFormat.Bc7RgbaUnormSrgb, MakeCompressedMipChain(8, GpuTextureFormat.Bc7RgbaUnormSrgb, 100, 150, 200));

        // Bad magic & truncated header
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(new byte[32]));
        var badMagic = (byte[])valid.Clone();
        badMagic[0] = 0x00;
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(badMagic));

        // BasisLZ (scheme = 1)
        var basisLz = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(basisLz.AsSpan(44, 4), 1u);
        var ex1 = Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(basisLz));
        Assert.Contains("BasisLZ", ex1.Message, StringComparison.OrdinalIgnoreCase);

        // Zstandard (scheme = 2)
        var zstd = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(zstd.AsSpan(44, 4), 2u);
        var ex2 = Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(zstd));
        Assert.Contains("Zstandard", ex2.Message, StringComparison.OrdinalIgnoreCase);

        // 3D texture (pixelDepth = 2)
        var tex3d = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(tex3d.AsSpan(28, 4), 2u);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(tex3d));

        // Texture array (layerCount = 2)
        var texArr = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(texArr.AsSpan(32, 4), 2u);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(texArr));

        // Cubemap (faceCount = 6)
        var cube = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(cube.AsSpan(36, 4), 6u);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(cube));

        // Unsupported vkFormat (0)
        var badFmt = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badFmt.AsSpan(12, 4), 0u);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(badFmt));

        // Truncated payload
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(valid.AsSpan(0, valid.Length - 1)));
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, TextureColorSpace.Linear, true)]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb, TextureColorSpace.Srgb, true)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Rgba8UnormSrgb, TextureColorSpace.Srgb, false)]
    public async Task Ktx2ImporterFastPathPassesTierMipChainZeroTranscode(
        GpuTextureFormat format, TextureColorSpace expectedCs, bool zlib)
    {
        var levels = MakeCompressedMipChain(256, format, 210, 95, 40, 255);
        var ktxBytes = Ktx2Codec.Encode(256, 256, format, levels, zlibCompress: zlib);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["albedo.ktx2"] = ktxBytes });

        var result = await ImportPipeline.ImportAssetAsync(
            Ktx2Importer.Definition,
            "albedo.ktx2",
            p => source.ReadAsync(p));

        Assert.Equal("icicle.ktx2", Ktx2Importer.Definition.Id);
        Assert.Equal(1, Ktx2Importer.Definition.Version);
        var baked = BakedTextureCodec.Decode(result.Assets[""]);
        Assert.Equal(TextureUsage.Wrap, baked.Usage);
        Assert.Equal(expectedCs, baked.ColorSpace);
        Assert.Equal(format, baked.EffectiveFormat);
        Assert.Equal(256, baked.Width);
        Assert.Equal(256, baked.Height);
        Assert.Equal(9, baked.Levels.Count);
        // Zero-transcode guarantee: every mip level byte payload is bit-identical to the KTX2 source!
        for (var i = 0; i < levels.Length; i++)
            Assert.Equal(levels[i], baked.Levels[i]);
    }

    [Fact]
    public async Task Ktx2ImporterResamplesSingleMipOrNonTierTexturesToFullCompressedMipChain()
    {
        var singleMip = BlockTextureCodec.Encode(MakeSolidRgba(32, 32, 60, 170, 220, 255), 32, 32, GpuTextureFormat.Bc7RgbaUnormSrgb);
        var ktxBytes = Ktx2Codec.Encode(32, 32, GpuTextureFormat.Bc7RgbaUnormSrgb, [singleMip], zlibCompress: true);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]> { ["tile.ktx2"] = ktxBytes });

        var result = await ImportPipeline.ImportAssetAsync(
            Ktx2Importer.Definition,
            "tile.ktx2",
            p => source.ReadAsync(p));

        var baked = BakedTextureCodec.Decode(result.Assets[""]);
        Assert.Equal(TextureUsage.Wrap, baked.Usage);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, baked.EffectiveFormat);
        Assert.Equal((32, 32), baked.SourceSize);
        Assert.Equal(256, baked.Width);
        Assert.Equal(256, baked.Height);
        Assert.Equal(9, baked.Levels.Count);

        var decodedMipLast = BlockTextureCodec.Decode(baked.Levels[^1], 1, 1, baked.EffectiveFormat);
        Assert.InRange(decodedMipLast[0], 56, 64);
        Assert.InRange(decodedMipLast[1], 166, 174);
        Assert.InRange(decodedMipLast[2], 216, 224);
        Assert.Equal(255, decodedMipLast[3]);
    }

    [Fact]
    public async Task AssetStoreWithImportersPluginLoadsKtx2EndToEnd()
    {
        var levels = MakeCompressedMipChain(256, GpuTextureFormat.Bc7RgbaUnormSrgb, 120, 200, 80, 255);
        var ktxBytes = Ktx2Codec.Encode(256, 256, GpuTextureFormat.Bc7RgbaUnormSrgb, levels, zlibCompress: true);
        var source = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>
        {
            ["Assets/Textures/brick.ktx2"] = ktxBytes,
        });

        var sourcePlugin = new PluginDefinition(
            "test.ktx2source",
            requires: [ImportersPlugin.Instance, RenderAssetsPlugin.Plugin],
            register: [source]);
        await using var app = App.Create(new AppOptions(Plugins: [sourcePlugin]));
        await app.StartAsync();

        var handle = app.Assets.Load("icicle.texture:Assets/Textures/brick.ktx2");
        await app.Assets.SettledAsync();
        app.Step(0f);

        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(handle)?.State);
        var baked = app.Assets.GetData<BakedTexture>(handle);
        Assert.NotNull(baked);
        Assert.Equal(GpuTextureFormat.Bc7RgbaUnormSrgb, baked.EffectiveFormat);
        Assert.Equal(256, baked.Width);
        Assert.Equal(9, baked.Levels.Count);
    }

    [Theory]
    [InlineData("bc7", "srgb", GpuTextureFormat.Bc7RgbaUnormSrgb)]
    [InlineData("bc7", "linear", GpuTextureFormat.Bc7RgbaUnorm)]
    [InlineData("bc3", "srgb", GpuTextureFormat.Bc3RgbaUnormSrgb)]
    [InlineData("bc1", "srgb", GpuTextureFormat.Bc1RgbaUnormSrgb)]
    [InlineData("astc4x4", "srgb", GpuTextureFormat.Astc4x4UnormSrgb)]
    [InlineData("astc4x4", "linear", GpuTextureFormat.Astc4x4Unorm)]
    [InlineData("none", "srgb", GpuTextureFormat.Rgba8UnormSrgb)]
    public async Task ImageImporterCompressionSettingEncodesExpectedBlockFormat(
        string compression, string colorSpace, GpuTextureFormat expectedFormat)
    {
        var png = PngCodec.EncodeRgba8(16, 16, MakeSolidRgba(16, 16, 180, 90, 45, 255));
        var sidecar = Encoding.UTF8.GetBytes($$"""
            colorSpace = "{{colorSpace}}"
            compression = "{{compression}}"
            """);
        var source = new MemoryAssetSource("test", new Dictionary<string, byte[]>
        {
            ["tex.png"] = png,
            ["tex.png.import"] = sidecar,
        });

        var result = await ImportPipeline.ImportAssetAsync(
            ImageImporter.Definition,
            "tex.png",
            p => source.ReadAsync(p));

        var baked = BakedTextureCodec.Decode(result.Assets[""]);
        Assert.Equal(expectedFormat, baked.EffectiveFormat);
        Assert.Equal(256, baked.Width);
        Assert.Equal(9, baked.Levels.Count);
        var expectedMip0Bytes = expectedFormat.IsCompressed()
            ? BlockTextureCodec.EncodedByteLength(256, 256, expectedFormat)
            : 256 * 256 * 4;
        Assert.Equal(expectedMip0Bytes, baked.Levels[0].Length);
    }
}
