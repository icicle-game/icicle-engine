using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class SpatialInputAndWorldHashTests
{
    [Fact]
    public void Mulberry32MatchesReferenceTypeScriptSequenceBitForBit()
    {
        uint s0 = 0;
        double[] expected0 =
        [
            0.26642920868471265,
            0.0003297457005828619,
            0.2232720274478197,
            0.1462021479383111,
            0.46732782293111086,
        ];
        for (var i = 0; i < expected0.Length; i++)
        {
            Assert.Equal(expected0[i], Mulberry32.NextDouble(ref s0));
        }
        Assert.Equal(567894473u, s0);

        uint s42 = 42;
        double[] expected42 =
        [
            0.6011037519201636,
            0.44829055899754167,
            0.8524657934904099,
            0.6697340414393693,
            0.17481389874592423,
        ];
        for (var i = 0; i < expected42.Length; i++)
        {
            Assert.Equal(expected42[i], Mulberry32.NextDouble(ref s42));
        }
        Assert.Equal(567894515u, s42);
    }

    [Fact]
    public void TransformMathHandles2DQuaternionShepperdDecomposeAndSingular()
    {
        var t2d = TransformMath.Transform2D(3f, 4f, MathF.PI / 2f, 2f, 5f);
        Assert.Equal(3f, t2d.Translation.X);
        Assert.Equal(4f, t2d.Translation.Y);
        Assert.Equal(0f, t2d.Translation.Z);
        Assert.InRange(MathF.Abs(TransformMath.Angle2D(t2d.Rotation) - MathF.PI / 2f), 0f, 1e-6f);

        // Negated quaternion q and -q represent the same angle in [-pi, pi].
        var negQ = -t2d.Rotation;
        Assert.InRange(MathF.Abs(TransformMath.Angle2D(negQ) - MathF.PI / 2f), 0f, 1e-6f);

        // Multiply rotations: 90 deg + 90 deg around Z = 180 deg.
        var q90 = t2d.Rotation;
        var q180 = TransformMath.MultiplyRotations(q90, q90);
        Assert.InRange(MathF.Abs(MathF.Abs(TransformMath.Angle2D(q180)) - MathF.PI), 0f, 1e-5f);

        // Round-trip parent * local via GlobalMatrix + TransformUnder across all Shepperd branches.
        Quaternion[] rotations =
        [
            new(0, 0, 0, 1), // trace > 0
            new(1, 0, 0, 0), // r00 largest
            new(0, 1, 0, 0), // r11 largest
            new(0, 0, 1, 0), // r22 largest
            Quaternion.Normalize(new(0.2f, -0.5f, 0.3f, 0.7f)),
        ];
        var parentMat = TransformMath.GlobalMatrix(new Transform(
            new Vector3(10, -2, 5),
            Quaternion.Normalize(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f)),
            new Vector3(2, 3, 4)));

        foreach (var rot in rotations)
        {
            var local = new Transform(new Vector3(-1.5f, 2.5f, 0.75f), rot, new Vector3(1.5f, 2f, 0.5f));
            var world = TransformMath.GlobalMatrix(local, parentMat);
            var recovered = TransformMath.TransformUnder(world, parentMat);
            Assert.True(recovered.HasValue);
            var recomposed = TransformMath.GlobalMatrix(recovered.Value, parentMat);
            for (var i = 0; i < 12; i++)
            {
                Assert.InRange(MathF.Abs(world[i] - recomposed[i]), 0f, 1e-4f);
            }
        }

        // Singular matrix returns None.
        var zero = new float[12];
        Assert.True(TransformMath.TransformUnder(zero).IsNone);
    }

    [Theory]
    [InlineData(-2f, 3f, 4f, -1f, 1f, 1f, -2f, -2f, 3f, 4f)]
    [InlineData(2f, -3f, 4f, 1f, -1f, 1f, -2f, 2f, -3f, 4f)]
    [InlineData(2f, 3f, -4f, 1f, 1f, -1f, -2f, 2f, 3f, -4f)]
    [InlineData(-2f, -3f, -4f, -1f, -1f, -1f, -2f, -2f, -3f, -4f)]
    [InlineData(2f, 3f, 4f, 1f, -1f, 1f, 2f, -2f, -3f, 4f)]
    public void TransformUnderPutsReflectionOnXByDefaultOrKeepsGivenScaleSignsFlippingX(
        float sx, float sy, float sz,
        float signX, float signY, float signZ,
        float defaultX,
        float keptX, float keptY, float keptZ)
    {
        var parent = TransformMath.GlobalMatrix(new Transform(
            new Vector3(10, -2, 5),
            Quaternion.Normalize(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f)),
            new Vector3(2, 3, 4)));
        var local = new Transform(
            new Vector3(-1.5f, 2.5f, 0.75f),
            Quaternion.Normalize(new Quaternion(0.2f, -0.5f, 0.3f, 0.7f)),
            new Vector3(sx, sy, sz));
        var world = TransformMath.GlobalMatrix(local, parent);

        void AssertDecomposes(Optional<Transform> decomposed, Vector3 scale)
        {
            Assert.True(decomposed.HasValue);
            Assert.InRange(Vector3.Distance(decomposed.Value.Scale, scale), 0f, 1e-4f);
            var recomposed = TransformMath.GlobalMatrix(decomposed.Value, parent);
            for (var i = 0; i < 12; i++)
                Assert.InRange(MathF.Abs(world[i] - recomposed[i]), 0f, 1e-3f);
        }

        AssertDecomposes(TransformMath.TransformUnder(world, parent), new Vector3(defaultX, 3f, 4f));
        AssertDecomposes(
            TransformMath.TransformUnder(world, parent, scaleSigns: new Vector3(signX, signY, signZ)),
            new Vector3(keptX, keptY, keptZ));
    }

    [Fact]
    public void TransformUnderRejectsTinyAxesAndInfiniteBasesUnderEitherScaleConvention()
    {
        float[] tinyAxis = [1e-13f, 0f, 0f, 0f, 0f, 1e7f, 0f, 0f, 0f, 0f, 1e7f, 0f];
        Assert.True(TransformMath.TransformUnder(tinyAxis).IsNone);
        Assert.True(TransformMath.TransformUnder(tinyAxis, scaleSigns: Vector3.One).IsNone);

        float[] infiniteAxis = [float.PositiveInfinity, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f];
        Assert.True(TransformMath.TransformUnder(infiniteAxis).IsNone);
        Assert.True(TransformMath.TransformUnder(infiniteAxis, scaleSigns: Vector3.One).IsNone);
    }

    [Fact]
    public void TransformUnderRejectsANonFiniteTranslationOrAScaleBeyondFloatRange()
    {
        float[] infiniteTranslation = [1f, 0f, 0f, float.PositiveInfinity, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f];
        Assert.True(TransformMath.TransformUnder(infiniteTranslation).IsNone);
        Assert.True(TransformMath.TransformUnder(infiniteTranslation, scaleSigns: Vector3.One).IsNone);

        // Under a parent whose X axis is 1e-20 (determinant 1), a 1e30 world X axis is a 1e50 local scale.
        float[] parent = [1e-20f, 0f, 0f, 0f, 0f, 1e10f, 0f, 0f, 0f, 0f, 1e10f, 0f];
        float[] world = [1e30f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f];
        Assert.True(TransformMath.TransformUnder(world, parent).IsNone);
    }

    [Fact]
    public void TransformSimdBatchMatchesScalarGlobalMatrixAndPropagatesSubtrees()
    {
        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.GlobalTransform);
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.Transform);
        var reg = rb.Build();
        using var world = new World(reg, new WorldOptions(ChunkRows: 16));

        // Create 10 roots (covers 2 SIMD 4-wide batches + 2 scalar remainder).
        var roots = new List<Entity>();
        var expectedRoots = new List<float[]>();
        for (var i = 0; i < 10; i++)
        {
            var t = TransformMath.Transform2D(i * 1.5f, -i * 0.5f, i * 0.3f, 1f + i * 0.1f, 2f);
            roots.Add(world.Spawn(CoreComponents.Transform.Init(
                ("translation", new[] { t.Translation.X, t.Translation.Y, t.Translation.Z }),
                ("rotation", new[] { t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W }),
                ("scale", new[] { t.Scale.X, t.Scale.Y, t.Scale.Z }))));
            expectedRoots.Add(TransformMath.GlobalMatrix(t));
        }

        var child = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 2f, 0f, 0f })),
            CoreComponents.ChildOf.Init(("parent", roots[1])));

        var chunk = world.Archetypes.Single(a => a.Has(CoreComponents.Transform) && !a.Has(CoreComponents.ChildOf)).Chunks[0];
        Assert.True(chunk.TryGetColumn(CoreComponents.Transform, out var tCol));
        Assert.True(chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol));
        unsafe
        {
            fixed (float* tp = tCol.Floats, gp = gCol.Floats)
            {
                TransformMath.PlaceRootsSimd(tp, gp, chunk.Length);
            }
        }

        for (var i = 0; i < roots.Count; i++)
        {
            var actual = (float[])world.Get(roots[i], CoreComponents.GlobalTransform)!["matrix"]!;
            for (var k = 0; k < 12; k++)
            {
                Assert.Equal(expectedRoots[i][k], actual[k]);
            }
        }

        // PlaceSubtree updates root[1] and its child cleanly.
        var nodesQ = world.Query(new QuerySpec([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]));
        TransformMath.PlaceSubtree(roots[1], nodesQ, world);
        var expectedChild = TransformMath.GlobalMatrix(
            new Transform(new Vector3(2f, 0f, 0f), Quaternion.Identity, Vector3.One),
            expectedRoots[1]);
        var actualChild = (float[])world.Get(child, CoreComponents.GlobalTransform)!["matrix"]!;
        for (var k = 0; k < 12; k++)
        {
            Assert.InRange(MathF.Abs(expectedChild[k] - actualChild[k]), 0f, 1e-5f);
        }
    }

    private static void AddAssets(RegistryBuilder registry)
    {
        registry.Add("icicle.app", ResourceDefinition.Kind, AssetStore.Resource);
        registry.Add("icicle.app", AssetKindDefinition.Kind, AssetKindDefinition.DefineSync<string>("icicle.mesh", static (_, _) => ""));
    }

    /// <summary>Gives a World a store, and returns the handle that a mesh has in it which comes after some others.</summary>
    private static uint LoadMesh(World world, string reference, int after = 0)
    {
        var assets = new AssetStore(world.Registry);
        world.InsertObjectResource(AssetStore.Resource, assets);
        for (var i = 0; i < after; i++) assets.Load($"icicle.mesh:other{i}");
        return assets.Load(reference);
    }

    [Fact]
    public void WorldHashIsIndependentOfAllocationHistoryRefinesSymmetricGraphsAndExcludesDerived()
    {
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var tag = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var mesh = ComponentDefinition.Define("game.Mesh", ComponentSchema.Create(("h", FieldSchema.AssetRef("icicle.mesh"))));
        var derived = ComponentDefinition.Define("game.Cached", ComponentSchema.Create(("c", FieldSchema.I32)), derived: true);
        var inst = ComponentDefinition.DefineTag("game.Inst", sceneInstance: true);
        var uncoveredObj = ComponentDefinition.DefineObject<object>("game.Opaque");
        var stateRes = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("pts", FieldSchema.I32)));
        var transientRes = ResourceDefinition.Define("game.Scratch", ComponentSchema.Create(("tmp", FieldSchema.I32)), state: false);

        IRegistry MakeReg()
        {
            var rb = new RegistryBuilder();
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
            rb.Add("game", ComponentDefinition.Kind, link);
            rb.Add("game", ComponentDefinition.Kind, tag);
            rb.Add("game", ComponentDefinition.Kind, mesh);
            rb.Add("game", ComponentDefinition.Kind, derived);
            rb.Add("game", ComponentDefinition.Kind, inst);
            rb.Add("game", ComponentDefinition.Kind, uncoveredObj);
            rb.Add("game", ResourceDefinition.Kind, stateRes);
            rb.Add("game", ResourceDefinition.Kind, transientRes);
            AddAssets(rb);
            return rb.Build();
        }

        // World A: clean allocation order with a symmetric 3-cycle + distinct derived/transient values.
        using var wA = new World(MakeReg());
        var meshA = LoadMesh(wA, "icicle.mesh:cube");
        var a1 = wA.Spawn(tag.Init(("v", 1)), derived.Init(("c", 111)), mesh.Init(("h", meshA)));
        var a2 = wA.Spawn(tag.Init(("v", 1)), mesh.Init(("h", meshA)));
        var a3 = wA.Spawn(tag.Init(("v", 1)), mesh.Init(("h", meshA)));
        wA.Insert(a1, link.Init(("to", a2)));
        wA.Insert(a2, link.Init(("to", a3)));
        wA.Insert(a3, link.Init(("to", a1)));
        var siA = wA.Spawn(inst.Init());
        wA.Spawn(tag.Init(("v", 999)), CoreComponents.ChildOf.Init(("parent", siA))); // excluded descendant
        wA.InsertResource(stateRes, ("pts", 50));
        wA.InsertResource(transientRes, ("tmp", 1));

        // World B: churn entity indices/generations first, different handle number mapped to same asset ref.
        using var wB = new World(MakeReg());
        var meshB = LoadMesh(wB, "icicle.mesh:cube", after: 3);
        Assert.NotEqual(meshA, meshB);
        for (var i = 0; i < 7; i++)
        {
            var junk = wB.Spawn(tag.Init(("v", i)));
            wB.Despawn(junk);
        }
        var b1 = wB.Spawn(tag.Init(("v", 1)), derived.Init(("c", 999)), mesh.Init(("h", meshB)));
        var b2 = wB.Spawn(tag.Init(("v", 1)), mesh.Init(("h", meshB)));
        var b3 = wB.Spawn(tag.Init(("v", 1)), mesh.Init(("h", meshB)));
        wB.Insert(b1, link.Init(("to", b2)));
        wB.Insert(b2, link.Init(("to", b3)));
        wB.Insert(b3, link.Init(("to", b1)));
        var siB = wB.Spawn(inst.Init());
        wB.Spawn(tag.Init(("v", 12345)), CoreComponents.ChildOf.Init(("parent", siB))); // different excluded descendant
        wB.InsertResource(stateRes, ("pts", 50));
        wB.InsertResource(transientRes, ("tmp", 777));

        var hA = WorldHasher.Compute(wA);
        var hB = WorldHasher.Compute(wB);
        Assert.Equal(hA.Hash, hB.Hash);
        Assert.Equal(["game.Opaque"], hA.Uncovered);

        // Changing graph topology changes hash.
        wB.Insert(b3, link.Init(("to", b2)));
        var hB2 = WorldHasher.Compute(wB);
        Assert.NotEqual(hA.Hash, hB2.Hash);

        // Changing sibling rank changes hash.
        using var wR1 = new World(MakeReg());
        var p1 = wR1.Spawn();
        var x1 = wR1.Spawn(tag.Init(("v", 1)), CoreComponents.ChildOf.Init(("parent", p1)));
        var y1 = wR1.Spawn(tag.Init(("v", 2)), CoreComponents.ChildOf.Init(("parent", p1)));
        var hr1 = WorldHasher.Compute(wR1).Hash;
        wR1.Reorder(y1, before: x1);
        var hr2 = WorldHasher.Compute(wR1).Hash;
        Assert.NotEqual(hr1, hr2);
    }

    [Fact]
    public void ScreenMessagesEnforcesCapacityTruncationOrderAndExpiry()
    {
        var now = 1000.0;
        var screen = new ScreenState(() => now, () => false, () => false, () => { });
        using (screen)
        {
            screen.Print(new string('x', 1200), key: "k1");
            var first = screen.Read()[0];
            Assert.Equal(1000, first.Text.Length);
            Assert.EndsWith("…", first.Text, StringComparison.Ordinal);
            Assert.Equal(2.0, first.Remaining);

            // Keyed replace in place keeps original order.
            screen.Print("k2-v1", key: "k2", seconds: null);
            screen.Print("k1-v2", key: "k1");
            screen.Print("u1");
            screen.Print("u2");
            Assert.Equal(["k1-v2", "k2-v1", "u2", "u1"], screen.Read().Select(m => m.Text));

            // Eviction past 32 drops oldest unkeyed first.
            for (var i = 0; i < 35; i++) screen.Print($"msg-{i}");
            var all = screen.Read();
            Assert.Equal(32, all.Count);
            Assert.Equal("k1-v2", all[0].Text);
            Assert.Equal("k2-v1", all[1].Text);

            // Step ages timed entries; duration null stays forever.
            screen.Print("oneshot", seconds: 0);
            screen.Step(2.5);
            var after = screen.Read();
            Assert.Single(after);
            Assert.Equal("k2-v1", after[0].Text);
            Assert.Null(after[0].Remaining);
        }
    }

    [Fact]
    public void InputTrackersDeadzoneAxis2dAndConsumedReleasePreventStuckKeys()
    {
        var held = new HeldInputTracker();
        Assert.False(held.Track(new KeyInputEvent("main", KeyPhase.Up, "KeyW", "w")));
        Assert.True(held.Track(new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w")));
        var lifted = held.Release("main");
        Assert.Single(lifted);
        Assert.Equal(KeyPhase.Up, ((KeyInputEvent)lifted[0]).Phase);

        // Composite struct keys never collide across embedded NUL boundaries or windows.
        Assert.True(held.Track(new KeyInputEvent("a\0b", KeyPhase.Down, "c", "c")));
        Assert.False(held.Track(new KeyInputEvent("a", KeyPhase.Up, "b\0c", "c")));
        Assert.True(held.Track(new KeyInputEvent("a", KeyPhase.Down, "b\0c", "c")));
        Assert.Single(held.Release("a\0b"));
        Assert.Single(held.Release("a"));
        Assert.True(held.Track(new PointerInputEvent("win1", PointerPhase.Down, 7, 1, 2, 0, 1)));
        Assert.False(held.Track(new PointerInputEvent("win2", PointerPhase.Up, 7, 1, 2, 0, 0)));
        Assert.True(held.Track(new PointerInputEvent("win1", PointerPhase.Move, 7, 5, 6, 0, 1)));
        var cancelled = held.Release("win1");
        Assert.Single(cancelled);
        Assert.Equal(5, ((PointerInputEvent)cancelled[0]).X);

        var gpTracker = new GamepadTracker(axisEpsilon: 0.01f);
        Assert.Single(gpTracker.Diff("main", [new GamepadPollState(0, GamepadButton.A, [0.5f, 0, 0, 0, 0, 0])]));
        Assert.Empty(gpTracker.Diff("main", [new GamepadPollState(0, GamepadButton.A, [0.505f, 0, 0, 0, 0, 0])]));
        Assert.Single(gpTracker.Diff("main", [])); // disconnect

        var queue = new HostInputQueue();
        var frame = new InputFrameStore(queue);
        var actions = new InputActionsStore();
        actions.Bind("moveX", [
            new KeyBinding("KeyD", 1.0),
            new KeyBinding("KeyA", -1.0),
            new GamepadAxisBinding(GamepadAxis.LeftX, Deadzone: 0.15),
        ]);
        actions.Bind("moveY", [new KeyBinding("KeyW", 1.0)]);
        actions.BindAxis2d("move", new Axis2dBinding("moveX", "moveY", Normalize: true));

        var state = new InputStateStore();
        queue.Push(
            new KeyInputEvent("main", KeyPhase.Down, "KeyD", "d"),
            new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"));
        frame.Step();
        state.Step(frame, actions);
        Assert.True(state.IsPressed("moveX"));
        Assert.True(state.JustPressed("moveX"));
        var (ax, ay) = state.Axis2d("move");
        Assert.InRange(Math.Abs(double.Hypot(ax, ay) - 1.0), 0, 1e-9);

        // Consumed key up STILL releases to prevent stuck keys!
        queue.Push(new KeyInputEvent("main", KeyPhase.Up, "KeyD", "d"));
        frame.Step();
        frame.Consume(0);
        state.Step(frame, actions);
        Assert.False(state.IsKeyDown("KeyD"));
        Assert.True(state.JustReleased("moveX"));

        // Gamepad deadzone 0.15..0.95 clamping & linear remap.
        queue.Push(new GamepadInputEvent("main", 0, true, GamepadButton.None, [0.10f, 0, 0, 0, 0, 0]));
        frame.Step();
        state.Step(frame, actions);
        Assert.Equal(0.0, state.ActionValue("moveX"));

        queue.Push(new GamepadInputEvent("main", 0, true, GamepadButton.None, [0.575f, 0, 0, 0, 0, 0]));
        frame.Step();
        state.Step(frame, actions);
        Assert.InRange(Math.Abs(state.ActionValue("moveX") - 0.5), 0, 1e-6);
    }

    [Fact]
    public void UpscaleMathComputesResolutionsMipBiasAndHaltonJitter()
    {
        var rec = UpscaleMath.QueryDefaultResolution(new UpscaleResolutionQuery(1920, 1080, UpscaleQuality.Quality), UpscaleKind.Tsr);
        Assert.Equal(1280, rec.RenderWidth);
        Assert.Equal(720, rec.RenderHeight);
        Assert.Equal(18, rec.JitterPhaseCount);
        Assert.True(rec.RecommendedMipBias < -1.0);

        var xessBias = UpscaleMath.RecommendedMipBias(1280, 1920, UpscaleKind.Xess);
        Assert.InRange(Math.Abs(xessBias - (-Math.Log2(1.5))), 0, 1e-9);

        var (jx, jy) = UpscaleMath.HaltonJitterPx(0, 8);
        Assert.Equal(0.0, jx); // sample 1: halton(1,2)=0.5 -> 0
        Assert.InRange(Math.Abs(jy - (1.0 / 3.0 - 0.5)), 0, 1e-9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectionJitterMovesProjectedPointsByTheReportedPixels(bool orthographic)
    {
        // Column-major reversed-Z matrices as produced for a 100x100 view (near 0.1, far 100).
        float[] proj = orthographic
            ? [0.2f, 0, 0, 0, 0, 0.2f, 0, 0, 0, 0, 1f / 99.9f, 0, 0, 0, 100f / 99.9f, 1f]
            : [1.5f, 0, 0, 0, 0, 1.5f, 0, 0, 0, 0, 0.1f / 99.9f, -1f, 0, 0, 10f / 99.9f, 0];
        var point = new Vector4(1.3f, -0.7f, -4f, 1f);

        static Vector2 Pixel(float[] m, Vector4 p)
        {
            var x = m[0] * p.X + m[4] * p.Y + m[8] * p.Z + m[12] * p.W;
            var y = m[1] * p.X + m[5] * p.Y + m[9] * p.Z + m[13] * p.W;
            var w = m[3] * p.X + m[7] * p.Y + m[11] * p.Z + m[15] * p.W;
            return new Vector2((x / w + 1f) * 0.5f * 100f, (1f - y / w) * 0.5f * 100f);
        }

        var jittered = UpscaleMath.ApplyProjectionJitter(proj, (0.25, -0.125), (100, 100));
        var delta = Pixel(jittered, point) - Pixel(proj, point);

        Assert.InRange(delta.X, 0.25f - 1e-4f, 0.25f + 1e-4f);
        Assert.InRange(delta.Y, -0.125f - 1e-4f, -0.125f + 1e-4f);
    }

    [Fact]
    public async Task SaveStoreRoundTripsAndMigratesOldVersions()
    {
        var storage = new MemoryStorage();
        var v1 = new SaveStore<int>(storage, "demo", 1, n => JsonValue.Create(n), j => j!.GetValue<int>());
        await v1.SaveAsync("slot1", 10);

        var v2 = new SaveStore<string>(
            storage,
            "demo",
            2,
            s => JsonValue.Create(s),
            j => j!.GetValue<string>(),
            migrate: (from, raw) => $"v{from}:{raw!.GetValue<int>() * 2}");
        var loaded = await v2.LoadAsync("slot1");
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Version);
        Assert.Equal("v1:20", loaded.Data);
        Assert.Equal(["slot1"], await v2.ListSlotsAsync());
    }

    [Fact]
    public void WorldHashMatchesReferenceTypeScriptDigestBitForBit()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("pts", FieldSchema.I32)));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("game", ComponentDefinition.Kind, val);
        rb.Add("game", ComponentDefinition.Kind, link);
        rb.Add("game", ResourceDefinition.Kind, score);

        using var w = new World(rb.Build());
        var a = w.Spawn(val.Init(("v", 10)));
        var b = w.Spawn(val.Init(("v", 20)), link.Init(("to", a)), CoreComponents.ChildOf.Init(("parent", a)));
        w.Insert(a, link.Init(("to", b)));
        w.InsertResource(score, ("pts", 77));

        var result = WorldHasher.Compute(w);
        Assert.Equal("da51ab5385f2c1ea", result.Hash);
        Assert.Empty(result.Uncovered);
    }

    [Fact]
    public void WorldHashMatchesReferenceDigestsAcrossComplexGraphsAndPermutations()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var pairLink = ComponentDefinition.Define("game.PairLink", ComponentSchema.Create(
            ("a", FieldSchema.EntityRef),
            ("b", FieldSchema.EntityRef)));
        var triLink = ComponentDefinition.Define("game.TriLink", ComponentSchema.Create(
            ("n0", FieldSchema.EntityRef),
            ("n1", FieldSchema.EntityRef),
            ("n2", FieldSchema.EntityRef)));
        var mesh = ComponentDefinition.Define("game.Mesh", ComponentSchema.Create(("h", FieldSchema.AssetRef("icicle.mesh"))));
        var inst = ComponentDefinition.DefineTag("game.Inst", sceneInstance: true);
        var label = ComponentDefinition.DefineObject<string>(
            "game.Label",
            serializer: new ValueSerializer<string>(s => JsonValue.Create(s), j => j?.GetValue<string>() ?? ""));
        var score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("pts", FieldSchema.I32)));
        var focus = ResourceDefinition.Define("game.Focus", ComponentSchema.Create(("target", FieldSchema.EntityRef)));

        IRegistry MakeReg()
        {
            var rb = new RegistryBuilder();
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.SceneId);
            rb.Add("game", ComponentDefinition.Kind, val);
            rb.Add("game", ComponentDefinition.Kind, link);
            rb.Add("game", ComponentDefinition.Kind, pairLink);
            rb.Add("game", ComponentDefinition.Kind, triLink);
            rb.Add("game", ComponentDefinition.Kind, mesh);
            rb.Add("game", ComponentDefinition.Kind, inst);
            rb.Add("game", ComponentDefinition.Kind, label);
            rb.Add("game", ResourceDefinition.Kind, score);
            rb.Add("game", ResourceDefinition.Kind, focus);
            AddAssets(rb);
            return rb.Build();
        }

        // 1. Empty world with state resource.
        using var wEmpty = new World(MakeReg());
        wEmpty.InsertResource(score, ("pts", 7));
        wEmpty.InsertResource(focus, ("target", Entity.None));
        var hEmpty = WorldHasher.Compute(wEmpty).Hash;

        // 2. Symmetric roots + hierarchical children + paired cyclic PeerLink rings (plus churned permutation).
        string BuildSymmetricHierarchy(bool churnAndReverse)
        {
            using var w = new World(MakeReg());
            if (churnAndReverse)
            {
                for (var j = 0; j < 23; j++)
                {
                    var dead = w.Spawn(val.Init(("v", j)));
                    w.Despawn(dead);
                }
            }
            var roots = new Entity[16];
            for (var r = 0; r < roots.Length; r++)
            {
                var logical = churnAndReverse ? roots.Length - 1 - r : r;
                roots[logical] = w.Spawn(val.Init(("v", logical >> 1)));
            }
            if (churnAndReverse)
            {
                // Restore identical root sibling order after reversed creation.
                for (var r = roots.Length - 2; r >= 0; r--)
                    w.Reorder(roots[r], before: roots[r + 1]);
            }
            for (var r = 0; r < roots.Length; r++)
            {
                var kids = new Entity[8];
                for (var k = 0; k < kids.Length; k++)
                {
                    kids[k] = w.Spawn(
                        val.Init(("v", (r & 3) * 10)),
                        CoreComponents.ChildOf.Init(("parent", roots[r])));
                }
                for (var k = 0; k < kids.Length; k += 2)
                {
                    w.Insert(kids[k], link.Init(("to", kids[k + 1])));
                    w.Insert(kids[k + 1], link.Init(("to", kids[k])));
                }
            }
            w.InsertResource(focus, ("target", roots[0]));
            var h1 = WorldHasher.Compute(w).Hash;
            var h2 = WorldHasher.Compute(w).Hash;
            Assert.Equal(h1, h2);
            return h1;
        }
        var hSymA = BuildSymmetricHierarchy(churnAndReverse: false);
        var hSymB = BuildSymmetricHierarchy(churnAndReverse: true);
        Assert.Equal(hSymA, hSymB);

        // 3. 1-WL equivalent graphs: C3+C3 vs C6 (with 2-leaf PairLink bidirectional cycle edges).
        string BuildCycleGraph(int[][] adj, bool churn)
        {
            using var w = new World(MakeReg());
            w.InsertResource(focus, ("target", Entity.None));
            if (churn)
            {
                for (var j = 0; j < 11; j++)
                {
                    var d = w.Spawn();
                    w.Despawn(d);
                }
            }
            var nodes = new Entity[adj.Length];
            for (var i = 0; i < adj.Length; i++) nodes[i] = w.Spawn(val.Init(("v", 1)));
            for (var i = 0; i < adj.Length; i++)
                w.Insert(nodes[i], pairLink.Init(("a", nodes[adj[i][0]]), ("b", nodes[adj[i][1]])));
            return WorldHasher.Compute(w).Hash;
        }
        var hTwoTriangles = BuildCycleGraph([[1, 2], [2, 0], [0, 1], [4, 5], [5, 3], [3, 4]], churn: false);
        var hTwoTrianglesChurn = BuildCycleGraph([[1, 2], [2, 0], [0, 1], [4, 5], [5, 3], [3, 4]], churn: true);
        var hHexagon = BuildCycleGraph([[1, 5], [2, 0], [3, 1], [4, 2], [5, 3], [0, 4]], churn: false);
        Assert.Equal(hTwoTriangles, hTwoTrianglesChurn);
        Assert.NotEqual(hTwoTriangles, hHexagon);

        // 4. Asymmetric 3-regular 1-WL-uniform Frucht graph (12 vertices, trivial automorphism group).
        int[][] fruchtEdges =
        [
            [1, 6, 7],
            [0, 2, 7],
            [1, 3, 8],
            [2, 4, 9],
            [3, 5, 9],
            [4, 6, 10],
            [5, 0, 10],
            [0, 1, 11],
            [2, 9, 11],
            [3, 4, 8],
            [5, 6, 11],
            [7, 8, 10],
        ];
        using var wFrucht = new World(MakeReg());
        wFrucht.InsertResource(focus, ("target", Entity.None));
        var fNodes = new Entity[fruchtEdges.Length];
        for (var i = 0; i < fruchtEdges.Length; i++) fNodes[i] = wFrucht.Spawn(val.Init(("v", 5)));
        for (var i = 0; i < fruchtEdges.Length; i++)
        {
            wFrucht.Insert(fNodes[i], triLink.Init(
                ("n0", fNodes[fruchtEdges[i][0]]),
                ("n1", fNodes[fruchtEdges[i][1]]),
                ("n2", fNodes[fruchtEdges[i][2]])));
        }
        var hFrucht = WorldHasher.Compute(wFrucht).Hash;

        // 5. 4-level hierarchy with identical values across levels + sparse cross-links (triggers multi-wave & partial splits).
        using var wMultiWave = new World(MakeReg());
        wMultiWave.InsertResource(focus, ("target", Entity.None));
        var d3Nodes = new List<Entity>();
        for (var r = 0; r < 6; r++)
        {
            var root = wMultiWave.Spawn(val.Init(("v", 1)));
            for (var c1 = 0; c1 < 3; c1++)
            {
                var n1 = wMultiWave.Spawn(val.Init(("v", 2)), CoreComponents.ChildOf.Init(("parent", root)));
                for (var c2 = 0; c2 < 3; c2++)
                {
                    var n2 = wMultiWave.Spawn(val.Init(("v", 3)), CoreComponents.ChildOf.Init(("parent", n1)));
                    for (var c3 = 0; c3 < 2; c3++)
                    {
                        var n3 = wMultiWave.Spawn(val.Init(("v", 4)), CoreComponents.ChildOf.Init(("parent", n2)));
                        d3Nodes.Add(n3);
                    }
                }
            }
        }
        // Sparse cross-links touching single and small subsets of otherwise identical deep classes.
        wMultiWave.Insert(d3Nodes[0], pairLink.Init(("a", d3Nodes[17]), ("b", d3Nodes[35])));
        wMultiWave.Insert(d3Nodes[5], link.Init(("to", d3Nodes[0])));
        wMultiWave.Insert(d3Nodes[17], link.Init(("to", d3Nodes[17]))); // self-loop
        var hMultiWave = WorldHasher.Compute(wMultiWave).Hash;

        // 6. Deep hierarchy + sibling reorder + SceneInstance exclusion + self-loop + dead ref + Object component + Resource EntityRef + AssetRef.
        using var wDeep = new World(MakeReg());
        var deadRef = wDeep.Spawn(val.Init(("v", 999)));
        wDeep.Despawn(deadRef);
        var chainRoot = wDeep.Spawn(val.Init(("v", 0)), label.Init("root"), mesh.Init(("h", 1u)));
        var cur = chainRoot;
        for (var depth = 1; depth <= 64; depth++)
        {
            cur = wDeep.Spawn(
                val.Init(("v", depth)),
                CoreComponents.ChildOf.Init(("parent", cur)));
        }
        // Self-loop + dead ref + Entity.None + SceneInstance subtree.
        wDeep.Insert(cur, pairLink.Init(("a", cur), ("b", deadRef)));
        wDeep.Insert(chainRoot, pairLink.Init(("a", Entity.None), ("b", cur)));
        var sibA = wDeep.Spawn(val.Init(("v", 100)), CoreComponents.ChildOf.Init(("parent", chainRoot)));
        var sibB = wDeep.Spawn(val.Init(("v", 200)), CoreComponents.ChildOf.Init(("parent", chainRoot)));
        wDeep.Reorder(sibB, before: sibA);
        var excludedParent = wDeep.Spawn(inst.Init(), CoreComponents.ChildOf.Init(("parent", chainRoot)));
        wDeep.Spawn(val.Init(("v", 777)), CoreComponents.ChildOf.Init(("parent", excludedParent)));
        wDeep.InsertResource(score, ("pts", 42));
        wDeep.InsertResource(focus, ("target", cur));
        Assert.Throws<InvalidOperationException>(() => WorldHasher.Compute(wDeep));
        Assert.Equal(1u, LoadMesh(wDeep, "icicle.mesh:deep"));
        var hDeep = WorldHasher.Compute(wDeep).Hash;
        var detail = SceneCodec.GetWorldDetail(wFrucht);
        Assert.Equal(12, detail.Entities.Count);

        Assert.Equal("726cf199fa6679e1", hEmpty);
        Assert.Equal("868814a053ed0c2e", hSymA);
        Assert.Equal("5bd8f561ddcf4ab5", hTwoTriangles);
        Assert.Equal("69716d81fa27ed75", hHexagon);
        Assert.Equal("a13a7836b4ae967a", hFrucht);
        Assert.Equal("09c5b4eaa71522ab", hMultiWave);
        Assert.Equal("1ea48db537f52eaa", hDeep);
        Assert.Equal("667671bcd12f3441", detail.Entities[0].Hash);
        Assert.Equal("b06c76455c35efff", detail.Entities[^1].Hash);
    }

    [Fact]
    public async Task WorldsAreHashedWithinOneAnotherAndOnSeveralThreads()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var mesh = ComponentDefinition.Define("game.Mesh", ComponentSchema.Create(("h", FieldSchema.AssetRef("icicle.mesh"))));
        Action? whileSaving = null;
        var label = ComponentDefinition.DefineObject<string>("game.Label", serializer: new ValueSerializer<string>(
            text =>
            {
                whileSaving?.Invoke();
                return JsonValue.Create(text);
            },
            static node => node!.GetValue<string>()));

        IRegistry MakeReg()
        {
            var rb = new RegistryBuilder();
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
            rb.Add("game", ComponentDefinition.Kind, label);
            rb.Add("game", ComponentDefinition.Kind, val);
            rb.Add("game", ComponentDefinition.Kind, link);
            rb.Add("game", ComponentDefinition.Kind, mesh);
            AddAssets(rb);
            return rb.Build();
        }

        using var wOuter = new World(MakeReg());
        var o1 = wOuter.Spawn(val.Init(("v", 1)), label.Init("outer"), mesh.Init(("h", LoadMesh(wOuter, "icicle.mesh:outer"))));
        var o2 = wOuter.Spawn(val.Init(("v", 2)), link.Init(("to", o1)), CoreComponents.ChildOf.Init(("parent", o1)));
        wOuter.Insert(o1, link.Init(("to", o2)));

        using var wInner = new World(MakeReg());
        var i1 = wInner.Spawn(val.Init(("v", 33)));
        var i2 = wInner.Spawn(val.Init(("v", 44)), link.Init(("to", i1)));
        wInner.Insert(i1, link.Init(("to", i2)));

        var expectedOuter = WorldHasher.Compute(wOuter).Hash;
        var expectedInner = WorldHasher.Compute(wInner).Hash;

        string? observedInner = null;
        whileSaving = () => observedInner = WorldHasher.Compute(wInner).Hash;
        Assert.Equal(expectedOuter, WorldHasher.Compute(wOuter).Hash);
        Assert.Equal(expectedInner, observedInner);
        whileSaving = null;

        // Concurrent hashing of two distinct worlds across threads.
        using var barrier = new Barrier(2);
        var t1 = Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var iter = 0; iter < 32; iter++)
            {
                Assert.Equal(expectedOuter, WorldHasher.Compute(wOuter).Hash);
            }
        });
        var t2 = Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var iter = 0; iter < 32; iter++)
            {
                Assert.Equal(expectedInner, WorldHasher.Compute(wInner).Hash);
            }
        });
        await Task.WhenAll(t1, t2);
    }
}

[CollectionDefinition(nameof(WorldHashAllocationTests), DisableParallelization = true)]
public sealed class WorldHashAllocationCollection;

// Runs alone: every GC that another test triggers during a batch ends this thread's 8 KiB allocation context, and
// the whole context counts as allocated by this thread.
[Collection(nameof(WorldHashAllocationTests))]
public sealed class WorldHashAllocationTests
{
    [Fact]
    public void WorldHashComputeAllocatesNearZeroInSteadyState()
    {
        var pos = ComponentDefinition.Define("game.Pos", ComponentSchema.Create(
            ("x", FieldSchema.F32), ("y", FieldSchema.F32), ("z", FieldSchema.F32), ("w", FieldSchema.F32)));
        var peer = ComponentDefinition.Define("game.Peer", ComponentSchema.Create(("target", FieldSchema.EntityRef)));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("game", ComponentDefinition.Kind, pos);
        rb.Add("game", ComponentDefinition.Kind, peer);
        using var world = new World(rb.Build());

        const int rootCount = 128;
        const int childrenPerRoot = 15; // 128 * 16 = 2,048 entities
        var roots = new Entity[rootCount];
        for (var r = 0; r < rootCount; r++)
        {
            roots[r] = world.Spawn(pos.Init(("x", (float)(r >> 1)), ("y", 0f), ("z", -(float)(r >> 1)), ("w", 1f)));
        }
        var kids = new Entity[childrenPerRoot];
        for (var r = 0; r < rootCount; r++)
        {
            var sym = (r & 7) * 0.5f;
            for (var k = 0; k < childrenPerRoot; k++)
            {
                kids[k] = world.Spawn(
                    pos.Init(("x", sym), ("y", 1f), ("z", sym), ("w", 1f)),
                    peer.Init(),
                    CoreComponents.ChildOf.Init(("parent", roots[r])));
            }
            for (var k = 0; k + 1 < childrenPerRoot; k += 2)
            {
                world.Insert(kids[k], peer.Init(("target", kids[k + 1])));
                world.Insert(kids[k + 1], peer.Init(("target", kids[k])));
            }
        }

        var expected = WorldHasher.Compute(world).Hash;
        Assert.Equal("109632868b24b9e8", expected);

        // The mean of a batch, so an allocation made only on some calls counts too.
        const int iterations = 32;
        var allocated = Allocations.Measure(() =>
        {
            for (var iter = 0; iter < iterations; iter++)
                Assert.Equal(expected, WorldHasher.Compute(world).Hash);
        });
        var bytesPerCall = allocated / (double)iterations;
        Assert.True(bytesPerCall < 1024.0, $"Expected steady-state WorldHasher.Compute allocation < 1024 B/call, got {bytesPerCall:F1} B/call ({allocated} B over {iterations} calls).");
    }
}
