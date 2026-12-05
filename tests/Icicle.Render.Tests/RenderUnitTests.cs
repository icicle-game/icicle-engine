using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Deform;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Sprites;
using Icicle.Render.Textures;

namespace Icicle.Render.Tests;

public sealed class RenderUnitTests
{
    [Fact]
    public void RangeAllocatorMergeAndNoMergeSplitAndCoalesce()
    {
        var merged = new RangeAllocator(merge: true);
        var a = merged.Allocate(10);
        var b = merged.Allocate(20);
        var c = merged.Allocate(10);
        Assert.Equal((0, 10, 30), (a, b, c));
        Assert.Equal(40, merged.End);
        Assert.Equal(40, merged.Used);

        merged.Free(a, 10);
        merged.Free(b, 20);
        Assert.Equal(10, merged.Used);
        Assert.Equal(30, merged.LargestFree());
        Assert.NotNull(merged.Fit(25));
        var d = merged.Allocate(25);
        Assert.Equal(0, d);
        Assert.Equal(5, merged.LargestFree());
        Assert.Equal(40, merged.End);

        // Non-merging allocator keeps freed spans separated.
        var separate = new RangeAllocator(merge: false);
        var s0 = separate.Allocate(8);
        var s1 = separate.Allocate(8);
        separate.Free(s0, 8);
        separate.Free(s1, 8);
        Assert.Equal(8, separate.LargestFree());
        Assert.Null(separate.Fit(16));
        Assert.Equal(24, separate.EndToFit(16));
        separate.ExtendTo(64);
        Assert.Equal(64, separate.End);
    }

    [Fact]
    public void DirtyBitsetMergesContiguousRunsAcrossWordBoundaries()
    {
        var bits = new DirtyBitset();
        Assert.False(bits.HasDirty);
        bits.MarkDirty(2);
        bits.MarkDirty(3);
        bits.MarkDirty(4);
        bits.MarkDirty(31);
        bits.MarkDirty(32);
        bits.MarkDirty(33);
        bits.MarkDirty(70);
        Assert.True(bits.HasDirty);

        var runs = new List<(int First, int End)>();
        bits.DrainRuns(100, (first, end) => runs.Add((first, end)));
        Assert.Equal([(2, 5), (31, 34), (70, 71)], runs);
        Assert.False(bits.HasDirty);

        // Zero-alloc enumerator handles multi-word full runs, slot 31 -> gap -> slot 33, and maxSlot clamping.
        bits.MarkDirty(31);
        bits.MarkDirty(33);
        for (var s = 63; s <= 128; s++) bits.MarkDirty(s);
        bits.MarkDirty(160);
        runs.Clear();
        foreach (var run in bits.DrainRuns(120))
            runs.Add(run);
        Assert.Equal([(31, 32), (33, 34), (63, 120)], runs);
        Assert.False(bits.HasDirty);
    }

    [Fact]
    public void OctahedralRoundTripsUnitVectorsAndPreservesSentinel()
    {
        Assert.Equal(0x8000_8000u, Octahedral.NoOutlineNormal);
        Vector3[] samples =
        [
            new(0, 0, 1),
            new(0, 0, -1),
            new(1, 0, 0),
            new(-1, 0, 0),
            new(0, 1, 0),
            new(0, -1, 0),
            Vector3.Normalize(new Vector3(0.4f, 0.7f, 0.5f)),
            Vector3.Normalize(new Vector3(-0.6f, -0.3f, -0.74f)),
            Vector3.Normalize(new Vector3(0.25f, -0.8f, -0.54f)),
        ];
        foreach (var dir in samples)
        {
            var packed = Octahedral.Encode(dir);
            var decoded = Octahedral.Decode(packed);
            Assert.True(Vector3.Dot(dir, decoded) > 0.9999f, $"Expected {dir}, got {decoded}");
        }
    }

    [Fact]
    public void PrimitivesAndBakedMeshCodecRoundTripWithByteTriangleOffsets()
    {
        MeshData[] all =
        [
            Primitives.CreateBox(0.5f, 1.0f, 1.5f),
            Primitives.CreateSphere(1f, 16, 8),
            Primitives.CreatePlane(4f, 4f, 2, 2),
            Primitives.CreateQuad(2f, 3f),
            Primitives.CreateCylinder(0.5f, 2f, 16),
            Primitives.CreateCapsule(0.35f, 0.55f, 16, 4),
        ];

        foreach (var mesh in all)
        {
            Assert.True(mesh.Positions.Length >= 9);
            Assert.True(mesh.Sections.Count >= 1);
            var clusterCount = mesh.Clusters.Length / 4;
            Assert.True(clusterCount >= 1);
            var expectedByteOffset = 0u;
            for (var c = 0; c < clusterCount; c++)
            {
                var triOffset = mesh.Clusters[c * 4 + 1];
                var triCount = mesh.Clusters[c * 4 + 3];
                Assert.Equal(expectedByteOffset, triOffset);
                expectedByteOffset += triCount * 3u;
            }
            Assert.Equal((uint)mesh.ClusterTriangles.Length, expectedByteOffset);
        }

        var box = Primitives.CreateBox();
        var baked = BakedMesh.FromMeshData(box, "icicle.material:mat/box.mat");
        var encoded = BakedMeshCodec.Encode(baked);
        var decoded = BakedMeshCodec.Decode(encoded);
        Assert.Equal(baked.Positions.Length, decoded.Positions.Length);
        Assert.Equal(baked.Normals.Length, decoded.Normals.Length);
        Assert.Equal(baked.ClusterTriangles.Length, decoded.ClusterTriangles.Length);
        Assert.Equal("icicle.material:mat/box.mat", decoded.BakedSections[0].Material);
        for (var i = 0; i < baked.Positions.Length; i++)
            Assert.Equal(baked.Positions[i], decoded.Positions[i]);
    }

    [Fact]
    public void BakedTextureCodecRoundTripsLevelsAndMetadata()
    {
        var mip0 = new byte[4 * 4 * 4];
        for (var i = 0; i < mip0.Length; i++) mip0[i] = (byte)(i * 7);
        var mip1 = new byte[2 * 2 * 4];
        for (var i = 0; i < mip1.Length; i++) mip1[i] = (byte)(255 - i);
        var tex = new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (4, 4),
            PixelsPerUnit = 64f,
            Anchor = (0.25f, 0.75f),
            NineSlice = (1, 2, 3, 4),
            Width = 4,
            Height = 4,
            Levels = [mip0, mip1],
        };
        var bytes = BakedTextureCodec.Encode(tex);
        var back = BakedTextureCodec.Decode(bytes);
        Assert.Equal(tex.ColorSpace, back.ColorSpace);
        Assert.Equal(tex.Usage, back.Usage);
        Assert.Equal(tex.Sampler, back.Sampler);
        Assert.Equal((4, 4), back.SourceSize);
        Assert.Equal(64f, back.PixelsPerUnit);
        Assert.Equal((0.25f, 0.75f), back.Anchor);
        Assert.Equal((1, 2, 3, 4), back.NineSlice);
        Assert.Equal(2, back.Levels.Count);
        Assert.Equal(mip0, back.Levels[0]);
        Assert.Equal(mip1, back.Levels[1]);
    }

    [Fact]
    public void GeometryPoolStreamBasesHave48ByteHeaderAnd12Streams()
    {
        Assert.Equal(12, GeometryPool.HeaderWords);
        Assert.Equal(48, GeometryPool.HeaderWords * 4);
        var bases = GeometryPool.ComputeStreamBases(
            vertices: 10,
            staticVertices: 10,
            clusters: 4,
            slots: 24,
            triangleWords: 12,
            deformWords: 8,
            pages: 2);
        Assert.Equal(12, bases.Length);
        Assert.Equal(12u, bases[0]); // right after 48 B (12 u32) header
        for (var i = 1; i < 12; i++)
            Assert.True(bases[i] > bases[i - 1], $"Expected stream {i} base ({bases[i]}) > stream {i - 1} ({bases[i - 1]})");
        Assert.Equal(128, InstancePool.RecordBytes);
        Assert.Equal(32, InstancePool.RecordWords);
        Assert.Equal(48, InstancePool.PrevWorldBytes);
    }

    [Fact]
    public void DeformerBuildDeformDataPacksSkinAndSparseMorphCsr()
    {
        var quad = Primitives.CreateQuad(1f, 1f);
        var vCount = quad.Positions.Length / 3;
        var ibm = new float[16];
        ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
        var joints = new ushort[vCount * 4];
        var weights = new ushort[vCount * 4];
        for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;
        var offsets = new uint[vCount + 1];
        offsets[1] = 1u;
        for (var v = 2; v <= vCount; v++) offsets[v] = 1u;

        var baked = BakedMesh.FromMeshData(quad) with
        {
            Skin = new BakedSkin { Joints = ["root"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
            Joints = joints,
            Weights = weights,
            MorphDeltas = new BakedMorphDeltas
            {
                Offsets = offsets,
                Targets = [0],
                Positions = [0.5f, 1.0f, -0.25f],
                Normals = [0f, 1f, 0f],
            },
        };

        var words = Deformer.BuildDeformData(baked);
        Assert.NotNull(words);
        Assert.Equal(1u, words[0]); // jointCount
        Assert.Equal(1u, words[1]); // hasMorph
        var expectedLen = 2 + 4 * vCount + 13 * 1 + (vCount + 1) + 7 * 1;
        Assert.Equal(expectedLen, words.Length);
        Assert.Equal(65535u, words[2 + 2]); // vertex 0 weight 0
        var morphStart = 2 + 4 * vCount + 13;
        Assert.Equal(0u, words[morphStart]);
        Assert.Equal(1u, words[morphStart + 1]);
        var floats = MemoryMarshal.Cast<uint, float>(words.AsSpan());
        Assert.Equal(0.5f, floats[morphStart + vCount + 1 + 1]);
        Assert.Equal(1.0f, floats[morphStart + vCount + 1 + 2]);
        Assert.Equal(-0.25f, floats[morphStart + vCount + 1 + 3]);
    }

    [Fact]
    public void MaterialSchemaShadingModelValidationAndTableHeaderLayout()
    {
        // Reject forbidden @group / @binding inside ShadingModel shaders.
        var badLib = new ShaderLibrary("bad_model", new Dictionary<string, string>
        {
            ["./main.wesl"] = "@group(0) @binding(0) var<uniform> x: vec4f; fn surface() {}",
        });
        Assert.Throws<InvalidOperationException>(() => ShadingModelDefinition.CheckBindings("test.bad", new ShadingModelShader(badLib, "bad_model::main")));

        // Reject more than 3 switches.
        var okLib = new ShaderLibrary("ok_model", new Dictionary<string, string>
        {
            ["./main.wesl"] = "struct Surface { c: vec4f }\nfn surface(p: vec4f, i: vec4f) -> Surface { return Surface(p); }\nfn direct() {}\nfn indirect() {}\nfn resolve() {}\n",
        });
        Assert.Throws<InvalidOperationException>(() => ShadingModelDefinition.Define(new ShadingModelOptions
        {
            Id = "test.too_many",
            Version = 1,
            Shader = new ShadingModelShader(okLib, "ok_model::main"),
            Schema = [],
            Switches = ["a", "b", "c", "d"],
        }));

        // JSON Schema 2020-12 & v1 -> v2 migration for PBR.
        var schema = MaterialCodec.JsonSchemaOf(BuiltInShadingModels.Pbr);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema["$schema"]?.GetValue<string>());
        var migrated = MaterialCodec.Read(
            new JsonObject
            {
                ["shadingModel"] = "icicle.pbr@1",
                ["params"] = new JsonObject
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)JsonValue.Create(0.2), (JsonNode?)JsonValue.Create(0.4), (JsonNode?)JsonValue.Create(0.6), (JsonNode?)JsonValue.Create(1.0) },
                },
            },
            BuiltInShadingModels.All);
        Assert.Equal("icicle.pbr", migrated.ShadingModel);

        // DrawBucket key format & positionOnly folding.
        var prepassBucket = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.PrepassPass, BuiltInShadingModels.Pbr, migrated)!;
        Assert.Equal("icicle.prepass/icicle.positionOnly/opaque", prepassBucket.Key);
        var maskMat = migrated with { RenderState = new RenderState { AlphaMode = AlphaMode.Mask, DoubleSided = true } };
        var opaqueBucket = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OpaquePass, BuiltInShadingModels.Pbr, maskMat)!;
        Assert.Equal("icicle.opaque/icicle.pbr/mask,doubleSided", opaqueBucket.Key);

        // MaterialTable 32 B header + shadingBin + GiMaterialTable 48 B layout.
        Assert.Equal(32, MaterialTable.HeaderBytes);
        Assert.Equal(48, GiMaterialTable.RecordBytes);
        var whiteEntry = new TextureTableEntry(0, 0, SamplerKind.LinearRepeat, new UvRect(0, 0, 1, 1), (1, 1));
        using var texTable = new TextureTable(whiteEntry);
        var table = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, texTable);
        var slot = table.Add(migrated);
        var packed = table.Pack();
        var row0 = packed.AsSpan(slot * 8, 4);
        Assert.True(row0[0] > 0u || packed.Length >= 8);
        var shadingBin = row0[2] >> 16;
        Assert.True((int)shadingBin < table.ShadingBins.Count);
        Assert.Equal(0, table.GiMaterials.Pack().Length % 12);
    }

    [Fact]
    public void SortKey64BitPreservesOrderIncludingNegativeZeroAndNaN()
    {
        var negZero = SortKeyPacker.Pack(0, 0, -0.0f);
        var posZero = SortKeyPacker.Pack(0, 0, 0.0f);
        var nanKey = SortKeyPacker.Pack(0, 0, float.NaN);
        Assert.Equal(posZero, negZero);
        Assert.Equal(posZero, nanKey);

        SortKeyValue[] ordered =
        [
            SortKeyPacker.Pack(0, -32768, -1000f, 0),
            SortKeyPacker.Pack(0, -1, 100f, 255),
            SortKeyPacker.Pack(0, 0, -100.5f, 0),
            SortKeyPacker.Pack(0, 0, -0.001f, 0),
            SortKeyPacker.Pack(0, 0, 0f, 0),
            SortKeyPacker.Pack(0, 0, 0f, 1),
            SortKeyPacker.Pack(0, 0, 0.001f, 0),
            SortKeyPacker.Pack(0, 0, 100.5f, 0),
            SortKeyPacker.Pack(0, 1, -100f, 0),
            SortKeyPacker.Pack(1, -32768, -1000f, 0),
            SortKeyPacker.Pack(255, 32767, 1e6f, 255),
        ];
        for (var i = 1; i < ordered.Length; i++)
            Assert.True(ordered[i - 1] < ordered[i], $"Expected ordered[{i - 1}] < ordered[{i}]");

        // Clamping out-of-range ints.
        Assert.Equal(SortKeyPacker.Pack(0, -32768, 0f, 0), SortKeyPacker.Pack(-5, -99999, 0f, -10));
        Assert.Equal(SortKeyPacker.Pack(255, 32767, 0f, 255), SortKeyPacker.Pack(500, 99999, 0f, 999));

        // SortedSprites incremental merge and segment splitting.
        var sorted = new SortedSprites();
        sorted.Set(0, SortKeyPacker.Pack(0, 2, 0f), bucket: 1);
        sorted.Set(1, SortKeyPacker.Pack(0, 0, 0f), bucket: 0);
        sorted.Set(2, SortKeyPacker.Pack(0, 1, 0f), bucket: 0);
        Assert.True(sorted.Update());
        Assert.Equal([1, 2, 0], sorted.Slots);
        Assert.Equal([new SpriteSegment(0, 2, 0), new SpriteSegment(2, 1, 1)], sorted.Segments);
        Assert.False(sorted.Update());

        sorted.Set(0, SortKeyPacker.Pack(0, -1, 0f), bucket: 1);
        Assert.True(sorted.Update());
        Assert.Equal([0, 1, 2], sorted.Slots);
        Assert.Equal([0u, 1u, 2u], sorted.SlotWords.ToArray());
        Assert.Equal([new SpriteSegment(0, 1, 1), new SpriteSegment(1, 2, 0)], sorted.Segments);

        sorted.Delete(1);
        Assert.True(sorted.Update());
        Assert.Equal([0u, 2u], sorted.SlotWords.ToArray());
    }

    [Fact]
    public void ViewMathAndReversedZProjectionMapNearTo1AndFarTo0()
    {
        var persp = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI / 2f, Near = 0.5f, Far = 100f },
            800,
            600);
        var pNear = ViewMath.Project(persp, new Vector3(0, 0, -0.5f));
        var pFar = ViewMath.Project(persp, new Vector3(0, 0, -100f));
        Assert.InRange(pNear.Z, 0.9999f, 1.0001f);
        Assert.InRange(pFar.Z, -0.0001f, 0.0001f);

        var ortho = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "orthographic", Near = 1f, Far = 50f, Scaling = "fixedHeight", Height = 10f },
            200,
            100);
        var oNear = ViewMath.Project(ortho, new Vector3(0, 0, -1f));
        var oFar = ViewMath.Project(ortho, new Vector3(0, 0, -50f));
        Assert.InRange(oNear.Z, 0.9999f, 1.0001f);
        Assert.InRange(oFar.Z, -0.0001f, 0.0001f);

        var planes = ViewMath.FrustumPlanes(persp);
        Assert.Equal(24, planes.Length);

        var cascade = ViewMath.FitCascade(persp, new Vector3(0.4f, 1f, 0.3f), 30f, 50f, 512);
        Assert.Equal(16, cascade.ClipFromWorld.Length);
        Assert.True(cascade.Texel > 0f);
    }

    [Fact]
    public async Task LightingVolumeBlendingRespectsPriorityAndEntityOrder()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, VisibilityPlugin.Plugin, LightingPlugin.Plugin],
            Host: new MinimalCpuHost()));
        var world = app.World;

        // Global low-priority volume (weight = 1 everywhere): exposure = 1.0
        var vLow = world.Spawn();
        world.Insert(vLow, CoreComponents.Transform.Init());
        world.Insert(vLow, CoreComponents.GlobalTransform.Init(("matrix", (float[])ViewMath.Identity3x4.Clone())));
        world.Insert(vLow, VisibilityComponents.InheritedVisibility.Init(("state", "visible")));
        world.Insert(vLow, VolumeComponents.Volume.Init(("flags", (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound)), ("priority", 0)));
        world.Insert(vLow, LightingComponents.PostProcess.Init(("exposure", 1.0f), ("tonemap", "aces")));
        world.Insert(vLow, LightingComponents.SkyEnvironment.Init(("mode", "solid"), ("horizonColor", new[] { 0.2f, 0.4f, 0.6f })));

        // Higher-priority local sphere volume at origin (radius 2, blendRadius 4): camera at (4,0,0) -> weight = 0.5
        var vHigh = world.Spawn();
        world.Insert(vHigh, CoreComponents.Transform.Init());
        world.Insert(vHigh, CoreComponents.GlobalTransform.Init(("matrix", (float[])ViewMath.Identity3x4.Clone())));
        world.Insert(vHigh, VisibilityComponents.InheritedVisibility.Init(("state", "visible")));
        world.Insert(vHigh, VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 2.0f), ("blendRadius", 4.0f), ("priority", 10)));
        world.Insert(vHigh, LightingComponents.PostProcess.Init(("exposure", 3.0f), ("tonemap", "agx")));
        world.Insert(vHigh, LightingComponents.SkyEnvironment.Init(("mode", "gradient"), ("horizonColor", new[] { 1.0f, 0.0f, 0.0f })));

        // Camera at (4, 0, 0) is halfway through the blendDistance [2..6] -> weight = 0.5
        var cam = world.Spawn();
        var camMat = (float[])ViewMath.Identity3x4.Clone();
        camMat[3] = 4f;
        world.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 4f, 0f, 0f })));
        world.Insert(cam, CoreComponents.GlobalTransform.Init(("matrix", camMat)));
        world.Insert(cam, CameraComponents.Projection.Init());
        world.Insert(cam, CameraComponents.Camera.Init());

        var extracted = LightingComponents.ExtractFromWorld(world);
        Assert.NotNull(extracted.PostProcess);
        Assert.InRange(extracted.PostProcess.Exposure, 1.95f, 2.05f);
        Assert.NotNull(extracted.Sky);
        Assert.InRange(extracted.Sky.HorizonColor[0], 0.55f, 0.65f);
        Assert.InRange(extracted.Sky.HorizonColor[1], 0.15f, 0.25f);
    }

    [Fact]
    public void PngEncoderProducesValidHeaderChunksAndHelpers()
    {
        var img = new RgbaImage(2, 2, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 128, 128, 128, 128]);
        var png = PngEncoder.Encode(img);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal("IHDR"u8.ToArray(), png[12..16]);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal("IEND"u8.ToArray(), png[^8..^4]);

        var straight = PngEncoder.StraightAlpha([64, 32, 16, 128]);
        Assert.InRange(straight[0], 126, 129);
        Assert.Equal(128, straight[3]);

        Assert.Equal(18, ViewModeExtensions.WireNames.Length);
        Assert.Equal(ViewMode.Normals, ViewModeExtensions.Parse("normals"));
        Assert.Equal("icicle.sceneColor", PublishedResources.SceneColor);
    }

    [Fact]
    public void MaterialCodecAcceptsInMemoryNumericJsonValuePrimitives()
    {
        var mat = MaterialCodec.Read(
            new JsonObject
            {
                ["shadingModel"] = "icicle.pbr@2",
                ["params"] = new JsonObject
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(1),
                        (JsonNode?)JsonValue.Create(0.5f),
                        (JsonNode?)JsonValue.Create(0L),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                    ["roughnessFactor"] = JsonValue.Create(1),
                    ["baseColorTextureTexCoord"] = JsonValue.Create(1),
                },
            },
            BuiltInShadingModels.All);
        Assert.Equal("icicle.pbr", mat.ShadingModel);
        Assert.Equal(1, mat.Params["baseColorTextureTexCoord"]!.GetValue<int>());
    }

    [Fact]
    public async Task MaterialAssetStripsAssetIdAndSortingLayersAcceptsIntegerAxis()
    {
        Assert.Equal(AssetSuffixes.Material, RenderAssets.MaterialSuffix);
        var mem = new MemoryAssetSource(
            "test.mem",
            new Dictionary<string, byte[]>
            {
                ["assets/red.material"] = System.Text.Encoding.UTF8.GetBytes("id = \"bsascx8eye\"\nshadingModel = \"icicle.pbr@2\"\n[params]\nroughnessFactor = 0.5\n"),
            });

        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.mat", register: [mem]), RenderAssetsPlugin.Plugin],
            Host: new MinimalCpuHost()));
        await app.StartAsync();

        var handle = app.Assets.Load("icicle.material:assets/red.material");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var loaded = app.Assets.GetData<MaterialData>(handle);
        Assert.NotNull(loaded);
        Assert.Equal("icicle.pbr", loaded.ShadingModel);

        var loadedLayers = (IReadOnlyList<SortingLayer>)SpriteComponents.SortingLayers.Serializer!.Load(
            new JsonArray(new JsonObject
            {
                ["name"] = "default",
                ["axis"] = new JsonArray(JsonValue.Create(0L), JsonValue.Create(0L), JsonValue.Create(1L)),
            }));
        Assert.Single(loadedLayers);
        Assert.Equal([0f, 0f, 1f], loadedLayers[0].Axis);
    }

    private sealed class MinimalCpuHost : IHost
    {
        public string Name => "test-cpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }
}
