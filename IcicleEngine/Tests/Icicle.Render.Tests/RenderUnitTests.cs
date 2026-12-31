using System.IO.Compression;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render.Deform;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerrainMeshStoresOrthonormalTangentFramesForGpuUploads(bool coarse)
    {
        var patch = new TerrainField(7).Raise(new(2, 3), 4, 3).Build(new(0, 0), coarse);
        var baked = TerrainMeshes.Bake(patch);
        Assert.Equal(patch.Vertices.Count * 7, baked.Normals.Length);
        for (int i = 0; i < patch.Vertices.Count; i++)
        {
            var vertex = baked.Normals.AsSpan(i * 7, 7);
            var normal = new Vector3(vertex[..3]);
            var tangent = new Vector3(vertex[3..6]);
            Assert.Equal(patch.Vertices[i].Normal, normal);
            Assert.Equal(1, tangent.Length(), 5);
            Assert.Equal(0, Vector3.Dot(normal, tangent), 5);
            Assert.True(tangent.X > 0);
            Assert.True((Vector3.Cross(normal, tangent) * vertex[6]).Z > 0);
        }
    }

    [Fact]
    public void RenderPluginsDrawRiggedModelsWithoutAnimationOrVrm()
    {
        var plugins = App.Assemble([RenderPlugins.Default]).Resolution.Plugins.Select(static p => p.Plugin.Name).ToArray();

        Assert.Contains("icicle.rig", plugins);
        Assert.DoesNotContain("icicle.animation", plugins);
        Assert.DoesNotContain("icicle.vrm", plugins);
    }

    [Fact]
    public async Task TerrainMeshesAndVegetationReleaseTheirRuntimeAssetsOnEviction()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        var world = app.World;
        var terrain = new TerrainField(123).Raise(new(4, 4), 3, 2);
        var tree = app.Assets.Create("icicle.mesh:#tree", BakedMesh.FromMeshData(Primitives.CreateCylinder()));
        int before = world.AliveEntityCount;
        var meshes = new TerrainMeshes(world, "ground", vegetation: tree);
        var leases = new List<TerrainMesh>();
        using var stream = new TerrainStream(1, patch =>
        {
            var acquired = meshes.Acquire(patch);
            leases.Add(acquired);
            return acquired;
        });
        stream.Sync(terrain, Vector2.Zero);
        app.Step(1d / 60);
        var original = leases[0].Handle;
        var mesh = Assert.IsType<BakedMesh>(app.Assets.GetData(original));
        Assert.Equal(2f, mesh.Bounds[4]);
        Assert.Equal(81 * 3, mesh.Positions.Length);
        Assert.Equal(before + 1 + stream.Resident[new(0, 0)].Vegetation.Count, world.AliveEntityCount);
        stream.Sync(terrain, new Vector2(88, 99));
        app.Step(1d / 60);
        Assert.Equal(AssetState.Released, app.Assets.GetState(original));
        Assert.Equal(AssetState.Ready, app.Assets.GetState(tree));
        stream.Sync(terrain, Vector2.Zero);
        app.Step(1d / 60);
        Assert.Equal(original, leases[2].Handle);
        stream.Dispose();
        app.Step(1d / 60);
        Assert.Equal(before, world.AliveEntityCount);
        Assert.All(leases, lease => Assert.Equal(AssetState.Released, app.Assets.GetState(lease.Handle)));
    }


    [Fact]
    public async Task SpriteFramesUseTimelineSamplingPreviewAndExistingEventOrder()
    {
        var atlas = new TileSet("icicle.texture:Assets/Hero.png",
            [new(1, new(0, 0, .5f, 1)), new(2, new(.5f, 0, .5f, 1))]);
        var walk = SpriteFrames.Clip("Hero", atlas,
            [new(1, .125f, "left"), new(2, .375f, "right")]);
        var idle = SpriteFrames.Clip("Hero", atlas, [new(1, .25f)]);
        var jump = SpriteFrames.Clip("Hero", atlas, [new(2, .25f, "jump"), new(1, .125f, "land")]);
        Assert.Equal(.5f, walk.Duration);
        Assert.Equal(AnimationInterpolation.Step, Assert.Single(walk.Channels).Interpolation);
        var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string>
        {
            ["walk.anim"] = AnimationCodec.ToToml(walk),
            ["idle.anim"] = AnimationCodec.ToToml(idle),
            ["jump.anim"] = AnimationCodec.ToToml(jump),
        });
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, SpritePlugin.Plugin,
                AnimationPlugin.Instance, new PluginDefinition("game.sprites", register: [source])],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        var world = app.World;
        var player = world.Spawn(CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init());
        var hero = world.Spawn(CoreComponents.Transform.Init(), CoreComponents.ChildOf.Init(("parent", player)),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Hero")), ("player", player)),
            SpriteComponents.Sprite.Init(("texture", 1u)));
        Vector4 Rect()
        {
            Assert.True(world.TryGet(hero, SpriteComponents.Sprite, out var sprite));
            Assert.Equal(1u, sprite.Texture.Value);
            return sprite.Rect;
        }
        var walkHandle = app.Assets.Load("icicle.animationClip:walk.anim");
        var idleHandle = app.Assets.Load("icicle.animationClip:idle.anim");
        var jumpHandle = app.Assets.Load("icicle.animationClip:jump.anim");
        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.True(app.Assets.GetState(walkHandle) == AssetState.Ready, app.Assets.GetInfo(walkHandle)?.Error);
        var clip = Assert.IsType<AnimationClip>(app.Assets.GetData(walkHandle));
        PosePreview.Repose(world, player, PosePreview.CreateClipLayer(world, player, "icicle.animationClip:walk.anim", clip, .125f), null);
        Assert.Equal(atlas.Tiles[2].Rect, Rect());
        PosePreview.Repose(world, player, null, null);
        Assert.Equal(new Sprite().Rect, Rect());
        AnimationCodec.Play(world, player, idleHandle);
        app.Step(.1);
        Assert.Equal(atlas.Tiles[1].Rect, Rect());

        long cursor = 0;
        string[] Events()
        {
            var (first, end) = world.Messages.Live(AnimationComponents.AnimationEvent);
            var emitted = world.Messages.Read(AnimationComponents.AnimationEvent, Math.Max(first, cursor), end)
                .ToArray().Select(static e => e.Name.ToString()).ToArray();
            cursor = end;
            return emitted;
        }
        AnimationCodec.Play(world, player, walkHandle, speed: 2);
        app.Step(.35);
        Assert.Equal(atlas.Tiles[2].Rect, Rect());
        Assert.Equal(["left", "right", "left", "right"], Events());
        AnimationCodec.Play(world, player, jumpHandle, mode: "once");
        app.Step(.5);
        Assert.Equal(["jump", "land"], Events());
        Assert.Equal(atlas.Tiles[1].Rect, Rect());
        app.Step(.4);
        Assert.Empty(Events());

        AnimationCodec.Play(world, player, idleHandle, weight: .25f);
        AnimationCodec.Play(world, player, jumpHandle, slot: 1, weight: .75f);
        app.Step(.1);
        Assert.Equal(atlas.Tiles[2].Rect, Rect());
        AnimationCodec.Play(world, player, idleHandle, weight: .75f);
        AnimationCodec.Play(world, player, jumpHandle, slot: 1, weight: .25f);
        app.Step(.1);
        Assert.Equal(atlas.Tiles[1].Rect, Rect());

        var changed = SpriteFrames.Clip("Hero", atlas, [new(2, .25f)]);
        source.SetText("idle.anim", AnimationCodec.ToToml(changed));
        app.Assets.Reload("icicle.animationClip:idle.anim");
        await app.Assets.SettledAsync();
        app.Step(.1);
        Assert.Equal(atlas.Tiles[2].Rect, Rect());
        Assert.Throws<ArgumentException>(() => SpriteFrames.Clip("Hero", atlas, [new(3, 1)]));
        Assert.Throws<ArgumentException>(() => SpriteFrames.Clip("Hero", atlas, [new(1, 0)]));
    }


    [Fact]
    public async Task TileSpritesReuseUnchangedChunksAndRetireCulledCells()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, SpritePlugin.Plugin],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        var world = app.World;
        var atlas = new TileSet("Assets/Test.png", [new(1, new(.5f, 0, .5f, 1))], textureHandle: 5);
        var map = new TileMap(1024, 4, ["Base", "Top"]).Paint(1, new(15, 2, 2, 1), 1);
        var view = new TileArea(0, 0, 32, 4);
        var before = world.AliveEntityCount;
        using var sprites = new TileSprites(world, cellSize: 10);
        Assert.Equal(2, sprites.Sync(map, atlas, view));
        app.Step(1.0 / 60);
        var left = Assert.Single(sprites.Entities(new(1, 0, 0)));
        var right = Assert.Single(sprites.Entities(new(1, 1, 0)));
        Assert.True(world.TryGet(left, SpriteComponents.Sprite, out var tile));
        Assert.Equal(new(.5f, 0f, .5f, 1f), tile.Rect);
        Assert.Equal(new(10, 10), tile.Size);
        Assert.Equal(5u, tile.Texture.Value);
        Assert.NotNull(world.GetObjectResource<SpritePool>(SpritePool.Resource)!.SlotOf(left));
        Assert.Equal(0, sprites.Sync(map, atlas, view));
        map = map.Paint(1, new(16, 2, 1, 1), 9);
        Assert.Equal(1, sprites.Sync(map, atlas, view));
        Assert.True(world.Alive(left));
        Assert.False(world.Alive(right));
        var missing = Assert.Single(sprites.Entities(new(1, 1, 0)));
        Assert.True(world.TryGet(missing, SpriteComponents.Sprite, out var placeholder));
        Assert.Equal(new(1, 0, 1, 1), placeholder.Color);
        atlas = new TileSet(atlas.Texture, [new(9, new(0, 0, 1, 1))], textureHandle: 6);
        sprites.Sync(map, atlas, new(16, 0, 10, 4));
        Assert.False(world.Alive(left));
        Assert.False(world.Alive(missing));
        Assert.True(world.TryGet(Assert.Single(sprites.Entities(new(1, 1, 0))), SpriteComponents.Sprite, out var reloaded));
        Assert.Equal(6u, reloaded.Texture.Value);
        sprites.Dispose();
        app.Step(1.0 / 60);
        Assert.Equal(before, world.AliveEntityCount);
        Assert.Null(world.GetObjectResource<SpritePool>(SpritePool.Resource)!.SlotOf(left));
    }


    [Fact]
    public void RangeAllocatorSplitsAndCoalescesFreedRuns()
    {
        var merged = new RangeAllocator();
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

        merged.ExtendTo(64);
        Assert.Equal(64, merged.End);
    }

    [Fact]
    public void RangeAllocatorFreesManyInterleavedUnitsWithoutScanningTheFreeList()
    {
        const int n = 200_000;
        var ranges = new RangeAllocator();
        for (var i = 0; i < n; i++) ranges.Allocate(1);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < n; i += 2) ranges.Free(i, 1);
        clock.Stop();

        Assert.True(clock.ElapsedMilliseconds < 500, $"freeing {n / 2} interleaved units took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(1, ranges.LargestFree());
        for (var i = n - 1; i > 0; i -= 2) ranges.Free(i, 1);
        Assert.Equal(0, ranges.Used);
        Assert.Equal(n, ranges.LargestFree());
    }

    [Fact]
    public void InstancePoolReusesAdjacentFreedSlotsForLargerAllocation()
    {
        using var pool = new InstancePool();
        pool.Allocate(1, 1);
        pool.Allocate(2, 1);
        pool.Free(1);
        pool.Free(2);

        Assert.Equal(0, pool.Allocate(3, 2));
        Assert.Equal(2, pool.Length);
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

    [Theory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 2 })]
    [InlineData(new[] { -1 })]
    public void BakedMeshCodecRejectsStreamingPageDependingOnItselfOrALaterPage(int[] page1Deps)
    {
        var header = System.Text.Encoding.UTF8.GetBytes(
            $$$"""{"streaming":{"pages":[{"deps":[]},{"deps":[{{{string.Join(",", page1Deps)}}}]},{"deps":[0,1]}]}}""");
        var bytes = new byte[header.Length + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)header.Length);
        header.CopyTo(bytes.AsSpan(4));

        var ex = Assert.Throws<InvalidDataException>(() => BakedMeshCodec.Decode(bytes));
        Assert.Contains("page 1", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 2 })]
    [InlineData(new[] { -1 })]
    public void BakedMeshStreamingRejectsPageDependingOnItselfOrALaterPage(int[] page1Deps)
    {
        static BakedMeshPageMeta Page(int clusterOffset, int[] deps) => new()
        {
            Section = 0, ClusterOffset = clusterOffset, ClusterCount = 1, VertexCount = 3, Deps = deps, ChunkId = $"p{clusterOffset}",
        };
        BakedMeshPageMeta[] pages = [Page(0, []), Page(1, page1Deps), Page(2, [0, 1])];
        BakedMeshPageMeta[] valid = [Page(0, []), Page(1, [0]), Page(2, [0, 1])];

        var ex = Assert.Throws<ArgumentException>(() => new BakedMeshStreaming(pages));
        Assert.Contains("page 1", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new BakedMeshStreaming(valid) with { Pages = pages });
    }

    [Fact]
    public void BakedMeshCodecRejectsStreamLongerThanPayloadBeforeAllocatingIt()
    {
        var header = """{"positions":{"$stream":"Float32Array","length":100000000}}"""u8;
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)header.Length);
        header.CopyTo(bytes.AsSpan(4));

        Exception? mesh = null, page = null;
        var allocated = Allocations.Measure(() =>
        {
            mesh = Record.Exception(() => BakedMeshCodec.Decode(bytes));
            page = Record.Exception(() => BakedMeshCodec.DecodePage(bytes));
        });

        Assert.True(allocated < 1 << 20, $"allocated {allocated} bytes");
        Assert.IsType<InvalidDataException>(mesh);
        Assert.IsType<InvalidDataException>(page);
    }

    [Theory]
    [InlineData(600000000)]
    [InlineData(100000)]
    [InlineData(-8)]
    public void BakedMeshCodecRejectsSkippedStreamOutsideThePayload(int length)
    {
        var header = System.Text.Encoding.UTF8.GetBytes(
            $$$"""{"unknown":{"$stream":"Float32Array","length":{{{length}}}},"positions":{"$stream":"Float32Array","length":0}}""");
        var bytes = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)header.Length);
        header.CopyTo(bytes.AsSpan(4));

        var mesh = Assert.IsType<InvalidDataException>(Record.Exception(() => BakedMeshCodec.Decode(bytes)));
        var page = Assert.IsType<InvalidDataException>(Record.Exception(() => BakedMeshCodec.DecodePage(bytes)));
        Assert.Contains("runs past the end of the payload", mesh.Message, StringComparison.Ordinal);
        Assert.Contains("runs past the end of the payload", page.Message, StringComparison.Ordinal);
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

        // JSON Schema 2020-12, and only the version of now is read.
        var schema = MaterialCodec.JsonSchemaOf(BuiltInShadingModels.Pbr);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema["$schema"]?.GetValue<string>());
        var older = Assert.Throws<MaterialException>(() => MaterialCodec.Read(new JsonObject { ["shadingModel"] = "icicle.pbr@" + 1 }, BuiltInShadingModels.All));
        Assert.Contains("icicle.pbr is at version 2, not 1", older.Message, StringComparison.Ordinal);
        var material = MaterialCodec.Read(
            new JsonObject
            {
                ["shadingModel"] = "icicle.pbr@2",
                ["params"] = new JsonObject
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)JsonValue.Create(0.2), (JsonNode?)JsonValue.Create(0.4), (JsonNode?)JsonValue.Create(0.6), (JsonNode?)JsonValue.Create(1.0) },
                },
            },
            BuiltInShadingModels.All);
        Assert.Equal("icicle.pbr", material.ShadingModel);

        // DrawBucket key format & positionOnly folding.
        var prepassBucket = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.PrepassPass, BuiltInShadingModels.Pbr, material)!;
        Assert.Equal("icicle.prepass/icicle.positionOnly/opaque", prepassBucket.Key);
        var maskMat = material with { RenderState = new RenderState { AlphaMode = AlphaMode.Mask, DoubleSided = true } };
        var opaqueBucket = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OpaquePass, BuiltInShadingModels.Pbr, maskMat)!;
        Assert.Equal("icicle.opaque/icicle.pbr/mask,doubleSided", opaqueBucket.Key);

        // MaterialTable 32 B header + shadingBin + GiMaterialTable 48 B layout.
        Assert.Equal(32, MaterialTable.HeaderBytes);
        Assert.Equal(48, GiMaterialTable.RecordBytes);
        var whiteEntry = new TextureTableEntry(0, 0, SamplerKind.LinearRepeat, new UvRect(0, 0, 1, 1), (1, 1));
        using var texTable = new TextureTable(whiteEntry);
        var table = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, texTable);
        var slot = table.Add(material);
        var packed = table.Pack();
        var row0 = packed.AsSpan(slot * 8, 4);
        Assert.True(row0[0] > 0u || packed.Length >= 8);
        var shadingBin = row0[2] >> 16;
        Assert.True((int)shadingBin < table.ShadingBins.Count);
        Assert.Equal(0, table.GiMaterials.Pack().Length % 12);
    }

    [Fact]
    public void OnlyMaterialsThatUseAPartOfAShadingModelCompileIt()
    {
        static string BinOf(params (string Name, JsonNode? Value)[] parameters)
        {
            using var textures = new TextureTable(new TextureTableEntry(0, 0, SamplerKind.LinearRepeat, new UvRect(0, 0, 1, 1), (1, 1)));
            var table = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, textures);
            var material = MaterialData.Create(BuiltInShadingModels.Pbr, parameters.ToDictionary(static p => p.Name, static p => p.Value, StringComparer.Ordinal));
            table.Add(material);
            var bucket = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OpaquePass, BuiltInShadingModels.Pbr, material)!;
            Assert.Equal(table.ShadingBins[0].Switches, bucket.Switches);
            return string.Join(",", table.ShadingBins[0].Switches);
        }
        Assert.Equal("", BinOf(("roughnessFactor", 0.2)));
        // Values without an effect: a rough coat that is not there, a direction without a stretch.
        Assert.Equal("", BinOf(("clearcoatRoughnessFactor", 0.5), ("sheenRoughnessFactor", 0.5), ("anisotropyRotation", 1.0), ("ior", 1.5)));
        Assert.Equal("clearcoat", BinOf(("clearcoatFactor", 0.5)));
        Assert.Equal("sheen", BinOf(("sheenColorFactor", new JsonArray(0.0, 0.0, 0.1))));
        Assert.Equal("anisotropy", BinOf(("anisotropyStrength", 0.5)));
        Assert.Equal("specular", BinOf(("ior", 1.33)));
        Assert.Equal("specular", BinOf(("specularColorFactor", new JsonArray(1.0, 1.0, 0.5))));
        Assert.Equal("specular", BinOf(("specularTexture", "icicle.texture:a")));
        Assert.Equal("clearcoat,anisotropy", BinOf(("anisotropyStrength", 0.5), ("clearcoatFactor", 1)));
    }

    /// <summary>The bucket of a material whose model may move vertices, in the prepass and where surfaces are shaded, and the bins its table has.</summary>
    private static (DrawBucketSpec Prepass, DrawBucketSpec? Opaque, MaterialTable Table) DrawnOf(ShadingModelDefinition model, RenderState? state, params (string Name, JsonNode? Value)[] parameters)
    {
        using var textures = new TextureTable(new TextureTableEntry(0, 0, SamplerKind.LinearRepeat, new UvRect(0, 0, 1, 1), (1, 1)));
        var table = new MaterialTable([.. BuiltInShadingModels.All, model], OpaqueGeometry.OpaqueGeometry.MaterialPasses, textures);
        var material = MaterialData.Create(model, parameters.ToDictionary(static p => p.Name, static p => p.Value, StringComparer.Ordinal), state);
        table.Add(material);
        return (DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.PrepassPass, model, material)!, DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OpaquePass, model, material), table);
    }

    [Fact]
    public void OnlyAMaterialThatMovesVerticesHasAProgramOfItsOwnForDepth()
    {
        static ShadingModelOptions Model() => new()
        {
            Id = "test.swaying",
            Shader = new(new("test_swaying", new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = "" }), "test_swaying"),
            Schema = [new("sway", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0) }))],
        };
        var model = ShadingModelDefinition.Define(Model() with { Functions = ["deform"], DeformReach = static p => (float)p["sway"]!.GetValue<double>() });
        var still = DrawnOf(model, null);
        Assert.Equal("icicle.prepass/icicle.positionOnly/opaque", still.Prepass.Key);
        Assert.Equal("icicle.opaque/test.swaying/opaque", still.Opaque!.Key);
        Assert.Equal(0f, still.Table.DeformReachOf(0));
        var moves = DrawnOf(model, null, ("sway", 0.3));
        Assert.Equal("icicle.prepass/test.swaying+deform/opaque", moves.Prepass.Key);
        Assert.Equal("icicle.opaque/test.swaying+deform/opaque", moves.Opaque!.Key);
        Assert.Equal(0.3f, moves.Table.DeformReachOf(0));
        Assert.Equal(new OutlineReach(0.3f, 0f), moves.Table.OutlineReachOf(0));

        // One without the other: a mesh that is culled where it is seen, or a promise nobody keeps.
        Assert.Contains("DeformReach", Assert.Throws<InvalidOperationException>(() => ShadingModelDefinition.Define(Model() with { Functions = ["deform"] })).Message, StringComparison.Ordinal);
        Assert.Contains("DeformReach", Assert.Throws<InvalidOperationException>(() => ShadingModelDefinition.Define(Model() with { DeformReach = static _ => 1f })).Message, StringComparison.Ordinal);
        Assert.Contains("transmission", Assert.Throws<InvalidOperationException>(() => ShadingModelDefinition.Define(Model() with { Functions = ["through"] })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMaterialThatNoOpaquePassDrawsHasNoShadingBin()
    {
        Assert.Empty(DrawnOf(BuiltInShadingModels.Pbr, new RenderState { AlphaMode = AlphaMode.Blend }).Table.ShadingBins);
        Assert.Single(DrawnOf(BuiltInShadingModels.Pbr, new RenderState { AlphaMode = AlphaMode.Mask }).Table.ShadingBins);
        Assert.Empty(DrawnOf(
            ShadingModelDefinition.Define(new ShadingModelOptions
            {
                Id = "test.unseen",
                Shader = new(new("test_unseen", new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = "" }), "test_unseen"),
                Schema = [],
                Participates = static (_, _) => false,
            }), null).Table.ShadingBins);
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
        var png = PngCodec.Encode(img, CompressionLevel.Fastest);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal("IHDR"u8.ToArray(), png[12..16]);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal("IEND"u8.ToArray(), png[^8..^4]);

        var straight = RgbaImages.StraightAlpha([64, 32, 16, 128]);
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
    public async Task MaterialAssetStripsAssetId()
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
    }

    [Fact]
    public async Task TheSortingLayersOfASceneFileMayHaveWholeNumbersAndNameAnAxisThatIsNone()
    {
        await using var app = App.Create(new AppOptions(Plugins: [RenderAssetsPlugin.Plugin, SpritePlugin.Plugin], Host: new MinimalCpuHost()));
        await app.StartAsync();
        void Load(string layers) => SceneCodec.LoadScene(app.World, SceneCodec.ParseRaw($"""
            format = "icicle.scene@1"
            entities = []
            [resourceVersions]
            "icicle.SortingLayers" = 1
            [resources]
            "icicle.SortingLayers" = {layers}
            """), SceneLoadMode.Additive);
        Load("""[{ name = "ground", axis = [0, 1, 0] }]""");
        var layer = Assert.Single(app.World.GetObjectResource<IReadOnlyList<SortingLayer>>(SpriteComponents.SortingLayers)!);
        Assert.Equal("ground", layer.Name);
        Assert.Equal([0f, 1f, 0f], layer.Axis);
        Assert.Equal("resources.icicle.SortingLayers[0].axis must have 3 numbers", Assert.Throws<SceneError>(() => Load("[{ axis = [0, 1] }]")).Message);
        Assert.Equal("resources.icicle.SortingLayers[0] must be an object", Assert.Throws<SceneError>(() => Load("[2]")).Message);
    }

    [Fact]
    public void HighlightAddBoxCornersProducesExactEightWorldAabbCorners()
    {
        // Rotation around Z by 30 deg, non-uniform scale (2, 3, 4), translation (5, -2, 7).
        var c = MathF.Cos(MathF.PI / 6f);
        var s = MathF.Sin(MathF.PI / 6f);
        float[] m =
        [
            2f * c, -3f * s, 0f, 5f,
            2f * s,  3f * c, 0f, -2f,
            0f,      0f,     4f, 7f,
        ];
        float[] aabb = [-1f, 0.5f, -2f, 3f, 2.5f, 1f];
        const float grow = 0.25f;

        var corners = new List<(float X, float Y, float Z)>();
        HighlightFeature.AddBoxCorners(corners, m, aabb, grow);
        Assert.Equal(8, corners.Count);

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (var i = 0; i < 8; i++)
        {
            var lx = aabb[(i & 1) != 0 ? 3 : 0];
            var ly = aabb[(i & 2) != 0 ? 4 : 1];
            var lz = aabb[(i & 4) != 0 ? 5 : 2];
            var wx = m[0] * lx + m[1] * ly + m[2] * lz + m[3];
            var wy = m[4] * lx + m[5] * ly + m[6] * lz + m[7];
            var wz = m[8] * lx + m[9] * ly + m[10] * lz + m[11];
            minX = MathF.Min(minX, wx - grow); maxX = MathF.Max(maxX, wx + grow);
            minY = MathF.Min(minY, wy - grow); maxY = MathF.Max(maxY, wy + grow);
            minZ = MathF.Min(minZ, wz - grow); maxZ = MathF.Max(maxZ, wz + grow);
        }

        for (var i = 0; i < 8; i++)
        {
            var ex = (i & 1) != 0 ? maxX : minX;
            var ey = (i & 2) != 0 ? maxY : minY;
            var ez = (i & 4) != 0 ? maxZ : minZ;
            Assert.Contains(corners, p =>
                MathF.Abs(p.X - ex) < 1e-4f &&
                MathF.Abs(p.Y - ey) < 1e-4f &&
                MathF.Abs(p.Z - ez) < 1e-4f);
        }
    }

    [Fact]
    public void BakedMeshCodecRoundTripsAllOptionalStreamsAndPages()
    {
        var baseMesh = Primitives.CreateBox();
        var vCount = baseMesh.Positions.Length / 3;
        var full = new BakedMesh
        {
            Bounds = [-1f, -2f, -3f, 4f, 5f, 6f],
            Sections = [new MeshSection(0, baseMesh.Clusters.Length / 4, 1)],
            BakedSections = [new BakedMeshSection("icicle.material:mat/full.mat", 0, baseMesh.Clusters.Length / 4, 1)],
            Clusters = baseMesh.Clusters,
            ClusterBounds = baseMesh.ClusterBounds,
            ClusterLod = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u, 11u, 12u],
            ClusterVertices = baseMesh.ClusterVertices,
            ClusterTriangles = baseMesh.ClusterTriangles,
            Positions = baseMesh.Positions,
            Normals = baseMesh.Normals,
            OutlineNormals = Enumerable.Range(0, vCount).Select(i => (uint)(i + 10)).ToArray(),
            Attributes = baseMesh.Attributes,
            Uv1 = Enumerable.Range(0, vCount * 2).Select(i => i * 0.125f).ToArray(),
            Deform = [11u, 22u, 33u],
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta
                {
                    Section = 0,
                    ClusterOffset = 0,
                    ClusterCount = 1,
                    VertexCount = vCount,
                    Deps = [],
                    ChunkId = "chunk-a",
                },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = vCount, Deps = [0], ChunkId = "chunk-b" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = vCount, Deps = [0, 1], ChunkId = "chunk-c" },
            ]),
            Sdfs =
            [
                null,
                new BakedMeshSdf
                {
                    Min = [-1f, -1f, -1f],
                    Max = [1f, 1f, 1f],
                    Dims = [2, 2, 2],
                    MaxDist = 1.5f,
                    Flags = 3u,
                    Voxels = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u],
                },
            ],
            Joints = [0, 1, 2, 3],
            Weights = [65535, 0, 0, 0],
            Skin = new BakedSkin
            {
                Joints = ["root", null, "tip"],
                SkeletonIndices = [0u, 1u, 2u],
                InverseBindMatrices = [.. ViewMath.Identity4x4],
            },
            MorphTargets =
            [
                new BakedMorphTarget { Name = "smile", Weight = 0.5f },
            ],
            MorphDeltas = new BakedMorphDeltas
            {
                Offsets = [0u, 1u],
                Targets = [0, 2, 5],
                Positions = [1f, 2f, 3f],
                Normals = [0f, 0f, 1f],
            },
        };

        var decoded = BakedMeshCodec.Decode(BakedMeshCodec.Encode(full));
        Assert.Equal(full.Bounds, decoded.Bounds);
        Assert.Equal(full.BakedSections[0], decoded.BakedSections[0]);
        Assert.Equal(full.Sections[0], decoded.Sections[0]);
        Assert.Equal(full.ClusterLod, decoded.ClusterLod);
        Assert.Equal(full.OutlineNormals, decoded.OutlineNormals);
        Assert.Equal(full.Uv1, decoded.Uv1);
        Assert.Equal(full.Deform, decoded.Deform);
        Assert.NotNull(decoded.Streaming);
        Assert.Equal("chunk-a", decoded.Streaming!.Pages[0].ChunkId);
        Assert.Equal([0, 1], decoded.Streaming.Pages[2].Deps);
        Assert.NotNull(decoded.Sdfs);
        Assert.Null(decoded.Sdfs![0]);
        Assert.Equal(full.Sdfs[1]!.Voxels, decoded.Sdfs[1]!.Voxels);
        Assert.Equal(full.Sdfs[1]!.Dims, decoded.Sdfs[1]!.Dims);
        Assert.Equal(full.Joints, decoded.Joints);
        Assert.Equal(full.Weights, decoded.Weights);
        Assert.Equal(["root", null, "tip"], decoded.Skin!.Joints);
        Assert.Equal(full.Skin.SkeletonIndices, decoded.Skin.SkeletonIndices);
        Assert.Equal(full.Skin.InverseBindMatrices, decoded.Skin.InverseBindMatrices);
        Assert.Equal("smile", decoded.MorphTargets![0].Name);
        Assert.Equal(0.5f, decoded.MorphTargets[0].Weight);
        Assert.Equal(full.MorphDeltas.Targets, decoded.MorphDeltas!.Targets);
        Assert.Equal(full.MorphDeltas.Positions, decoded.MorphDeltas.Positions);

        var page = new BakedMeshPage
        {
            Positions = [1f, 2f, 3f],
            Normals = [0f, 1f, 0f, 1f, 0f, 0f, 1f],
            OutlineNormals = [42u],
            Attributes = [7u, 8u, 9u],
            Uv1 = [0.25f, 0.75f],
            ClusterVertices = [0u, 1u, 2u],
            ClusterTriangles = [0, 1, 2],
            ClusterOffsets = [0u, 3u],
        };
        var decodedPage = BakedMeshCodec.DecodePage(BakedMeshCodec.EncodePage(page));
        Assert.Equal(page.Positions, decodedPage.Positions);
        Assert.Equal(page.OutlineNormals, decodedPage.OutlineNormals);
        Assert.Equal(page.Uv1, decodedPage.Uv1);
        Assert.Equal(page.ClusterTriangles, decodedPage.ClusterTriangles);
        Assert.Equal(page.ClusterOffsets, decodedPage.ClusterOffsets);
    }

    [Fact]
    public void ViewMathMatrix4x4SpanOverloadsMatchWorkedTransforms()
    {
        float[] affine =
        [
            0f, -2f, 0f, 3f,
            2f,  0f, 0f, -4f,
            0f,  0f, 5f, 6f,
        ];
        Span<float> mat = stackalloc float[16];
        Span<float> inv = stackalloc float[16];
        Span<float> prod = stackalloc float[16];
        ViewMath.FromAffine(affine, mat);
        ViewMath.Invert(mat, inv);
        ViewMath.Multiply(mat, inv, prod);
        for (var i = 0; i < 16; i++)
            Assert.InRange(prod[i] - ViewMath.Identity4x4[i], -1e-5f, 1e-5f);

        // Verify column-major Multiply order (a * b) on non-commuting matrices.
        var persp = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI / 3f, Near = 0.2f, Far = 200f },
            1280,
            720);
        ViewMath.Multiply(persp, inv, prod);
        var pWorld = new Vector3(3f, -4f, 1f); // local (0, 0, -1) under affine
        var viaCombined = ViewMath.Project(prod, pWorld);
        var viaPersp = ViewMath.Project(persp, new Vector3(0f, 0f, -1f));
        Assert.InRange(Vector3.Distance(viaCombined, viaPersp), 0f, 1e-5f);

        Span<float> planes = stackalloc float[24];
        ViewMath.FrustumPlanes(prod, planes);
        Assert.Equal(ViewMath.FrustumPlanes(prod), planes.ToArray());
    }

    private sealed class CountingTextureResolver(IReadOnlyDictionary<string, uint> map) : ITextureHandleResolver
    {
        public int Calls { get; set; }
        public uint HandleOf(string reference)
        {
            Calls++;
            return map.TryGetValue(reference, out var h) ? h : 0u;
        }
    }

    [Fact]
    public void MaterialTableDirtySlotIncrementalPackMatchesFullPack()
    {
        var handles = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            ["icicle.texture:a"] = 11u,
            ["icicle.texture:b"] = 22u,
            ["icicle.texture:c"] = 33u,
            ["icicle.texture:b2"] = 44u,
            ["icicle.image:7"] = 77u,
        };
        var resolver = new CountingTextureResolver(handles);
        var passes = OpaqueGeometry.OpaqueGeometry.MaterialPasses;
        using var inc = new MaterialTable(BuiltInShadingModels.All, passes, resolver);

        var matA = MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>
        {
            ["baseColorTexture"] = JsonValue.Create("icicle.texture:a"),
            ["roughnessFactor"] = JsonValue.Create(0.25),
        });
        var matB = MaterialData.Create(BuiltInShadingModels.Unlit, new Dictionary<string, JsonNode?>
        {
            ["baseColorTexture"] = JsonValue.Create("icicle.texture:b"),
            ["baseColorFactor"] = MaterialSchema.Vec(0.2, 0.4, 0.6, 1.0),
        });
        var matC = MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>
        {
            ["baseColorTexture"] = JsonValue.Create("icicle.texture:c"),
            ["metallicFactor"] = JsonValue.Create(0.8),
        });

        var sA = inc.Add(matA);
        var sB = inc.Add(matB);
        var sC = inc.Add(matC);
        var initial = inc.Pack();

        // Repeated Pack with no edits does zero texture lookups and returns identical words.
        resolver.Calls = 0;
        Assert.Equal(initial, inc.Pack());
        Assert.Equal(0, resolver.Calls);

        // Same-model edit on sB only repacks sB (not sA or sC) and matches a fresh full table.
        var matBEdited = matB
            .WithParam("baseColorTexture", JsonValue.Create("icicle.texture:b2"))
            .WithParam("baseColorFactor", MaterialSchema.Vec(0.9, 0.1, 0.2, 1.0))
            with { RenderState = new RenderState { DoubleSided = true, AlphaCutoff = 0.75f } };
        inc.Set(sB, matBEdited);
        resolver.Calls = 0;
        var afterEdit = inc.Pack();
        Assert.True(resolver.Calls <= 1, $"Expected incremental repack of 1 dirty slot, saw {resolver.Calls} lookups.");

        using var fresh1 = new MaterialTable(BuiltInShadingModels.All, passes, new CountingTextureResolver(handles));
        fresh1.Add(matA);
        var fb = fresh1.Add(matB);
        fresh1.Add(matC);
        fresh1.Set(fb, matBEdited);
        Assert.Equal(fresh1.Pack(), afterEdit);

        // Remove + switch shading model triggers layout rebuild matching fresh table (including reactive image ref).
        inc.Remove(sA);
        var matAReplaced = MaterialData.Create(BuiltInShadingModels.Unlit, new Dictionary<string, JsonNode?>
        {
            ["baseColorTexture"] = JsonValue.Create("icicle.image:7"),
        });
        var sA2 = inc.Add(matAReplaced);
        Assert.Equal(sA, sA2);
        var afterSwap = inc.Pack();

        using var fresh2 = new MaterialTable(BuiltInShadingModels.All, passes, new CountingTextureResolver(handles));
        var fa = fresh2.Add(matA);
        var fb2 = fresh2.Add(matB);
        fresh2.Add(matC);
        fresh2.Set(fb2, matBEdited);
        fresh2.Remove(fa);
        fresh2.Add(matAReplaced);
        Assert.Equal(fresh2.Pack(), afterSwap);
        Assert.Equal([7], inc.Images[sA2]);
    }

    [Fact]
    public async Task ASpriteSpawnedAfterPropagationIsDrawnWhereItsParentPutsIt()
    {
        Entity? parent = null;
        var late = SystemDefinition.Define(
            "test.late_spawn",
            on: CoreSchedules.PostUpdate,
            after: [TransformPlugin.TransformSetId],
            paramsMap: new() { ["cmd"] = SystemParam.Commands() },
            run: ctx =>
            {
                if (parent is not { } holder) return;
                ctx.Commands.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 0f })),
                    CoreComponents.ChildOf.Init(("parent", holder)),
                    SpriteComponents.Sprite.Init(("size", new[] { 1f, 1f })));
            });
        await using var app = App.Create(new AppOptions(
            Plugins: [RenderAssetsPlugin.Plugin, SpritePlugin.Plugin, new PluginDefinition("test.late", register: [late])],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        var spawned = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        parent = spawned;
        app.Step(1.0 / 60.0);

        var pool = app.World.GetObjectResource<SpritePool>(SpritePool.Resource)!;
        var record = MemoryMarshal.Cast<uint, float>(pool.Records)[..SpritePool.RecordWords];
        Assert.Equal([1f, 0f, 0f, 11f, 0f, 1f, 0f, 2f, 0f, 0f, 1f, 0f], record.Slice(SpritePool.WordTransform, 12).ToArray());
    }

    [Fact]
    public async Task SpriteChunkExtractUnmasksDefaultsAndLightingReusesUnchangedBuffer()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VisibilityPlugin.Plugin, VolumePlugin.Instance, RenderAssetsPlugin.Plugin, SpritePlugin.Plugin, LightingPlugin.Plugin],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        var world = app.World;

        var pool = world.GetObjectResource<SpritePool>(SpritePool.Resource)!;
        pool.TextureSize = static handle => handle switch { 5u => (64f, 32f), 1009u => (6.4f, 3.6f), _ => (0f, 0f) };
        pool.ImageHandle = static img => img + 1000u;

        // Default rect [0,0,1,1], color [1,1,1,1], anchor [0.5,0.5] are XOR-masked in raw Chunk columns.
        var defaultSprite = world.Spawn(
            SpriteComponents.Sprite.Init(("texture", 5u)),
            SpriteComponents.Sorting.Init(("layer", 0u), ("order", 2)),
            CoreComponents.Transform.Init(("translation", new[] { 3f, 4f, 0f })));

        // Explicit overrides + image source + negative sort order.
        var customSprite = world.Spawn(
            SpriteComponents.Sprite.Init(
                ("source", "image"),
                ("image", 9u),
                ("rect", new[] { 0.25f, 0.5f, 0.5f, 0.25f }),
                ("color", new[] { 0.2f, 0.4f, 0.6f, 0.8f }),
                ("size", new[] { 12f, 20f }),
                ("anchor", new[] { 0f, 1f }),
                ("flags", 3u),
                ("material", 4u)),
            SpriteComponents.Sorting.Init(("layer", 0u), ("order", -1)));

        // Without a size of its own a Sprite is as large as the part of the image that it shows.
        var imageSprite = world.Spawn(
            SpriteComponents.Sprite.Init(("source", "image"), ("image", 9u), ("rect", new[] { 0f, 0f, 0.5f, 1f })),
            SpriteComponents.Sorting.Init(("layer", 0u), ("order", 5)));

        app.Step(1.0 / 60.0);

        var iFloats = MemoryMarshal.Cast<uint, float>(pool.Records.Slice(pool.SlotOf(imageSprite)!.Value * SpritePool.RecordWords, SpritePool.RecordWords));
        Assert.Equal([3.2f, 3.6f], iFloats.Slice(SpritePool.WordSize, 2).ToArray());

        var dSlot = pool.SlotOf(defaultSprite)!.Value;
        var dWords = pool.Records.Slice(dSlot * SpritePool.RecordWords, SpritePool.RecordWords);
        var dFloats = MemoryMarshal.Cast<uint, float>(dWords);
        Assert.Equal([1f, 1f, 1f, 1f], dFloats.Slice(SpritePool.WordColor, 4).ToArray());
        Assert.Equal([0f, 0f, 1f, 1f], dFloats.Slice(SpritePool.WordRect, 4).ToArray());
        Assert.Equal([64f, 32f], dFloats.Slice(SpritePool.WordSize, 2).ToArray());
        Assert.Equal([0.5f, 0.5f], dFloats.Slice(SpritePool.WordAnchor, 2).ToArray());
        Assert.Equal(5u, dWords[SpritePool.WordTexture]);

        var cSlot = pool.SlotOf(customSprite)!.Value;
        var cWords = pool.Records.Slice(cSlot * SpritePool.RecordWords, SpritePool.RecordWords);
        var cFloats = MemoryMarshal.Cast<uint, float>(cWords);
        Assert.Equal([0.2f, 0.4f, 0.6f, 0.8f], cFloats.Slice(SpritePool.WordColor, 4).ToArray());
        Assert.Equal([0.25f, 0.5f, 0.5f, 0.25f], cFloats.Slice(SpritePool.WordRect, 4).ToArray());
        Assert.Equal([12f, 20f], cFloats.Slice(SpritePool.WordSize, 2).ToArray());
        Assert.Equal([0f, 1f], cFloats.Slice(SpritePool.WordAnchor, 2).ToArray());
        Assert.Equal(1009u, cWords[SpritePool.WordTexture]);
        Assert.Equal(4u, cWords[SpritePool.WordMaterial]);
        Assert.Equal(3u, cWords[SpritePool.WordFlags]);
        Assert.Equal([cSlot, dSlot, pool.SlotOf(imageSprite)!.Value], pool.Sorted.Slots);

        // LightingComponents.ExtractFromWorld reuses previous Lights byte[] when light bytes match.
        world.Spawn(
            LightingComponents.PointLight.Init(("intensity", 5f), ("range", 12f)),
            CoreComponents.GlobalTransform.Init(("matrix", (float[])ViewMath.Identity3x4.Clone())));
        var first = LightingComponents.ExtractFromWorld(world);
        var second = LightingComponents.ExtractFromWorld(world, first);
        Assert.Same(first.Lights, second.Lights);
        Assert.Equal(1, second.LightCount);
    }

    [Fact]
    public void ImageCopyViewsWriteTheLayerOfTheirImageInAscendingIdOrder()
    {
        // The Texture Table places icicle.image:<id> at layer = rank of id in ascending order.
        var five = new StubTexture();
        var two = new StubTexture();
        var images = new Dictionary<int, Gpu.IGpuTexture> { [5] = five, [2] = two };
        var path = new Gpu.RenderPath("p", []);

        var views = ImageTargets.WithImageCopies([new Gpu.RenderView("a", path, five), new Gpu.RenderView("b", path, two)], images);

        var layers = views.Where(v => v.Id.StartsWith("image-", StringComparison.Ordinal))
            .ToDictionary(v => v.Id, v => v.Path.Options!["layer"]);
        Assert.Equal(1, layers["image-5"]);
        Assert.Equal(0, layers["image-2"]);
    }

    [Fact]
    public void AlphaModeBlendSchemaRoutingAdditiveBucketAndGiTransparentFlag()
    {
        // AlphaMode.Blend wire format and JSON roundtrip.
        Assert.Equal("blend", AlphaMode.Blend.ToWireName());
        Assert.Equal(AlphaMode.Blend, AlphaModeExtensions.Parse("blend"));

        // JSON Schema exposes "blend" only on ShadingModels that declare "coverage".
        foreach (var model in new[] { BuiltInShadingModels.Pbr, BuiltInShadingModels.Unlit, BuiltInShadingModels.Toon })
        {
            var schema = MaterialCodec.JsonSchemaOf(model);
            var modes = schema["properties"]!["renderState"]!["properties"]!["alphaMode"]!["enum"]!.AsArray()
                .Select(static n => n!.GetValue<string>())
                .ToArray();
            Assert.Equal(["opaque", "mask", "blend"], modes);
        }
        var posSchema = MaterialCodec.JsonSchemaOf(BuiltInShadingModels.PositionOnly);
        var posModes = posSchema["properties"]!["renderState"]!["properties"]!["alphaMode"]!["enum"]!.AsArray()
            .Select(static n => n!.GetValue<string>())
            .ToArray();
        Assert.Equal(["opaque"], posModes);

        var blendJson = new JsonObject
        {
            ["shadingModel"] = "icicle.pbr@2",
            ["renderState"] = new JsonObject
            {
                ["alphaMode"] = "blend",
                ["doubleSided"] = true,
                ["additive"] = true,
            },
        };
        var blendMat = MaterialCodec.Read(blendJson, BuiltInShadingModels.All);
        Assert.Equal(AlphaMode.Blend, blendMat.RenderState.AlphaMode);
        Assert.True(blendMat.RenderState.DoubleSided);
        Assert.True(blendMat.RenderState.Additive);
        var written = MaterialCodec.Write(blendMat, BuiltInShadingModels.All);
        Assert.Equal("blend", written["renderState"]!["alphaMode"]!.GetValue<string>());

        // DrawBucketSpec routes AlphaMode.Blend strictly to TransparentPass (slot 4) and never to slots 0..3.
        Assert.Equal(5, OpaqueGeometry.OpaqueGeometry.MaterialPasses.Count);
        Assert.Equal(AlphaModeMask.Blend, OpaqueGeometry.OpaqueGeometry.TransparentPass.AlphaModes);
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.PrepassPass, BuiltInShadingModels.Pbr, blendMat));
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.ShadowPass, BuiltInShadingModels.Pbr, blendMat));
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OpaquePass, BuiltInShadingModels.Pbr, blendMat));
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.OutlinePass, BuiltInShadingModels.Toon, MaterialData.Create(
            BuiltInShadingModels.Toon,
            new Dictionary<string, JsonNode?> { ["outlineWidthMode"] = JsonValue.Create("worldCoordinates"), ["outlineWidthFactor"] = JsonValue.Create(0.02) },
            new RenderState { AlphaMode = AlphaMode.Blend })));

        var standardBlend = blendMat with { RenderState = new RenderState { AlphaMode = AlphaMode.Blend } };
        var stdSpec = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.TransparentPass, BuiltInShadingModels.Pbr, standardBlend)!;
        Assert.Equal("icicle.transparent/icicle.pbr/blend", stdSpec.Key);
        Assert.False(stdSpec.Additive);

        var addSpec = DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.TransparentPass, BuiltInShadingModels.Pbr, blendMat)!;
        Assert.Equal("icicle.transparent/icicle.pbr/blend,doubleSided,additive", addSpec.Key);
        Assert.True(addSpec.Additive);

        // Opaque and Mask materials are excluded from TransparentPass.
        var opaqueMat = MaterialData.Create(BuiltInShadingModels.Pbr);
        var maskMat = MaterialData.Create(BuiltInShadingModels.Pbr, renderState: new RenderState { AlphaMode = AlphaMode.Mask });
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.TransparentPass, BuiltInShadingModels.Pbr, opaqueMat));
        Assert.Null(DrawBucketSpec.Of(OpaqueGeometry.OpaqueGeometry.TransparentPass, BuiltInShadingModels.Pbr, maskMat));

        // 2D Transparent2dPass accepts Opaque, Mask, and Blend.
        Assert.Equal(AlphaModeMask.All, Features.Path2dRenderer.Transparent2dPass.AlphaModes);
        Assert.NotNull(DrawBucketSpec.Of(Features.Path2dRenderer.Transparent2dPass, BuiltInShadingModels.Unlit, MaterialData.Create(BuiltInShadingModels.Unlit, renderState: new RenderState { AlphaMode = AlphaMode.Blend })));

        // MaterialTable.TakesPart and pass-slot assignment + GiMaterialTable transparent flag bit 1.
        var whiteEntry = new TextureTableEntry(0, 0, SamplerKind.LinearRepeat, new UvRect(0, 0, 1, 1), (1, 1));
        using var texTable = new TextureTable(whiteEntry);
        using var table = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, texTable);
        Assert.True(table.TakesPart(standardBlend));
        var blendSlot = table.Add(standardBlend);
        for (var p = 0; p < 4; p++)
            Assert.Null(table.DrawBucketOf(blendSlot, p));
        Assert.NotNull(table.DrawBucketOf(blendSlot, 4));

        var giOpaque = GiSurfaceMaterial.Of(opaqueMat, null);
        var giBlend = GiSurfaceMaterial.Of(standardBlend, null);
        var giUnlitBlend = GiSurfaceMaterial.Of(
            MaterialData.Create(BuiltInShadingModels.Unlit, renderState: new RenderState { AlphaMode = AlphaMode.Blend }),
            null);
        Assert.Equal(0u, giOpaque.Flags & 2u);
        Assert.Equal(2u, giBlend.Flags & 2u);
        Assert.Equal(3u, giUnlitBlend.Flags & 3u);
    }

    private sealed class StubTexture : Gpu.IGpuTexture
    {
        public string Label { get; set; } = "";
        public uint Width => 1;
        public uint Height => 1;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public Gpu.GpuTextureDimension Dimension => Gpu.GpuTextureDimension.D2;
        public Gpu.GpuTextureFormat Format => Gpu.GpuTextureFormat.Rgba8UnormSrgb;
        public Gpu.GpuTextureUsage Usage => Gpu.GpuTextureUsage.CopySrc;
        public Gpu.IGpuTextureView CreateView(Gpu.GpuTextureViewDescriptor? descriptor = null) => throw new NotSupportedException();
        public void Destroy() { }
        public void Dispose() { }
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
