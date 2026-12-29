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

        // levelCount exceeding BitOperations.Log2(max(width, height)) + 1 (8x8 allows at most 4 levels, so 5 must fail closed).
        var valid8 = MakeCompressedMipChain(8, GpuTextureFormat.Rgba8Unorm, 10, 20, 30);
        var extraLevels = new byte[5][];
        for (var i = 0; i < 4; i++) extraLevels[i] = valid8[i];
        extraLevels[4] = valid8[3]; // duplicate 1x1 level
        var excessKtx = Ktx2Codec.Encode(8, 8, GpuTextureFormat.Rgba8Unorm, extraLevels);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(excessKtx));
    }

    [Fact]
    public void Ktx2CodecRejectsZlibMemoryBombsOverlappingIndexAndExcessUncompressedBeforeAllocating()
    {
        static byte[] BuildRawSingleLevelKtx2(uint width, uint height, uint vkFormat, uint supercomp, ulong byteOffset, ulong byteLength, ulong uncompressedLen, int payloadBytes)
        {
            var buf = new byte[80 + 24 + payloadBytes];
            ReadOnlySpan<byte> magic = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
            magic.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), vkFormat);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), width);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), height);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), 1u); // faceCount
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 1u); // levelCount
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), supercomp);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(80, 8), byteOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(88, 8), byteLength);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(96, 8), uncompressedLen);
            return buf;
        }

        // 1) 105-byte 16384x16384 RGBA8 ZLIB bomb (declares 1 GiB uncompressed in 1 byte): must reject with near-zero allocation.
        var bomb16k = BuildRawSingleLevelKtx2(16384, 16384, 37u, 3u, 104ul, 1ul, 16384ul * 16384ul * 4ul, payloadBytes: 1);
        Assert.Equal(105, bomb16k.Length);
        var allocBefore1 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(bomb16k));
        var allocDelta1 = GC.GetAllocatedBytesForCurrentThread() - allocBefore1;
        Assert.True(allocDelta1 < 1024 * 1024, $"Expected 16384x16384 ZLIB bomb rejection before allocation, allocated {allocDelta1} bytes.");

        // 2) 4096x4096 RGBA8 ZLIB (passes pixel & byte caps, fails RFC 1951 compression-ratio lower bound before allocating 64 MiB).
        var bomb4k = BuildRawSingleLevelKtx2(4096, 4096, 37u, 3u, 104ul, 1ul, 4096ul * 4096ul * 4ul, payloadBytes: 1);
        var allocBefore2 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(bomb4k));
        var allocDelta2 = GC.GetAllocatedBytesForCurrentThread() - allocBefore2;
        Assert.True(allocDelta2 < 1024 * 1024, $"Expected 4096x4096 ZLIB ratio bomb rejection before allocation, allocated {allocDelta2} bytes.");

        // 3) 16384x8192 RGBA8 with 2 mips exceeds total uncompressed byte cap (512 MiB + 128 MiB = 640 MiB > 512 MiB).
        var twoMip = new byte[80 + 48 + 550_000];
        ReadOnlySpan<byte> magic2 = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
        magic2.CopyTo(twoMip);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(12, 4), 37u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(16, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(20, 4), 16384u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(24, 4), 8192u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(36, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(40, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(twoMip.AsSpan(44, 4), 3u);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(80, 8), 128ul);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(88, 8), 530_000ul);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(96, 8), 16384ul * 8192ul * 4ul);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(104, 8), 128ul);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(112, 8), 140_000ul);
        BinaryPrimitives.WriteUInt64LittleEndian(twoMip.AsSpan(120, 8), 8192ul * 4096ul * 4ul);
        var allocBefore3 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(twoMip));
        var allocDelta3 = GC.GetAllocatedBytesForCurrentThread() - allocBefore3;
        Assert.True(allocDelta3 < 1024 * 1024, $"Expected total uncompressed byte cap rejection before allocation, allocated {allocDelta3} bytes.");

        // 4) byteOffset overlapping header/level index must fail closed.
        var overlap = BuildRawSingleLevelKtx2(2, 2, 37u, 0u, 0ul, 16ul, 16ul, payloadBytes: 16);
        Assert.Throws<InvalidDataException>(() => Ktx2Codec.Decode(overlap));
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, TextureColorSpace.Linear, true)]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb, TextureColorSpace.Srgb, true)]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb, TextureColorSpace.Srgb, false)]
    [InlineData(GpuTextureFormat.Rgba8UnormSrgb, TextureColorSpace.Srgb, false)]
    public async Task Ktx2ImporterPassesACompleteMipChainOnUnchanged(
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
        Assert.Equal(4, Ktx2Importer.Definition.Version);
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
    public async Task Ktx2ImporterCompletesTheMipChainOfATextureThatLacksIt()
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
        Assert.Equal((32, 32, 6), (baked.Width, baked.Height, baked.Levels.Count));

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
        Assert.Equal((16, 5), (baked.Width, baked.Levels.Count));
        var expectedMip0Bytes = expectedFormat.IsCompressed()
            ? BlockTextureCodec.EncodedByteLength(16, 16, expectedFormat)
            : 16 * 16 * 4;
        Assert.Equal(expectedMip0Bytes, baked.Levels[0].Length);
    }

    private sealed class StubGpuDevice : IGpuDevice, IGpuQueue
    {
        private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new();
        public string Label { get; set; } = string.Empty;
        public IReadOnlySet<string> Features { get; } = new HashSet<string>();
        public GpuLimits Limits { get; } = new();
        public GpuAdapterInfo AdapterInfo { get; } = new();
        public IGpuQueue Queue => this;
        public Task<GpuDeviceLostInfo> Lost => _lost.Task;
        public event Action<GpuError>? UncapturedError { add { } remove { } }
        public double TimestampPeriod => 1.0;
        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) { }
        public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }
        public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size) { }
        public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new StubTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => new StubSampler();
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => new StubBindGroupLayout();
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => new StubCommandEncoder();
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => throw new NotSupportedException();
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => throw new NotSupportedException();
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => throw new NotSupportedException();
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => throw new NotSupportedException();
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => throw new NotSupportedException();
        public void PushErrorScope(GpuErrorFilter filter) { }
        public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);
        public void Destroy() { }
        public void Dispose() { }

        private sealed class StubTexture(GpuTextureDescriptor d) : IGpuTexture, IGpuTextureView
        {
            public string Label { get => d.Label ?? string.Empty; set { } }
            public uint Width => d.Size.Width;
            public uint Height => d.Size.Height;
            public uint DepthOrArrayLayers => d.Size.DepthOrArrayLayers;
            public uint MipLevelCount => d.MipLevelCount;
            public uint SampleCount => d.SampleCount;
            public GpuTextureDimension Dimension => d.Dimension;
            public GpuTextureFormat Format => d.Format;
            public GpuTextureUsage Usage => d.Usage;
            public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => this;
            public void Destroy() { }
            public void Dispose() { }
        }

        private sealed class StubCommandEncoder : IGpuCommandEncoder, IGpuCommandBuffer
        {
            public string Label { get; set; } = string.Empty;
            public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => throw new NotSupportedException();
            public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => throw new NotSupportedException();
            public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) => throw new NotSupportedException();
            public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) => throw new NotSupportedException();
            public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) => throw new NotSupportedException();
            public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) { }
            public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) => throw new NotSupportedException();
            public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) => throw new NotSupportedException();
            public void PushDebugGroup(string groupLabel) { }
            public void PopDebugGroup() { }
            public void InsertDebugMarker(string markerLabel) { }
            public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => this;
            public void Dispose() { }
        }

        private sealed class StubSampler : IGpuSampler
        {
            public string Label { get; set; } = string.Empty;
            public void Dispose() { }
        }

        private sealed class StubBindGroupLayout : IGpuBindGroupLayout
        {
            public string Label { get; set; } = string.Empty;
            public void Dispose() { }
        }
    }

    [Theory]
    [InlineData(GpuTextureFormat.Bc5RgUnorm)]
    [InlineData(GpuTextureFormat.Rgba8Unorm)]
    [InlineData(GpuTextureFormat.Undefined)]
    public async Task NonSquareLinearDefaultsToWrapAndUploadsToTexturePages_AndRejectsExplicitLinearAtlas(GpuTextureFormat format)
    {
        var rgba = MakeSolidRgba(512, 256, 128, 128, 255, 255);
        var mip0 = format.IsCompressed() ? BlockTextureCodec.Encode(rgba, 512, 256, format) : rgba;
        var png = format == GpuTextureFormat.Undefined;
        var path = png ? "normal.png" : "normal.ktx2";
        var importer = png ? ImageImporter.Definition : Ktx2Importer.Definition;
        var source = new MemoryAssetSource("test");
        source.SetBytes(path, png ? PngCodec.EncodeRgba8(512, 256, rgba) : Ktx2Codec.Encode(512, 256, format, [mip0], zlibCompress: true));
        var settings = png ? "colorSpace = \"linear\"\n" : "";
        if (png) source.SetText(path + ".import", settings);
        var result = await ImportPipeline.ImportAssetAsync(importer, path, p => source.ReadAsync(p));
        var baked = BakedTextureCodec.Decode(result.Assets[""]);

        Assert.Equal(TextureColorSpace.Linear, baked.ColorSpace);
        Assert.Equal(TextureUsage.Wrap, baked.Usage);
        Assert.Equal((512, 256), (baked.Width, baked.Height));
        Assert.Equal((1, 9), (baked.FirstLevel, baked.Levels.Count));

        using var device = new StubGpuDevice();
        using var session = GpuSession.CreateBorrowed(device);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 4, 1), bindGroup: 1);
        var entry = pages.AddStreamed(baked, id => Task.FromResult(result.Chunks![id]));
        Assert.NotNull(entry.Pages);

        source.SetText(path + ".import", settings + "usage = \"atlas\"\n");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportPipeline.ImportAssetAsync(importer, path, p => source.ReadAsync(p)));
        Assert.Contains("atlas", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
