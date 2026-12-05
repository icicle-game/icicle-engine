using System.Buffers.Binary;
using System.Text;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class BakedCodecSecurityTests
{
    private static byte[] FrameJsonPayload(string json, byte[]? body = null)
    {
        var hdr = Encoding.UTF8.GetBytes(json);
        var start = (4 + hdr.Length + 3) & ~3;
        var bodyLen = body?.Length ?? 0;
        var output = new byte[start + bodyLen];
        BinaryPrimitives.WriteUInt32LittleEndian(output, (uint)hdr.Length);
        hdr.CopyTo(output.AsSpan(4));
        body?.CopyTo(output.AsSpan(start));
        return output;
    }

    private static ShaderSource LinkSingle(string wesl)
    {
        var lib = new ShaderLibrary("app", new Dictionary<string, string> { ["./main.wesl"] = wesl });
        return WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = [lib],
            Root = "app::main",
            Tier = CapabilityTier.T1,
            Features = ["app_flag"],
        });
    }

    [Fact]
    public void BakedMeshCodecRejectsStreamLengthExceedingRemainingBytesBeforeAlloc()
    {
        var truncated = FrameJsonPayload("""{"positions":{"$stream":"Float32Array","length":1024}}""", new byte[16]);
        Assert.Throws<InvalidDataException>(() => BakedMeshCodec.Decode(truncated));
        Assert.Throws<InvalidDataException>(() => BakedMeshCodec.DecodePage(truncated));

        var overflowing = FrameJsonPayload("""{"positions":{"$stream":"Float32Array","length":600000000}}""", new byte[16]);
        Assert.Throws<InvalidDataException>(() => BakedMeshCodec.Decode(overflowing));
    }

    [Fact]
    public void BakedMeshCodecRejectsNegativeLengthInSkipValue()
    {
        var payload = FrameJsonPayload(
            """{"unknown":{"$stream":"Uint8Array","length":-16},"positions":{"$stream":"Float32Array","length":0}}""",
            new byte[16]);
        var ex1 = Assert.Throws<InvalidDataException>(() => BakedMeshCodec.Decode(payload));
        Assert.Contains("Negative", ex1.Message, StringComparison.OrdinalIgnoreCase);
        var ex2 = Assert.Throws<InvalidDataException>(() => BakedMeshCodec.DecodePage(payload));
        Assert.Contains("Negative", ex2.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(4, 4, 0)]
    [InlineData(4, 4, -1)]
    [InlineData(4, 4, 4)]      // exceeds 1 + floor(log2(4)) = 3
    [InlineData(65536, 1, 17)] // exceeds max 16 levels
    [InlineData(4, 4, 100000)] // huge levelCount
    [InlineData(65536, 65536, 1)] // int32 mip byte overflow (65536*65536*4 == 0 in unchecked int32)
    [InlineData(0, 4, 1)]
    public void BakedTextureCodecRejectsInvalidDimensionsLevelCountAndMipOverflow(int width, int height, int levelCount)
    {
        var sampler = SamplerKindExtensions.All[0].ToWireName();
        var json = $$"""
            {
              "colorSpace": "srgb",
              "usage": "wrap",
              "sampler": "{{sampler}}",
              "sourceSize": [{{width}}, {{height}}],
              "pixelsPerUnit": 100,
              "anchor": [0.5, 0.5],
              "width": {{width}},
              "height": {{height}},
              "levelCount": {{levelCount}}
            }
            """;
        var payload = FrameJsonPayload(json, new byte[64]);
        Assert.Throws<InvalidDataException>(() => BakedTextureCodec.Decode(payload));
    }

    [Fact]
    public void WeslRejectsDeeplyNestedBlocksExpressionsIfAttributesAndPtrTypes()
    {
        const int depth = 160;

        var deepBlocks = "@compute @workgroup_size(1) fn main() " + new string('{', depth) + new string('}', depth);
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepBlocks));

        var deepIfParens = "@if(" + new string('(', depth) + "app_flag" + new string(')', depth) + ")\n@compute @workgroup_size(1) fn main() {}";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepIfParens));

        var deepIfNot = "@if(" + new string('!', depth) + "app_flag)\n@compute @workgroup_size(1) fn main() {}";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepIfNot));

        var stackedIf = string.Concat(Enumerable.Repeat("@if(app_flag) ", depth)) + "@compute @workgroup_size(1) fn main() {}";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(stackedIf));

        var deepPtr = "@compute @workgroup_size(1) fn main() { var x: " +
            string.Concat(Enumerable.Repeat("ptr<function, ", depth)) + "f32" + new string('>', depth) + "; }";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepPtr));

        var deepImport = "import " + string.Join("::", Enumerable.Repeat("a", depth)) + ";\n@compute @workgroup_size(1) fn main() {}";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepImport));

        var deepExpr = "@compute @workgroup_size(1) fn main() { let x = " + new string('(', depth) + "1" + new string(')', depth) + "; }";
        Assert.Throws<InvalidOperationException>(() => LinkSingle(deepExpr));
    }

    [Fact]
    public void LightmapBakerGuardsHugeBoundsProbeCountMultiplicationOverflow()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var input = new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance
                {
                    Id = 1,
                    Mesh = box,
                    World = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
                },
            ],
            // 500 / 0.25 + 1 = 2001 probes per axis; 2001^3 = 8_012_006_001 wraps negative in unchecked int32.
            ImportanceVolumes = [new LightmapImportanceRegion([-250f, -250f, -250f, 250f, 250f, 250f], 1f, 0.25f)],
            Settings = new LightmapBakeSettings
            {
                AtlasSize = 32,
                TexelsPerUnit = 1f,
                Samples = 8,
                Bounces = 1,
                ProbeSpacing = 0.25f,
            },
        };

        var result = LightmapBaker.Bake(input);
        Assert.NotNull(result.Probes);
        Assert.InRange(result.Stats.ProbeCount, 8, LightmapBaker.MaxProbes);
    }

    [Fact]
    public void LightmapBakerGuardsClusterTriangleCountOverflow()
    {
        var badMesh = new MeshData
        {
            Positions = [0, 0, 0, 1, 0, 0, 0, 1, 0],
            Normals = [0, 0, 1, 0, 0, 1, 0, 0, 1],
            Attributes = [0, 0, 0],
            Bounds = [0, 0, 0, 1, 1, 0],
            Sections = [new MeshSection(0, 2)],
            // 0x2AAA_AAAB * 2 = 0x5555_5556; times 3 wraps to 2 in unchecked int32.
            Clusters = [0, 0, 3, 0x2AAA_AAABu, 0, 0, 3, 0x2AAA_AAABu],
            ClusterBounds = [0, 0, 0, 1, 0, 0, 0, 1],
            ClusterVertices = [0, 1, 2],
            ClusterTriangles = [0, 1, 2],
        };
        var input = new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance
                {
                    Id = 1,
                    Mesh = badMesh,
                    World = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
                },
            ],
            Settings = new LightmapBakeSettings { AtlasSize = 32, Samples = 8, Bounces = 1 },
        };

        Assert.Throws<OverflowException>(() => LightmapBaker.Bake(input));
    }
}
