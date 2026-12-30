using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Tests;
using Icicle.Vrm;

namespace Icicle.Importers.Tests;

public sealed class GltfImporterTests
{
    private static byte[] FloatsToBytes(params float[] values)
    {
        byte[] bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        return bytes;
    }

    private static byte[] U16ToBytes(params ushort[] values)
    {
        byte[] bytes = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), values[i]);
        return bytes;
    }

    private static Task<ImportResult> ImportGlbAsync(
        byte[] glb,
        string path = "model.glb",
        string? importToml = null,
        IReadOnlyList<MaterialMapperDefinition>? mappers = null)
    {
        var files = new Dictionary<string, byte[]> { [path] = glb };
        if (importToml is not null)
            files[path + ".import"] = Encoding.UTF8.GetBytes(importToml);
        var source = new MemoryAssetSource("test", files);
        return ImportPipeline.ImportAssetAsync(
            GltfImporter.Definition,
            path,
            p => source.ReadAsync(p),
            mappers ?? MaterialMappers.All);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task UnweldedGridStillGetsCoarserClusterLods(bool indexed, bool withNormal, bool bumpy)
    {
        // Every triangle of a 32x32 grid (flat or bumpy) has its own three corners; the indexed variant points at them in order.
        const int n = 32;
        var pos = new List<float>();
        var norm = new List<float>();
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                float Z(int a, int b) => bumpy ? MathF.Sin(a * 0.3f) * MathF.Cos(b * 0.3f) : 0f;
                float[] q = [x, y, Z(x, y), x + 1, y, Z(x + 1, y), x + 1, y + 1, Z(x + 1, y + 1), x, y, Z(x, y), x + 1, y + 1, Z(x + 1, y + 1), x, y + 1, Z(x, y + 1)];
                pos.AddRange(q);
                for (int k = 0; k < 6; k++) norm.AddRange([0f, 0f, 1f]);
            }
        }
        int count = pos.Count / 3;
        byte[] posBytes = FloatsToBytes([.. pos]);
        byte[] normBytes = FloatsToBytes([.. norm]);
        byte[] idxBytes = new byte[count * 4];
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(idxBytes.AsSpan(i * 4), (uint)i);
        byte[] bin = TestBytes.ConcatBytes(posBytes, normBytes, idxBytes);
        string attributes = withNormal ? """{ "POSITION": 0, "NORMAL": 1 }""" : """{ "POSITION": 0 }""";
        string indices = indexed ? ", \"indices\": 2" : "";
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{posBytes.Length}} },
            { "buffer": 0, "byteOffset": {{posBytes.Length}}, "byteLength": {{normBytes.Length}} },
            { "buffer": 0, "byteOffset": {{posBytes.Length + normBytes.Length}}, "byteLength": {{idxBytes.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": {{count}}, "type": "VEC3", "min": [0, 0, -1], "max": [{{n}}, {{n}}, 1] },
            { "bufferView": 1, "componentType": 5126, "count": {{count}}, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5125, "count": {{count}}, "type": "SCALAR" }
          ],
          "meshes": [{ "name": "Grid", "primitives": [{ "attributes": {{attributes}}{{indices}} }] }]
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n");

        BakedMesh grid = BakedMeshCodec.Decode(res.Assets["mesh/Grid"]);
        if (bumpy)
        {
            var resident = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\nstreaming = false\n");
            BakedMesh whole = BakedMeshCodec.Decode(resident.Assets["mesh/Grid"]);
            Assert.Null(whole.Streaming);
            int leaves = whole.BakedSections[0].LeafClusterCount!.Value;
            Assert.Equal(2*n*n, Enumerable.Range(0, leaves).Sum(c => (int)whole.Clusters[c*4+3]));
        }
        var section = grid.BakedSections[0];
        Assert.True(section.ClusterCount > section.LeafClusterCount, $"{section.ClusterCount} clusters, {section.LeafClusterCount} leaves");
    }

    [Fact]
    public async Task RejectsNodeChainWhoseSceneIdsWouldExhaustMemory()
    {
        // 1024 nested nodes named with 256 chars each: their path ids would total about 134 million chars.
        const int depth = 1024;
        string name = new('a', 256);
        var nodes = Enumerable.Range(0, depth).Select(i => i < depth - 1
            ? $"{{ \"name\": \"{name}\", \"children\": [{i + 1}] }}"
            : $"{{ \"name\": \"{name}\" }}");
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "nodes": [{{string.Join(", ", nodes)}}],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportGlbAsync(GltfDocumentTests.BuildGlb(json)));
        Assert.Contains("Scene ids", error.Message);
    }

    [Fact]
    public void ImportsNodeChainAtMaxDepthOnSmallStack()
    {
        const int depth = 1024;
        // Each node turns by 90/depth degrees about Z, so the head's model rotation is 90 degrees about Z.
        double half = Math.PI / 4 / depth;
        string rotation = FormattableString.Invariant($"[0, 0, {Math.Sin(half):R}, {Math.Cos(half):R}]");
        var nodes = Enumerable.Range(0, depth).Select(i => i < depth - 1
            ? $"{{ \"name\": \"a\", \"rotation\": {rotation}, \"children\": [{i + 1}] }}"
            : $"{{ \"name\": \"a\", \"rotation\": {rotation}, \"mesh\": 0 }}");
        byte[] bin = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{bin.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "meshes": [{ "name": "Tip", "primitives": [{ "attributes": { "POSITION": 0 } }] }],
          "nodes": [{{string.Join(", ", nodes)}}],
          "scenes": [{ "nodes": [0] }],
          "scene": 0,
          "extensions": { "VRM": { "specVersion": "0.0", "humanoid": { "humanBones": [{ "bone": "head", "node": {{depth - 1}} }] } } }
        }
        """;
        byte[] glb = GltfDocumentTests.BuildGlb(json, bin);

        ImportResult? res = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { res = ImportGlbAsync(glb, path: "deep.vrm", importToml: "sdfResolution = 0\n").GetAwaiter().GetResult(); }
            catch (Exception e) { error = e; }
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(error);
        string scene = Encoding.UTF8.GetString(res!.Assets["scene"]);
        Assert.Contains($"\"{string.Join('/', Enumerable.Repeat("a", depth))}\"", scene, StringComparison.Ordinal);
        var head = JsonNode.Parse(res.Assets["vrm"])!["lookAtRest"]!["head"]!.AsArray();
        Assert.Equal(0.0, head[0]!.GetValue<double>(), 3);
        Assert.Equal(0.0, head[1]!.GetValue<double>(), 3);
        Assert.Equal(Math.Sqrt(0.5), head[2]!.GetValue<double>(), 3);
        Assert.Equal(Math.Sqrt(0.5), head[3]!.GetValue<double>(), 3);
    }

    [Fact]
    public async Task SuffixesDuplicateAndMissingMaterialNamesAvoidingTakenNames()
    {
        string json = """
        {
          "asset": { "version": "2.0" },
          "materials": [{ "name": "M" }, { "name": "M" }, { "name": "M.1" }, { "name": "M" }, {}, { "name": "4" }]
        }
        """;
        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json));
        Assert.Equal(
            ["material/M", "material/M.2", "material/M.1", "material/M.3", "material/4_", "material/4"],
            res.Assets.Keys.Where(static k => k.StartsWith("material/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NamesManyDuplicateMaterialsInLinearTime()
    {
        const int count = 50_000;
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "materials": [{{string.Join(", ", Enumerable.Repeat("{ \"name\": \"M\" }", count))}}]
        }
        """;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json));
        clock.Stop();
        Assert.True(res.Assets.ContainsKey("material/M"));
        Assert.True(res.Assets.ContainsKey($"material/M.{count - 1}"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Naming {count} duplicates took {clock.Elapsed}.");
    }

    [Fact]
    public async Task RejectsNonFiniteVertexPositionWithMeshPrimitiveAndVertexInfo()
    {
        byte[] bin = FloatsToBytes(0f, 0f, 0f, float.NaN, 1f, 0f, 0f, 1f, 0f);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{bin.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "meshes": [{ "name": "Broken", "primitives": [{ "attributes": { "POSITION": 0 } }] }]
        }
        """;
        byte[] glb = GltfDocumentTests.BuildGlb(json, bin);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ImportGlbAsync(glb));
        Assert.Contains("mesh/Broken", ex.Message, StringComparison.Ordinal);
        Assert.Contains("primitive 0", ex.Message, StringComparison.Ordinal);
        Assert.Contains("vertex 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsOutOfRangeIndexWithMeshPrimitiveAndIndexInfo()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        byte[] idx = U16ToBytes(0, 1, 9);
        byte[] bin = TestBytes.ConcatBytes(pos, idx);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} },
            { "buffer": 0, "byteOffset": {{pos.Length}}, "byteLength": {{idx.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ],
          "meshes": [{ "name": "BadIdx", "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1 }] }]
        }
        """;
        byte[] glb = GltfDocumentTests.BuildGlb(json, bin);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ImportGlbAsync(glb));
        Assert.Contains("mesh/BadIdx", ex.Message, StringComparison.Ordinal);
        Assert.Contains("primitive 0", ex.Message, StringComparison.Ordinal);
        Assert.Contains("9", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportsSparseAccessorAndUnlitMaterial()
    {
        // Sparse VEC3 base-zero accessor of 3 vertices with vertices 1 and 2 set.
        byte[] spIdx = U16ToBytes(1, 2);
        byte[] spVal = FloatsToBytes(2f, 0f, 0f, 0f, 3f, 0f);
        byte[] bin = TestBytes.ConcatBytes(spIdx, spVal);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{spIdx.Length}} },
            { "buffer": 0, "byteOffset": {{spIdx.Length}}, "byteLength": {{spVal.Length}} }
          ],
          "accessors": [{
            "componentType": 5126,
            "count": 3,
            "type": "VEC3",
            "sparse": {
              "count": 2,
              "indices": { "bufferView": 0, "componentType": 5123 },
              "values": { "bufferView": 1 }
            }
          }],
          "materials": [{
            "name": "Flat",
            "pbrMetallicRoughness": { "baseColorFactor": [0.1, 0.8, 0.2, 1.0] },
            "extensions": { "KHR_materials_unlit": {} }
          }],
          "meshes": [{ "name": "Tri", "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }],
          "nodes": [{ "name": "Root", "mesh": 0 }],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n");

        // Scene comes first when renderers exist.
        Assert.Equal("scene", res.Assets.Keys.First());
        BakedMesh mesh = BakedMeshCodec.Decode(res.Assets["mesh/Tri"]);
        Assert.Equal([0f, 0f, 0f, 2f, 3f, 0f], mesh.Bounds);
        Assert.Equal("icicle.material:model.glb#material/Flat", mesh.BakedSections[0].Material);

        var matJson = JsonNode.Parse(Encoding.UTF8.GetString(res.Assets["material/Flat"]))!.AsObject();
        Assert.Equal("icicle.unlit@2", matJson["shadingModel"]!.GetValue<string>());
        MaterialData mat = MaterialCodec.Read(matJson, [BuiltInShadingModels.Unlit]);
        Assert.Equal("icicle.unlit", mat.ShadingModel);
    }

    [Fact]
    public async Task ImportsNormalMappedMeshWithEmbeddedPngAndSharedColorSpaceSplit()
    {
        byte[] png = PngCodec.EncodeRgba8(4, 4, Enumerable.Repeat((byte)128, 4 * 4 * 4).ToArray());
        int pngPad = (4 - (png.Length & 3)) & 3;
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        byte[] norm = FloatsToBytes(0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f);
        byte[] uv = FloatsToBytes(0f, 0f, 1f, 0f, 0f, 1f);
        byte[] bin = TestBytes.ConcatBytes(pos, norm, uv, png, new byte[pngPad]);

        int normOff = pos.Length;
        int uvOff = normOff + norm.Length;
        int pngOff = uvOff + uv.Length;
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} },
            { "buffer": 0, "byteOffset": {{normOff}}, "byteLength": {{norm.Length}} },
            { "buffer": 0, "byteOffset": {{uvOff}}, "byteLength": {{uv.Length}} },
            { "buffer": 0, "byteOffset": {{pngOff}}, "byteLength": {{png.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC2" }
          ],
          "images": [{ "bufferView": 3, "mimeType": "image/png" }],
          "samplers": [{ "magFilter": 9728, "wrapS": 33071, "wrapT": 33071 }],
          "textures": [{ "source": 0, "sampler": 0 }],
          "materials": [{
            "name": "Dual",
            "pbrMetallicRoughness": {
              "baseColorTexture": { "index": 0, "extensions": { "KHR_texture_transform": { "scale": [2, 2] } } }
            },
            "normalTexture": { "index": 0 }
          }],
          "meshes": [{ "name": "Card", "primitives": [{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "material": 0 }] }]
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n");
        Assert.Contains(res.Warnings, w => w.Contains("KHR_texture_transform", StringComparison.Ordinal));
        Assert.True(res.Assets.ContainsKey("texture/0"));
        Assert.True(res.Assets.ContainsKey("texture/0/linear"));

        BakedTexture srgbTex = BakedTextureCodec.Decode(res.Assets["texture/0"]);
        BakedTexture linTex = BakedTextureCodec.Decode(res.Assets["texture/0/linear"]);
        Assert.Equal(TextureColorSpace.Srgb, srgbTex.ColorSpace);
        Assert.Equal(TextureColorSpace.Linear, linTex.ColorSpace);
        Assert.Equal(SamplerKind.NearestClamp, srgbTex.Sampler);

        BakedMesh mesh = BakedMeshCodec.Decode(res.Assets["mesh/Card"]);
        // Generated unit tangents stored at normals[v*7 + 3..6].
        float tx = mesh.Normals[3], ty = mesh.Normals[4], tz = mesh.Normals[5], tw = mesh.Normals[6];
        Assert.InRange(MathF.Sqrt(tx * tx + ty * ty + tz * tz), 0.999f, 1.001f);
        Assert.Equal(1f, MathF.Abs(tw), 4);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("""KHR_materials_anisotropy": { "anisotropyStrength": 0.5 }""", true)]
    [InlineData("""KHR_materials_clearcoat": { "clearcoatNormalTexture": { "index": 0 } }""", true)]
    [InlineData("""KHR_materials_clearcoat": { "clearcoatFactor": 1 }""", false)]
    public async Task OnlyMeshesWhoseMaterialReadsTangentsGetThem(string extension, bool tangents)
    {
        byte[] bin = TestBytes.ConcatBytes(
            FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f), FloatsToBytes(0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f), FloatsToBytes(0f, 0f, 1f, 0f, 0f, 1f));
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 36 }, { "buffer": 0, "byteOffset": 36, "byteLength": 36 }, { "buffer": 0, "byteOffset": 72, "byteLength": 24 }],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC2" }
          ],
          "materials": [{ "name": "Hull", "extensions": { {{(extension.Length == 0 ? "" : "\"" + extension)}} } }],
          "meshes": [{ "name": "Card", "primitives": [{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "material": 0 }] }]
        }
        """;
        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n");
        var normals = BakedMeshCodec.Decode(res.Assets["mesh/Card"]).Normals;
        Assert.Equal(tangents ? 1f : 0f, new System.Numerics.Vector3(normals[3], normals[4], normals[5]).Length(), 3);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AModelWithoutASecondUvSetGetsOneOnRequestThatGivesEachSideItsOwnPlaceInALightmap(bool authored, bool asked)
    {
        // A triangle that looks up beside one that looks to the front.
        float[] own = [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f, 0.9f, 1f, 0f, 0.5f];
        byte[] bin = TestBytes.ConcatBytes(
            FloatsToBytes(0f, 1f, 1f, 1f, 1f, 1f, 0f, 1f, 0f, 0f, 0f, 1f, 1f, 0f, 1f, 0f, 1f, 1f),
            FloatsToBytes(0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f),
            FloatsToBytes(own));
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 72 }, { "buffer": 0, "byteOffset": 72, "byteLength": 72 }, { "buffer": 0, "byteOffset": 144, "byteLength": 48 }],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 6, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 1] },
            { "bufferView": 1, "componentType": 5126, "count": 6, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5126, "count": 6, "type": "VEC2" }
          ],
          "meshes": [{ "name": "Step", "primitives": [{ "attributes": { "POSITION": 0, "NORMAL": 1{{(authored ? ", \"TEXCOORD_1\": 2" : "")}} } }] }]
        }
        """;
        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n" + (asked ? "lightmapUvs = true\n" : ""));
        BakedMesh mesh = BakedMeshCodec.Decode(res.Assets["mesh/Step"]);
        Assert.Equal(asked, mesh.Uv1 is not null);
        if (!asked) return;
        var places = Enumerable.Range(0, 6).Select(v => (Up: mesh.Normals[v * (mesh.Normals.Length / 6) + 1] > 0.5f, U: mesh.Uv1![v * 2], V: mesh.Uv1[v * 2 + 1])).ToArray();
        if (authored)
        {
            Assert.Equal(own.Chunk(2).Select(static uv => (uv[0], uv[1])).Order(), places.Select(static p => (p.U, p.V)).Order());
            return;
        }
        foreach (var side in places.GroupBy(static p => p.Up))
        {
            var at = side.ToArray();
            var area = MathF.Abs((at[1].U - at[0].U) * (at[2].V - at[0].V) - (at[2].U - at[0].U) * (at[1].V - at[0].V)) / 2f;
            Assert.True(area > 0.05f, $"One side covers {area} of the lightmap.");
        }
        Assert.All(places, static p => Assert.True(p.U is >= 0f and <= 1f && p.V is >= 0f and <= 1f));
        var (up, front) = (places.Where(static p => p.Up).ToArray(), places.Where(static p => !p.Up).ToArray());
        Assert.True(
            up.Max(static p => p.U) < front.Min(static p => p.U) || front.Max(static p => p.U) < up.Min(static p => p.U)
            || up.Max(static p => p.V) < front.Min(static p => p.V) || front.Max(static p => p.V) < up.Min(static p => p.V),
            "The two sides lie on top of each other.");
    }

    [Fact]
    public async Task ImportsSyntheticVrm1WithMToonExpressionsLookAtSpringBoneMorphsAndSkin()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        byte[] norm = FloatsToBytes(0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f);
        byte[] morphDelta = FloatsToBytes(0f, 0.2f, 0f, 0f, 0f, 0f, 0f, 0.1f, 0f);
        byte[] joints0 = U16ToBytes(0, 1, 0, 0,  0, 1, 0, 0,  0, 1, 0, 0);
        byte[] weights0 = FloatsToBytes(0.4f, 0.3f, 0f, 0f,  1f, 0f, 0f, 0f,  0.5f, 0.5f, 0f, 0f);
        byte[] joints1 = U16ToBytes(0, 1, 0, 0,  0, 0, 0, 0,  0, 0, 0, 0);
        byte[] weights1 = FloatsToBytes(0.2f, 0.1f, 0.05f, 0f,  0f, 0f, 0f, 0f,  0f, 0f, 0f, 0f);
        byte[] times = FloatsToBytes(0f, 1f);
        byte[] morphAnim = FloatsToBytes(0f, 1f);
        byte[] bin = TestBytes.ConcatBytes(pos, norm, morphDelta, joints0, weights0, joints1, weights1, times, morphAnim);

        int o = 0;
        int oPos = o; o += pos.Length;
        int oNorm = o; o += norm.Length;
        int oMorph = o; o += morphDelta.Length;
        int oJ0 = o; o += joints0.Length;
        int oW0 = o; o += weights0.Length;
        int oJ1 = o; o += joints1.Length;
        int oW1 = o; o += weights1.Length;
        int oTime = o; o += times.Length;
        int oMAnim = o;

        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": {{oPos}}, "byteLength": {{pos.Length}} },
            { "buffer": 0, "byteOffset": {{oNorm}}, "byteLength": {{norm.Length}} },
            { "buffer": 0, "byteOffset": {{oMorph}}, "byteLength": {{morphDelta.Length}} },
            { "buffer": 0, "byteOffset": {{oJ0}}, "byteLength": {{joints0.Length}} },
            { "buffer": 0, "byteOffset": {{oW0}}, "byteLength": {{weights0.Length}} },
            { "buffer": 0, "byteOffset": {{oJ1}}, "byteLength": {{joints1.Length}} },
            { "buffer": 0, "byteOffset": {{oW1}}, "byteLength": {{weights1.Length}} },
            { "buffer": 0, "byteOffset": {{oTime}}, "byteLength": {{times.Length}} },
            { "buffer": 0, "byteOffset": {{oMAnim}}, "byteLength": {{morphAnim.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 3, "componentType": 5123, "count": 3, "type": "VEC4" },
            { "bufferView": 4, "componentType": 5126, "count": 3, "type": "VEC4" },
            { "bufferView": 5, "componentType": 5123, "count": 3, "type": "VEC4" },
            { "bufferView": 6, "componentType": 5126, "count": 3, "type": "VEC4" },
            { "bufferView": 7, "componentType": 5126, "count": 2, "type": "SCALAR" },
            { "bufferView": 8, "componentType": 5126, "count": 2, "type": "SCALAR" }
          ],
          "materials": [{
            "name": "ToonSkin",
            "pbrMetallicRoughness": { "baseColorFactor": [1, 0.9, 0.85, 1] },
            "extensions": {
              "KHR_materials_unlit": {},
              "VRMC_materials_mtoon": {
                "specVersion": "1.0",
                "shadeColorFactor": [0.5, 0.4, 0.45],
                "shadingToonyFactor": 0.9,
                "outlineWidthMode": "worldCoordinates",
                "outlineWidthFactor": 0.003
              }
            }
          }],
          "meshes": [{
            "name": "Face",
            "weights": [0.25],
            "extras": { "targetNames": ["Blink"] },
            "primitives": [{
              "attributes": {
                "POSITION": 0, "NORMAL": 1,
                "JOINTS_0": 3, "WEIGHTS_0": 4,
                "JOINTS_1": 5, "WEIGHTS_1": 6
              },
              "targets": [{ "POSITION": 2 }],
              "material": 0
            }]
          }],
          "skins": [{ "joints": [0, 1] }],
          "nodes": [
            { "name": "Hips", "children": [1] },
            { "name": "Head", "children": [2, 3], "rotation": [0, 0, 0, 1] },
            { "name": "LeftEye", "rotation": [0, 0, 0, 1] },
            { "name": "Hair0", "children": [4] },
            { "name": "Hair1" },
            { "name": "FaceMesh", "mesh": 0, "skin": 0 }
          ],
          "scenes": [{ "nodes": [0, 5] }],
          "scene": 0,
          "animations": [{
            "name": "BlinkAnim",
            "samplers": [{ "input": 7, "output": 8, "interpolation": "LINEAR" }],
            "channels": [{ "sampler": 0, "target": { "node": 5, "path": "weights" } }]
          }],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "humanoid": { "humanBones": { "hips": { "node": 0 }, "head": { "node": 1 }, "leftEye": { "node": 2 } } },
              "expressions": {
                "preset": { "blink": { "morphTargetBinds": [{ "node": 5, "index": 0, "weight": 0.9 }] } }
              },
              "lookAt": { "type": "bone", "offsetFromHeadBone": [0, 0.05, 0] }
            },
            "VRMC_springBone": {
              "specVersion": "1.0",
              "colliders": [{ "node": 1, "shape": { "sphere": { "offset": [0, 0, 0], "radius": 0.1 } } }],
              "colliderGroups": [{ "colliders": [0] }],
              "springs": [{ "joints": [{ "node": 3, "stiffness": 1.0 }, { "node": 4 }], "colliderGroups": [0] }]
            }
          }
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), path: "hero.vrm", importToml: "sdfResolution = 0\n");

        // >4 influences on vertex 0 must emit warning and still sum to 65535.
        Assert.Contains(res.Warnings, w => w.Contains("more than 4 joint influences", StringComparison.Ordinal));

        // Vendor extension VRMC_materials_mtoon beats KHR_materials_unlit fallback.
        var matJson = JsonNode.Parse(Encoding.UTF8.GetString(res.Assets["material/ToonSkin"]))!.AsObject();
        Assert.Equal("icicle.toon@2", matJson["shadingModel"]!.GetValue<string>());
        MaterialCodec.Read(matJson, [BuiltInShadingModels.Toon]);

        // VRM defaults outlineNormals = true; skinned mesh has weights summing to 65535 and sparse morph CSR.
        BakedMesh mesh = BakedMeshCodec.Decode(res.Assets["mesh/Face"]);
        Assert.NotNull(mesh.OutlineNormals);
        Assert.NotNull(mesh.Skin);
        Assert.Equal(["Hips", "Hips/Head"], mesh.Skin.Joints);
        Assert.NotNull(mesh.Skin.SkeletonIndices);
        Assert.Equal([0u, 1u], mesh.Skin.SkeletonIndices);
        Assert.NotNull(mesh.Weights);
        for (int v = 0; v < 3; v++)
        {
            int sum = mesh.Weights[v * 4] + mesh.Weights[v * 4 + 1] + mesh.Weights[v * 4 + 2] + mesh.Weights[v * 4 + 3];
            Assert.Equal(65535, sum);
        }
        Assert.NotNull(mesh.MorphTargets);
        Assert.Equal("Blink", mesh.MorphTargets[0].Name);
        Assert.Equal(0.25f, mesh.MorphTargets[0].Weight);
        Assert.NotNull(mesh.MorphDeltas);
        // Only vertices 0 and 2 have nonzero deltas; vertex 1 is skipped.
        Assert.Equal([0u, 1u, 1u, 2u], mesh.MorphDeltas.Offsets);
        Assert.Equal([0, 0], mesh.MorphDeltas.Targets);

        // Decode #vrm using VrmPlugin.VrmKind end-to-end!
        await using var app = App.Create(new AppOptions(Plugins: [ImportersPlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance]));
        var vrmWarnings = new List<string>();
        var vrmData = (VrmModelData)await VrmPlugin.VrmKind.DecodeAsync(
            res.Assets["vrm"],
            new AssetContext("hero.vrm#vrm", app.Registry, static _ => 0u, vrmWarnings.Add));
        Assert.Empty(vrmWarnings);
        Assert.Equal(AnimationCodec.TargetId("Hips/Head"), vrmData.Humanoid["head"]);
        Assert.NotNull(vrmData.LookAtRest?.LeftEye);
        Assert.NotNull(vrmData.SpringBone);
        Assert.Single(vrmData.SpringBone.Springs);
        var blink = vrmData.Expressions.Single(static e => e.Name == "blink");
        Assert.Single(blink.MorphTargetBinds);
        Assert.Equal(0.9f, blink.MorphTargetBinds[0].Weight, 4);

        // Decode #animation/BlinkAnim via AnimationCodec.DecodeBinary!
        AnimationClip clip = AnimationCodec.DecodeBinary(res.Assets["animation/BlinkAnim"], app.Registry, "hero.vrm#animation/BlinkAnim");
        Assert.Single(clip.Channels);
        Assert.Equal("morphWeights", clip.Channels[0].Path);
        Assert.Equal(AnimationCodec.TargetId("FaceMesh"), clip.Channels[0].Target);
    }

    [Fact]
    public async Task ImportsSyntheticVrm0IntoNormalizedVrmAndToonMaterial()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        byte[] delta = FloatsToBytes(0f, 0.1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
        byte[] bin = TestBytes.ConcatBytes(pos, delta);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} },
            { "buffer": 0, "byteOffset": {{pos.Length}}, "byteLength": {{delta.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" }
          ],
          "materials": [{ "name": "Body" }],
          "meshes": [{ "name": "Avatar", "primitives": [{ "attributes": { "POSITION": 0 }, "targets": [{ "POSITION": 1 }], "material": 0 }] }],
          "nodes": [{ "name": "Head", "mesh": 0 }],
          "scenes": [{ "nodes": [0] }],
          "scene": 0,
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "humanoid": { "humanBones": [{ "bone": "head", "node": 0 }] },
              "blendShapeMaster": {
                "blendShapeGroups": [{ "name": "Joy", "presetName": "joy", "binds": [{ "mesh": 0, "index": 0, "weight": 80 }] }]
              },
              "materialProperties": [{
                "name": "Body",
                "shader": "VRM/MToon",
                "floatProperties": { "_ShadeToony": 0.75, "_OutlineWidthMode": 1, "_OutlineWidth": 0.4 },
                "vectorProperties": { "_Color": [0.9, 0.8, 0.7, 1.0], "_ShadeColor": [0.4, 0.3, 0.3, 1.0] }
              }]
            }
          }
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), path: "legacy.vrm", importToml: "sdfResolution = 0\n");
        Assert.True(res.Assets.ContainsKey("vrm"));
        var matJson = JsonNode.Parse(Encoding.UTF8.GetString(res.Assets["material/Body"]))!.AsObject();
        MaterialData mat = MaterialCodec.Read(matJson, [BuiltInShadingModels.Toon]);
        Assert.Equal("icicle.toon", mat.ShadingModel);
        Assert.Equal(0.75, mat.Params["shadingToonyFactor"]!.GetValue<double>(), 4);

        await using var app = App.Create(new AppOptions(Plugins: [ImportersPlugin.Instance, VrmPlugin.Instance]));
        var vrmData = (VrmModelData)await VrmPlugin.VrmKind.DecodeAsync(
            res.Assets["vrm"],
            new AssetContext("legacy.vrm#vrm", app.Registry, static _ => 0u, static _ => { }));
        var happy = vrmData.Expressions.Single(static e => e.Name == "happy");
        Assert.Single(happy.MorphTargetBinds);
        Assert.Equal(0.8f, happy.MorphTargetBinds[0].Weight, 4);
    }

    [Fact]
    public async Task AssetStoreWithImportersPluginLoadsImageAndGlbEndToEnd()
    {
        byte[] png = PngCodec.EncodeRgba8(6, 4, Enumerable.Repeat((byte)90, 6 * 4 * 4).ToArray());
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        string glbJson = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{pos.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "materials": [{ "name": "Red", "pbrMetallicRoughness": { "baseColorFactor": [1, 0, 0, 1] } }],
          "meshes": [{ "name": "Tri", "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }],
          "nodes": [{ "name": "Body", "mesh": 0, "translation": [1, 2, 3] }],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;
        byte[] glb = GltfDocumentTests.BuildGlb(glbJson, pos);

        var mem = new MemoryAssetSource("test.files", new Dictionary<string, byte[]>
        {
            ["a.png"] = png,
            ["a.png.import"] = Encoding.UTF8.GetBytes("slices = [{ name = \"part\", rect = [1, 1, 2, 2] }]\n"),
            ["tri.glb"] = glb,
            ["tri.glb.import"] = Encoding.UTF8.GetBytes("sdfResolution = 0\n"),
        });

        var sourcePlugin = new PluginDefinition(
            "test.source",
            requires: [ImportersPlugin.Instance, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin],
            register: [mem]);

        await using var app = App.Create(new AppOptions(Plugins: [sourcePlugin]));
        await app.StartAsync();

        uint hTex = app.Assets.Load("icicle.texture:a.png");
        uint hSlice = app.Assets.Load("icicle.texture:a.png#frame/part");
        uint hScene = app.Assets.Load("icicle.scene:tri.glb#scene");
        uint hMesh = app.Assets.Load("icicle.mesh:tri.glb#mesh/Tri");
        uint hMat = app.Assets.Load("icicle.material:tri.glb#material/Red");
        await app.Assets.SettledAsync();
        app.Step(0f);

        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(hTex)!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(hSlice)!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(hScene)!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(hMesh)!.State);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(hMat)!.State);

        var wholeTex = app.Assets.GetData<BakedTexture>(hTex)!;
        var sliceTex = app.Assets.GetData<BakedTexture>(hSlice)!;
        Assert.Equal((6, 4), wholeTex.SourceSize);
        Assert.Equal((2, 2), sliceTex.SourceSize);

        var loadedMesh = app.Assets.GetData<BakedMesh>(hMesh)!;
        Assert.Equal(9, loadedMesh.Positions.Length);
        var loadedMat = app.Assets.GetData<MaterialData>(hMat)!;
        Assert.Equal("icicle.pbr", loadedMat.ShadingModel);

        // Replacing a MaterialMapper via plugin registry overrides mapped output.
        var customMapper = new MaterialMapperDefinition(
            "icicle.gltf.pbr",
            2,
            "",
            static (_, _) => new JsonObject
            {
                ["shadingModel"] = "icicle.unlit@2",
                ["params"] = new JsonObject { ["baseColorFactor"] = new JsonArray(0.0, 0.0, 1.0, 1.0) },
            });
        var overridePlugin = new PluginDefinition(
            "test.override",
            requires: [ImportersPlugin.Instance, RenderAssetsPlugin.Plugin],
            register: [mem],
            build: (builder, _) => builder.Replace(MaterialMapperDefinition.Kind, customMapper.Id, customMapper));

        await using var app2 = App.Create(new AppOptions(Plugins: [overridePlugin]));
        await app2.StartAsync();
        uint hOverride = app2.Assets.Load("icicle.material:tri.glb#material/Red");
        await app2.Assets.SettledAsync();
        app2.Step(0f);
        Assert.Equal("icicle.unlit", app2.Assets.GetData<MaterialData>(hOverride)!.ShadingModel);
    }

    [Fact]
    public async Task SdfResolutionAutoIsRejectedBySchema()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        string glbJson = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{pos.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "meshes": [{ "name": "T", "primitives": [{ "attributes": { "POSITION": 0 } }] }]
        }
        """;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportGlbAsync(GltfDocumentTests.BuildGlb(glbJson, pos), importToml: "sdfResolution = \"auto\"\n"));
        Assert.Equal("Import Settings of \"model.glb\" are invalid: sdfResolution must be integer.", ex.Message);
    }

    [Fact]
    public async Task RejectsDuplicateMaterialMappersForSameExtension()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        string glbJson = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{pos.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "materials": [{ "name": "M" }],
          "meshes": [{ "name": "T", "primitives": [{ "attributes": { "POSITION": 0 }, "material": 0 }] }]
        }
        """;
        var rival = new MaterialMapperDefinition("game.pbr.rival", 1, "", static (_, _) => new JsonObject());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportGlbAsync(GltfDocumentTests.BuildGlb(glbJson, pos), mappers: [MaterialMappers.PbrMaterialMapper, rival]));
        Assert.Contains("both take", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConvertsTriangleStripAndFanWithPreservedWindingAndSupportsMaterialRemap()
    {
        byte[] quad = FloatsToBytes(
            0f, 0f, 0f,
            1f, 0f, 0f,
            0f, 1f, 0f,
            1f, 1f, 0f);
        byte[] fanQuad = FloatsToBytes(
            0f, 0f, 0f,
            1f, 0f, 0f,
            1f, 1f, 0f,
            0f, 1f, 0f);
        byte[] bin = TestBytes.ConcatBytes(quad, fanQuad);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{quad.Length}} },
            { "buffer": 0, "byteOffset": {{quad.Length}}, "byteLength": {{fanQuad.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 4, "type": "VEC3" }
          ],
          "materials": [{ "name": "Base" }],
          "meshes": [
            { "name": "Strip", "primitives": [{ "attributes": { "POSITION": 0 }, "mode": 5, "material": 0 }] },
            { "name": "Fan", "primitives": [{ "attributes": { "POSITION": 1 }, "mode": 6, "material": 0 }] }
          ]
        }
        """;

        string toml = """
        sdfResolution = 0
        [materials]
        Base = "icicle.material:custom.mat"
        """;
        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: toml);

        static uint TotalLeafTriangles(BakedMesh m)
        {
            uint sum = 0;
            int count = m.BakedSections[0].LeafClusterCount ?? m.BakedSections[0].ClusterCount;
            for (int c = 0; c < count; c++) sum += m.Clusters[c * 4 + 3];
            return sum;
        }

        BakedMesh strip = BakedMeshCodec.Decode(res.Assets["mesh/Strip"]);
        Assert.Equal("icicle.material:custom.mat", strip.BakedSections[0].Material);
        Assert.Equal(2u, TotalLeafTriangles(strip));
        // Both flat-shaded strip triangles must face +Z after odd-triangle winding swap.
        Assert.Equal(1f, strip.Normals[2], 4);
        Assert.Equal(1f, strip.Normals[3 * 7 + 2], 4);

        BakedMesh fan = BakedMeshCodec.Decode(res.Assets["mesh/Fan"]);
        Assert.Equal(2u, TotalLeafTriangles(fan));
        Assert.Equal(1f, fan.Normals[2], 4);
        Assert.Equal(1f, fan.Normals[3 * 7 + 2], 4);

        var patch = GltfImporter.Definition.Remap!("material/Base", "icicle.material:other.mat");
        Assert.Equal("icicle.material:other.mat", patch!["materials"]!["Base"]!.GetValue<string>());
    }

    [Fact]
    public async Task SpawnsImportedGlbSceneUnderSceneInstance()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        string glbJson = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{pos.Length}} }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "meshes": [{ "name": "Tri", "primitives": [{ "attributes": { "POSITION": 0 } }] }],
          "nodes": [
            { "name": "Parent", "children": [1], "translation": [2, 0, 0] },
            { "name": "Child", "mesh": 0 }
          ],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;
        var mem = new MemoryAssetSource("test.spawn", new Dictionary<string, byte[]>
        {
            ["pair.glb"] = GltfDocumentTests.BuildGlb(glbJson, pos),
            ["pair.glb.import"] = Encoding.UTF8.GetBytes("sdfResolution = 0\n"),
        });
        var plugin = new PluginDefinition(
            "test.spawnPlugin",
            requires: [ImportersPlugin.Instance, MeshRendererPlugin.Plugin],
            register: [mem]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        uint hScene = app.Assets.Load("icicle.scene:pair.glb#scene");
        _ = app.World.Spawn(
            CoreComponents.Transform.Init(),
            SceneComponents.SceneInstance.Init(("scene", hScene)));

        await app.Assets.SettledAsync();
        app.Step(0f);

        int meshRenderers = 0;
        foreach (var arch in app.World.Archetypes)
        {
            if (!arch.Has(MeshRendererComponents.MeshRenderer)) continue;
            foreach (var chunk in arch.Chunks)
            {
                foreach (var _ in chunk.Entities) meshRenderers++;
            }
        }
        Assert.Equal(1, meshRenderers);
    }

    [Fact]
    public async Task MultiSkinReusingSameMeshProducesSeparateVariantsAndHandlesCubicSpline()
    {
        byte[] pos = FloatsToBytes(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        byte[] j = U16ToBytes(0, 0, 0, 0,  0, 0, 0, 0,  0, 0, 0, 0);
        byte[] w = FloatsToBytes(1f, 0f, 0f, 0f,  1f, 0f, 0f, 0f,  1f, 0f, 0f, 0f);
        byte[] t = FloatsToBytes(0f, 1f);
        // 2 keyframes * 3 (in-tangent, value, out-tangent) * 3 (VEC3) = 18 floats
        byte[] cubic = FloatsToBytes(
            0f, 0f, 0f,  0f, 0f, 0f,  1f, 0f, 0f,
            1f, 0f, 0f,  2f, 0f, 0f,  0f, 0f, 0f);
        byte[] bin = TestBytes.ConcatBytes(pos, j, w, t, cubic);
        int oj = pos.Length, ow = oj + j.Length, ot = ow + w.Length, oc = ot + t.Length;

        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{pos.Length}} },
            { "buffer": 0, "byteOffset": {{oj}}, "byteLength": {{j.Length}} },
            { "buffer": 0, "byteOffset": {{ow}}, "byteLength": {{w.Length}} },
            { "buffer": 0, "byteOffset": {{ot}}, "byteLength": {{t.Length}} },
            { "buffer": 0, "byteOffset": {{oc}}, "byteLength": {{cubic.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5123, "count": 3, "type": "VEC4" },
            { "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC4" },
            { "bufferView": 3, "componentType": 5126, "count": 2, "type": "SCALAR" },
            { "bufferView": 4, "componentType": 5126, "count": 6, "type": "VEC3" }
          ],
          "meshes": [{ "name": "Shared", "primitives": [{ "attributes": { "POSITION": 0, "JOINTS_0": 1, "WEIGHTS_0": 2 } }] }],
          "skins": [{ "joints": [0] }, { "joints": [1] }],
          "nodes": [
            { "name": "BoneA" },
            { "name": "BoneB" },
            { "name": "InstA", "mesh": 0, "skin": 0 },
            { "name": "InstB", "mesh": 0, "skin": 1 }
          ],
          "scenes": [{ "nodes": [0, 1, 2, 3] }],
          "scene": 0,
          "animations": [{
            "name": "Slide",
            "samplers": [{ "input": 3, "output": 4, "interpolation": "CUBICSPLINE" }],
            "channels": [{ "sampler": 0, "target": { "node": 0, "path": "translation" } }]
          }]
        }
        """;

        ImportResult res = await ImportGlbAsync(GltfDocumentTests.BuildGlb(json, bin), importToml: "sdfResolution = 0\n");
        Assert.True(res.Assets.ContainsKey("mesh/Shared"));
        Assert.True(res.Assets.ContainsKey("mesh/Shared/skin/1"));

        BakedMesh m0 = BakedMeshCodec.Decode(res.Assets["mesh/Shared"]);
        BakedMesh m1 = BakedMeshCodec.Decode(res.Assets["mesh/Shared/skin/1"]);
        Assert.Equal(["BoneA"], m0.Skin!.Joints);
        Assert.Equal(["BoneB"], m1.Skin!.Joints);

        await using var app = App.Create(new AppOptions(Plugins: [ImportersPlugin.Instance, AnimationPlugin.Instance]));
        AnimationClip clip = AnimationCodec.DecodeBinary(res.Assets["animation/Slide"], app.Registry);
        Assert.Equal(AnimationInterpolation.CubicSpline, clip.Channels[0].Interpolation);
    }
}
