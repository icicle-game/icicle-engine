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
    public void TransformMathHandles2DQuaternionShepperdDecomposeMirroringAndSingular()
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
        Vector4[] rotations =
        [
            new(0, 0, 0, 1), // trace > 0
            new(1, 0, 0, 0), // r00 largest
            new(0, 1, 0, 0), // r11 largest
            new(0, 0, 1, 0), // r22 largest
            Vector4.Normalize(new(0.2f, -0.5f, 0.3f, 0.7f)),
        ];
        var parentMat = TransformMath.GlobalMatrix(new TransformData(
            new Vector3(10, -2, 5),
            Vector4.Normalize(new Vector4(0.1f, 0.2f, 0.3f, 0.9f)),
            new Vector3(2, 3, 4)));

        foreach (var rot in rotations)
        {
            var local = new TransformData(new Vector3(-1.5f, 2.5f, 0.75f), rot, new Vector3(1.5f, 2f, 0.5f));
            var world = TransformMath.GlobalMatrix(local, parentMat);
            var recovered = TransformMath.TransformUnder(world, parentMat);
            Assert.True(recovered.HasValue);
            var recomposed = TransformMath.GlobalMatrix(recovered.Value, parentMat);
            for (var i = 0; i < 12; i++)
            {
                Assert.InRange(MathF.Abs(world[i] - recomposed[i]), 0f, 1e-4f);
            }
        }

        // Mirroring matrix gets negative scale.X.
        var mirrored = TransformMath.GlobalMatrix(new TransformData(Vector3.Zero, new Vector4(0, 0, 0, 1), new Vector3(-2, 3, 4)));
        var decompMirror = TransformMath.TransformUnder(mirrored);
        Assert.True(decompMirror.HasValue);
        Assert.True(decompMirror.Value.Scale.X < 0f);

        // Singular matrix returns None.
        var zero = new float[12];
        Assert.True(TransformMath.TransformUnder(zero).IsNone);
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
            new TransformData(new Vector3(2f, 0f, 0f), new Vector4(0, 0, 0, 1), Vector3.One),
            expectedRoots[1]);
        var actualChild = (float[])world.Get(child, CoreComponents.GlobalTransform)!["matrix"]!;
        for (var k = 0; k < 12; k++)
        {
            Assert.InRange(MathF.Abs(expectedChild[k] - actualChild[k]), 0f, 1e-5f);
        }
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
            return rb.Build();
        }

        // World A: clean allocation order with a symmetric 3-cycle + distinct derived/transient values.
        using var wA = new World(MakeReg());
        var a1 = wA.Spawn(tag.Init(("v", 1)), derived.Init(("c", 111)), mesh.Init(("h", 1u)));
        var a2 = wA.Spawn(tag.Init(("v", 1)), mesh.Init(("h", 1u)));
        var a3 = wA.Spawn(tag.Init(("v", 1)), mesh.Init(("h", 1u)));
        wA.Insert(a1, link.Init(("to", a2)));
        wA.Insert(a2, link.Init(("to", a3)));
        wA.Insert(a3, link.Init(("to", a1)));
        var siA = wA.Spawn(inst.Init());
        wA.Spawn(tag.Init(("v", 999)), CoreComponents.ChildOf.Init(("parent", siA))); // excluded descendant
        wA.InsertResource(stateRes, ("pts", 50));
        wA.InsertResource(transientRes, ("tmp", 1));

        // World B: churn entity indices/generations first, different handle number mapped to same asset ref.
        using var wB = new World(MakeReg());
        for (var i = 0; i < 7; i++)
        {
            var junk = wB.Spawn(tag.Init(("v", i)));
            wB.Despawn(junk);
        }
        var b1 = wB.Spawn(tag.Init(("v", 1)), derived.Init(("c", 999)), mesh.Init(("h", 42u)));
        var b2 = wB.Spawn(tag.Init(("v", 1)), mesh.Init(("h", 42u)));
        var b3 = wB.Spawn(tag.Init(("v", 1)), mesh.Init(("h", 42u)));
        wB.Insert(b1, link.Init(("to", b2)));
        wB.Insert(b2, link.Init(("to", b3)));
        wB.Insert(b3, link.Init(("to", b1)));
        var siB = wB.Spawn(inst.Init());
        wB.Spawn(tag.Init(("v", 12345)), CoreComponents.ChildOf.Init(("parent", siB))); // different excluded descendant
        wB.InsertResource(stateRes, ("pts", 50));
        wB.InsertResource(transientRes, ("tmp", 777));

        var hA = WorldHasher.Compute(wA, h => h == 1u ? "icicle.mesh:cube" : "");
        var hB = WorldHasher.Compute(wB, h => h == 42u ? "icicle.mesh:cube" : "");
        Assert.Equal(hA.Hash, hB.Hash);
        Assert.Equal(["game.Opaque"], hA.Uncovered);

        // Changing graph topology changes hash.
        wB.Insert(b3, link.Init(("to", b2)));
        var hB2 = WorldHasher.Compute(wB, h => h == 42u ? "icicle.mesh:cube" : "");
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
            screen.Print(new string('x', 1200), new ScreenPrintOptions { Key = "k1" });
            var first = screen.Read()[0];
            Assert.Equal(1000, first.Text.Length);
            Assert.EndsWith("…", first.Text, StringComparison.Ordinal);
            Assert.Equal(2.0, first.Remaining);

            // Keyed replace in place keeps original order.
            screen.Print("k2-v1", new ScreenPrintOptions { Key = "k2", Duration = Optional<double?>.Some(null) });
            screen.Print("k1-v2", new ScreenPrintOptions { Key = "k1" });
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
            screen.Print("oneshot", new ScreenPrintOptions { Duration = Optional<double?>.Some(0.0) });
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
}
