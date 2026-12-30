using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Icicle.Core;

namespace Icicle.Importers.Tests;

public sealed class GltfDocumentTests
{
    internal static byte[] BuildGlb(string json, byte[]? bin = null)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length & 3)) & 3;
        int jsonChunkLen = jsonBytes.Length + jsonPad;

        int binLen = bin?.Length ?? 0;
        int binPad = bin is not null ? (4 - (binLen & 3)) & 3 : 0;
        int binChunkLen = binLen + binPad;

        int total = 12 + 8 + jsonChunkLen + (bin is not null ? 8 + binChunkLen : 0);
        byte[] glb = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)total);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)jsonChunkLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534Au);
        jsonBytes.CopyTo(glb, 20);
        for (int i = 0; i < jsonPad; i++) glb[20 + jsonBytes.Length + i] = 0x20;

        if (bin is not null)
        {
            int at = 20 + jsonChunkLen;
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at, 4), (uint)binChunkLen);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at + 4, 4), 0x004E4942u);
            bin.CopyTo(glb, at + 8);
        }
        return glb;
    }

    [Fact]
    public void RejectsTruncatedOrWrongVersionGlb()
    {
        byte[] valid = BuildGlb("""{"asset":{"version":"2.0"}}""");
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(valid[..10]));
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(valid[..^2]));

        byte[] wrongVer = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongVer.AsSpan(4, 4), 1u);
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(wrongVer));

        byte[] wrongChunk = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongChunk.AsSpan(16, 4), 0x004E4942u);
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(wrongChunk));
    }

    [Fact]
    public void DecodesAllComponentTypesNormalizedInterleavedAndSparseAccessors()
    {
        // Pack interleaved: stride 16 bytes for 2 elements
        // [0]: sbyte (-128, 127) normalized -> (-1.0, 1.0)
        // [2]: byte (0, 255) normalized -> (0.0, 1.0)
        // [4]: short (-32768, 32767) normalized -> (-1.0, 1.0)
        // [8]: ushort (0, 65535) normalized -> (0.0, 1.0)
        // [12]: uint (42) / float (1.5f)
        byte[] buf = new byte[64];
        // Element 0
        buf[0] = unchecked((byte)(sbyte)-128);
        buf[1] = 127;
        buf[2] = 0;
        buf[3] = 255;
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(4), -32768);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(6), 32767);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10), 65535);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), 7u);
        // Element 1 (offset +16)
        buf[16] = 0;
        buf[17] = unchecked((byte)(sbyte)-127);
        buf[18] = 128;
        buf[19] = 0;
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(20), 0);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(22), -32767);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24), 32768);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28), 99u);
        // Sparse indices at offset 32 (2 x u16: [1, 3])
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34), 3);
        // Sparse values at offset 36 (2 x VEC3 float)
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(36), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(40), 2.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(44), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(48), -4f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(52), 5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(56), 6f);

        string b64 = Convert.ToBase64String(buf);
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "data:application/octet-stream;base64,{{b64}}", "byteLength": 64 }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 32, "byteStride": 16 },
            { "buffer": 0, "byteOffset": 32, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 24 }
          ],
          "accessors": [
            { "bufferView": 0, "byteOffset": 0, "componentType": 5120, "count": 2, "type": "VEC2", "normalized": true },
            { "bufferView": 0, "byteOffset": 2, "componentType": 5121, "count": 2, "type": "VEC2", "normalized": true },
            { "bufferView": 0, "byteOffset": 4, "componentType": 5122, "count": 2, "type": "VEC2", "normalized": true },
            { "bufferView": 0, "byteOffset": 8, "componentType": 5123, "count": 2, "type": "VEC2", "normalized": true },
            { "bufferView": 0, "byteOffset": 12, "componentType": 5125, "count": 2, "type": "SCALAR" },
            {
              "componentType": 5126,
              "count": 4,
              "type": "VEC3",
              "sparse": {
                "count": 2,
                "indices": { "bufferView": 1, "componentType": 5123 },
                "values": { "bufferView": 2 }
              }
            }
          ]
        }
        """;

        GltfDocument doc = GltfDocument.Parse(Encoding.UTF8.GetBytes(json));

        float[] a0 = doc.ReadAccessorAsFloats(0);
        Assert.Equal([-1f, 1f, 0f, -1f], a0);

        float[] a1 = doc.ReadAccessorAsFloats(1);
        Assert.Equal(0f, a1[0], 5);
        Assert.Equal(1f, a1[1], 5);
        Assert.Equal(128f / 255f, a1[2], 5);
        Assert.Equal(0f, a1[3], 5);

        float[] a2 = doc.ReadAccessorAsFloats(2);
        Assert.Equal([-1f, 1f, 0f, -1f], a2);

        float[] a3 = doc.ReadAccessorAsFloats(3);
        Assert.Equal(0f, a3[0], 5);
        Assert.Equal(1f, a3[1], 5);

        uint[] a4 = doc.ReadAccessorAsUInt32(4);
        Assert.Equal([7u, 99u], a4);

        float[] sparse = doc.ReadAccessorAsFloats(5);
        Assert.Equal(12, sparse.Length);
        Assert.Equal([0f, 0f, 0f, 1.5f, 2.5f, 3.5f, 0f, 0f, 0f, -4f, 5f, 6f], sparse);
    }

    [Fact]
    public void DecomposesColumnMajorNodeMatrixIntoTrs()
    {
        // Rotation 90 deg around Y, scale (2, 3, 4), translation (5, 6, 7).
        // Column-major: col0 = (0, 0, -2, 0), col1 = (0, 3, 0, 0), col2 = (4, 0, 0, 0), col3 = (5, 6, 7, 1)
        string json = """
        {
          "asset": { "version": "2.0" },
          "nodes": [{
            "name": "MatNode",
            "matrix": [0, 0, -2, 0,  0, 3, 0, 0,  4, 0, 0, 0,  5, 6, 7, 1]
          }]
        }
        """;

        GltfDocument doc = GltfDocument.Parse(Encoding.UTF8.GetBytes(json));
        var node = doc.Nodes[0];
        Assert.Equal(new Vector3(5f, 6f, 7f), node.Translation);
        Assert.Equal(2f, node.Scale.X, 4);
        Assert.Equal(3f, node.Scale.Y, 4);
        Assert.Equal(4f, node.Scale.Z, 4);
        float expected = MathF.Sqrt(0.5f);
        float dot = MathF.Abs(node.Rotation.Y * expected + node.Rotation.W * expected);
        Assert.Equal(1f, dot, 4);
    }

    [Fact]
    public async Task ReadsExternalBufferAndImageViaCallback()
    {
        byte[] bin = new byte[12];
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(0), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(4), 2f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(8), 3f);
        byte[] png = PngCodec.EncodeRgba8(1, 1, [255, 0, 0, 255]);

        string gltf = """
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "geo%20data.bin", "byteLength": 12 }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 12 }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 1, "type": "VEC3" }],
          "images": [{ "uri": "tex.png" }]
        }
        """;

        var files = new Dictionary<string, byte[]>
        {
            ["models/geo data.bin"] = bin,
            ["models/tex.png"] = png,
        };
        GltfDocument doc = await GltfDocument.ParseAsync(
            Encoding.UTF8.GetBytes(gltf),
            "models/hero.gltf",
            p => Task.FromResult(files[p]));

        Assert.Equal([1f, 2f, 3f], doc.ReadAccessorAsFloats(0));
        Assert.Equal("image/png", doc.Images[0].MimeType);
        Assert.True(doc.Images[0].Bytes.HasValue);
        Assert.Equal(png, doc.Images[0].Bytes!.Value.ToArray());
    }

    [Fact]
    public void ParsesVrm1AndVrm0Extensions()
    {
        string vrm1Json = """
        {
          "asset": { "version": "2.0" },
          "nodes": [{ "name": "Hips" }, { "name": "Head" }, { "name": "Hair0" }, { "name": "Hair1" }],
          "materials": [{ "name": "Skin" }],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "humanoid": { "humanBones": { "hips": { "node": 0 }, "head": { "node": 1 } } },
              "expressions": {
                "preset": { "happy": { "isBinary": true, "morphTargetBinds": [{ "node": 1, "index": 0, "weight": 0.8 }] } },
                "custom": { "wink": { "materialColorBinds": [{ "material": 0, "type": "color", "targetValue": [1,0,0,1] }] } }
              },
              "lookAt": { "type": "bone", "offsetFromHeadBone": [0, 0.06, 0] }
            },
            "VRMC_springBone": {
              "specVersion": "1.0",
              "colliders": [{ "node": 1, "shape": { "sphere": { "offset": [0,0,0], "radius": 0.1 } } }],
              "colliderGroups": [{ "colliders": [0] }],
              "springs": [{ "joints": [{ "node": 2, "stiffness": 1.2 }, { "node": 3 }], "colliderGroups": [0] }]
            }
          }
        }
        """;
        GltfDocument v1 = GltfDocument.Parse(Encoding.UTF8.GetBytes(vrm1Json));
        Assert.NotNull(v1.Vrm);
        Assert.Equal(GltfVrmVersion.Vrm1, v1.Vrm.Version);
        Assert.Equal(0, v1.Vrm.HumanoidBones["hips"]);
        Assert.Equal(1, v1.Vrm.HumanoidBones["head"]);
        Assert.Contains(v1.Vrm.Expressions, e => e.Name == "happy" && e.IsPreset && e.IsBinary);
        Assert.Contains(v1.Vrm.Expressions, e => e.Name == "wink" && !e.IsPreset && e.MaterialColorBinds.Count == 1);
        Assert.NotNull(v1.Vrm.SpringBone);
        Assert.Single(v1.Vrm.SpringBone.Colliders);
        Assert.Single(v1.Vrm.SpringBone.Springs);

        string vrm0Json = """
        {
          "asset": { "version": "2.0" },
          "meshes": [{ "name": "Face", "primitives": [] }],
          "nodes": [
            { "name": "Hips" },
            { "name": "Head", "mesh": 0, "children": [2] },
            { "name": "Hair0", "children": [3] },
            { "name": "Hair1" }
          ],
          "materials": [{ "name": "FaceMat" }],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "humanoid": { "humanBones": [{ "bone": "hips", "node": 0 }, { "bone": "head", "node": 1 }] },
              "blendShapeMaster": {
                "blendShapeGroups": [
                  {
                    "name": "Joy",
                    "presetName": "joy",
                    "isBinary": false,
                    "binds": [{ "mesh": 0, "index": 0, "weight": 75 }],
                    "materialValues": [{ "materialName": "FaceMat", "propertyName": "_Color", "targetValue": [1,0.5,0.5,1] }]
                  },
                  { "name": "CustomSmirk", "presetName": "unknown", "binds": [{ "mesh": 0, "index": 1, "weight": 100 }] }
                ]
              },
              "firstPerson": {
                "lookAtTypeName": "BlendShape",
                "firstPersonBoneOffset": { "x": 0, "y": 0.08, "z": 0 },
                "lookAtHorizontalOuter": { "xRange": 60, "yRange": 1.0 }
              },
              "secondaryAnimation": {
                "colliderGroups": [{ "node": 1, "colliders": [{ "offset": { "x": 0, "y": 0, "z": 0 }, "radius": 0.12 }] }],
                "boneGroups": [{ "stiffness": 0.9, "gravityPower": 0.2, "gravityDir": { "x": 0, "y": -1, "z": 0 }, "dragForce": 0.4, "hitRadius": 0.02, "bones": [2], "colliderGroups": [0] }]
              },
              "materialProperties": [{ "name": "FaceMat", "shader": "VRM/MToon", "floatProperties": { "_ShadeToony": 0.85 } }]
            }
          }
        }
        """;
        GltfDocument v0 = GltfDocument.Parse(Encoding.UTF8.GetBytes(vrm0Json));
        Assert.NotNull(v0.Vrm);
        Assert.Equal(GltfVrmVersion.Vrm0, v0.Vrm.Version);
        Assert.Equal(1, v0.Vrm.HumanoidBones["head"]);
        var happy = Assert.Single(v0.Vrm.Expressions, e => e.Name == "happy");
        Assert.True(happy.IsPreset);
        Assert.Equal(0.75f, happy.MorphTargetBinds[0].Weight, 4);
        Assert.Equal(1, happy.MorphTargetBinds[0].Node);
        Assert.Equal("color", happy.MaterialColorBinds[0].Type);
        Assert.Contains(v0.Vrm.Expressions, e => e.Name == "CustomSmirk" && !e.IsPreset);
        Assert.Equal("expression", v0.Vrm.LookAt.Type);
        Assert.NotNull(v0.Vrm.SpringBone);
        Assert.Single(v0.Vrm.SpringBone.Colliders);
        Assert.Equal(2, v0.Vrm.SpringBone.Springs[0].Joints.Count);
        Assert.NotNull(v0.Vrm.Vrm0MaterialProperties);
    }

    [Fact]
    public void RejectsCyclicNodeHierarchyAndOutOfBoundsBufferView()
    {
        string cyclic = """
        {
          "asset": { "version": "2.0" },
          "nodes": [{ "children": [1] }, { "children": [0] }]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(Encoding.UTF8.GetBytes(cyclic)));

        string badBv = """
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "data:application/octet-stream;base64,AAAA", "byteLength": 3 }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 2, "byteLength": 4 }]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(Encoding.UTF8.GetBytes(badBv)));
    }

    [Fact]
    public void AcceptsNodeChainOf1024LevelsAndRejectsDeeper()
    {
        static byte[] Chain(int depth) => Encoding.UTF8.GetBytes($$"""
        {
          "asset": { "version": "2.0" },
          "nodes": [{{string.Join(", ", Enumerable.Range(0, depth).Select(i => i < depth - 1 ? $"{{ \"children\": [{i + 1}] }}" : "{}"))}}]
        }
        """);

        Assert.Equal(1024, GltfDocument.Parse(Chain(1024)).Nodes.Count);
        var ex = Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(Chain(1025)));
        Assert.Contains("nodes[1024] is nested deeper than 1024 levels", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[0, 1]", "scenes[0].nodes[1] is not a root node")]
    [InlineData("[0, 0]", "scenes[0].nodes[1] repeats nodes[0]")]
    public void RejectsSceneListingNonRootOrRepeatedNode(string sceneNodes, string message)
    {
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "nodes": [{ "children": [1] }, {}],
          "scenes": [{ "nodes": {{sceneNodes}} }]
        }
        """;
        var ex = Assert.Throws<InvalidDataException>(() => GltfDocument.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadsMultipleExternalUrisConcurrently()
    {
        byte[] bin = new byte[12];
        byte[] png1 = PngCodec.EncodeRgba8(1, 1, [255, 0, 0, 255]);
        byte[] png2 = PngCodec.EncodeRgba8(1, 1, [0, 255, 0, 255]);
        string gltf = """
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "a.bin", "byteLength": 12 }],
          "images": [{ "uri": "t1.png" }, { "uri": "t2.png" }]
        }
        """;
        var files = new Dictionary<string, byte[]>
        {
            ["m/a.bin"] = bin,
            ["m/t1.png"] = png1,
            ["m/t2.png"] = png2,
        };

        int inFlight = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]> ReadAsync(string path)
        {
            if (Interlocked.Increment(ref inFlight) == 3)
                allStarted.TrySetResult();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await allStarted.Task.WaitAsync(cts.Token);
            return files[path];
        }

        GltfDocument doc = await GltfDocument.ParseAsync(Encoding.UTF8.GetBytes(gltf), "m/scene.gltf", ReadAsync);
        Assert.Equal(3, inFlight);
        Assert.Equal(2, doc.Images.Count);
    }

    [Fact]
    public void GlbBinChunkAndBufferViewImagesAreZeroCopySlicesAndPackedAccessorsMatch()
    {
        byte[] png = PngCodec.EncodeRgba8(1, 1, [10, 20, 30, 255]);
        // Layout: 11 floats (44B) + 11 ushorts (22B) + 2B pad + 5 uints (20B) + png
        int floatOff = 0;
        int ushortOff = 44;
        int uintOff = 68;
        int pngOff = 88;
        byte[] bin = new byte[pngOff + png.Length];
        float[] expectedFloats = [1.5f, -2.25f, 3.75f, 0f, 4.5f, 5.5f, -6.5f, 7.25f, 8f, 9.5f, 10.125f];
        ushort[] expectedUshorts = [0, 1, 2, 3, 4, 5, 6, 7, 512, 4095, 65535];
        uint[] expectedUints = [0u, 70_000u, 123_456u, uint.MaxValue - 1u, 42u];

        for (int i = 0; i < expectedFloats.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(floatOff + i * 4), expectedFloats[i]);
        for (int i = 0; i < expectedUshorts.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(ushortOff + i * 2), expectedUshorts[i]);
        for (int i = 0; i < expectedUints.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(uintOff + i * 4), expectedUints[i]);
        png.CopyTo(bin, pngOff);

        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "byteLength": {{bin.Length}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": {{floatOff}}, "byteLength": 44 },
            { "buffer": 0, "byteOffset": {{ushortOff}}, "byteLength": 22 },
            { "buffer": 0, "byteOffset": {{uintOff}}, "byteLength": 20 },
            { "buffer": 0, "byteOffset": {{pngOff}}, "byteLength": {{png.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 11, "type": "SCALAR" },
            { "bufferView": 1, "componentType": 5123, "count": 11, "type": "SCALAR" },
            { "bufferView": 2, "componentType": 5125, "count": 5, "type": "SCALAR" }
          ],
          "images": [{ "bufferView": 3, "mimeType": "image/png" }]
        }
        """;

        byte[] glb = BuildGlb(json, bin);
        GltfDocument doc = GltfDocument.Parse(glb);

        Assert.True(MemoryMarshal.TryGetArray(doc.Buffers[0].Data, out ArraySegment<byte> bufSeg));
        Assert.Same(glb, bufSeg.Array);
        Assert.True(doc.Images[0].Bytes.HasValue);
        Assert.True(MemoryMarshal.TryGetArray(doc.Images[0].Bytes!.Value, out ArraySegment<byte> imgSeg));
        Assert.Same(glb, imgSeg.Array);
        Assert.Equal(png, doc.Images[0].Bytes!.Value.ToArray());

        Assert.Equal(expectedFloats, doc.ReadAccessorAsFloats(0));
        Assert.Equal(expectedUshorts.Select(static u => (uint)u).ToArray(), doc.ReadAccessorAsUInt32(1));
        Assert.Equal(expectedUints, doc.ReadAccessorAsUInt32(2));
    }
}
