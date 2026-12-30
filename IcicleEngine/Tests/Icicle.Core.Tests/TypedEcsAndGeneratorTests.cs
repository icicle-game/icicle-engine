using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

[IcicleComponent("test.Mover", Version = 2, Track = true)]
public partial struct TestMover
{
    public Vector3 Velocity = new(1f, 2f, 3f);

    [IcicleField(Min = 0.0, Max = 100.0, Animatable = true)]
    public float Speed = 5.5f;

    public double Precise = 12.25;

    public int SignedCount = -7;

    public uint UnsignedCount = 9u;

    public bool Active = true;

    public byte Layer = 42;

    public Entity Target = Entity.None;

    [IcicleField(AssetKind = "icicle.mesh")]
    public AssetHandle Mesh;

    public Vector2 Offset2D = new(0.5f, -0.5f);

    public Vector4 Tint = new(1f, 0f, 0f, 1f);

    [IcicleField(Rotation = true)]
    public Quaternion Facing = Quaternion.Identity;

    public Matrix4x4 LocalMatrix;
}

[IcicleComponent("test.Scalar")]
public partial struct TestScalar
{
    public float Value;
}

[IcicleComponent("test.Reversed")]
[StructLayout(LayoutKind.Explicit)]
public partial struct TestReversed
{
    [FieldOffset(4)] public int First;
    [FieldOffset(0)] public int Second;
}

[IcicleComponent("test.Follows")]
public partial struct TestFollows
{
    public Entity Target;
    public float Distance;
    public PairOfEntities Others;
}

[InlineArray(2)]
public struct PairOfEntities
{
    private Entity _first;
}

public sealed class TypedEcsAndGeneratorTests
{
    [Fact]
    public void AnEntityFieldNobodySetIsNone()
    {
        using var world = new World(BuildRegistry(TestFollows.Definition));
        var first = world.Spawn();
        var typed = world.Spawn(new TestFollows { Distance = 2f });
        var named = world.Spawn(TestFollows.Definition.Init(("distance", 2f)));

        foreach (var entity in (Entity[])[typed, named])
        {
            var read = world.Get<TestFollows>(entity);
            Assert.True(read.Target.IsNone);
            Assert.True(read.Others[0].IsNone && read.Others[1].IsNone);
            Assert.Equal(2f, read.Distance);
        }
        Assert.Equal(world.GetRawWords(named, TestFollows.Definition).ToArray(), world.GetRawWords(typed, TestFollows.Definition).ToArray());
        world.Set(typed, new TestFollows { Target = first });
        Assert.Equal(first, world.Get<TestFollows>(typed).Target);
    }

    [Fact]
    public void AColumnFieldOfFourFloatsReadsAsAQuaternion()
    {
        var facing = TestMover.Definition.Schema.Column<Quaternion>("facing");
        var words = new uint[TestMover.Definition.Schema.StrideWords];
        Assert.Equal(Quaternion.Identity, facing.Read(words, 0));
        facing.Write(words, 0, new Quaternion(0.5f, 0.5f, 0.5f, 0.5f));
        Assert.Equal(new Quaternion(0.5f, 0.5f, 0.5f, 0.5f), facing.Read(words, 0));
    }

    private static IRegistry BuildRegistry(params IDefinedEntry[] entries)
    {
        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        foreach (var e in entries)
        {
            switch (e)
            {
                case ComponentDefinition c:
                    rb.Add(c.Id.StartsWith("icicle.", StringComparison.Ordinal) ? "icicle.app" : "test", ComponentDefinition.Kind, c);
                    break;
                case ResourceDefinition r:
                    rb.Add(r.Id.StartsWith("icicle.", StringComparison.Ordinal) ? "icicle.app" : "test", ResourceDefinition.Kind, r);
                    break;
                case MessageDefinition m:
                    rb.Add(m.Id.StartsWith("icicle.", StringComparison.Ordinal) ? "icicle.app" : "test", MessageDefinition.Kind, m);
                    break;
            }
        }
        return rb.Build();
    }

    [Fact]
    public void GeneratedComponentAppliesXorDefaultsAndRoundTripsTypedAndUntyped()
    {
        var reg = BuildRegistry(TestMover.Definition);
        using var world = new World(reg);

        Assert.Equal("test.Mover", TestMover.Definition.Id);
        Assert.Equal(2, TestMover.Definition.Version);
        Assert.True(TestMover.Definition.Track);
        Assert.True(TestMover.Definition.HasDefaultMask);

        // Default-spawned entity decodes XOR default masks cleanly with zero leaked mask bits.
        var e = world.Spawn(TestMover.Definition.Init());
        Assert.True(world.TryGet(e, TestMover.Definition, out var def));
        Assert.Equal(new Vector3(1f, 2f, 3f), def.Velocity);
        Assert.Equal(5.5f, def.Speed);
        Assert.Equal(12.25, def.Precise);
        Assert.Equal(-7, def.SignedCount);
        Assert.Equal(9u, def.UnsignedCount);
        Assert.True(def.Active);
        Assert.Equal((byte)42, def.Layer);
        Assert.Equal(Entity.None, def.Target);
        Assert.Equal(AssetHandle.None, def.Mesh);
        Assert.Equal(new Vector2(0.5f, -0.5f), def.Offset2D);
        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), def.Tint);
        Assert.Equal(Quaternion.Identity, def.Facing);
        Assert.Equal(default, def.LocalMatrix);

        // Typed Set -> ColumnView.Get -> untyped Dictionary World.Get round-trip.
        var target = world.Spawn();
        var matrix = new Matrix4x4(
            1, 2, 3, 4,
            5, 6, 7, 8,
            9, 10, 11, 12,
            13, 14, 15, 16);
        var updated = new TestMover
        {
            Velocity = new Vector3(-3f, 4f, 5f),
            Speed = 20.25f,
            Precise = Math.PI,
            SignedCount = 123,
            UnsignedCount = 456u,
            Active = false,
            Layer = 7,
            Target = target,
            Mesh = new AssetHandle(11u),
            Offset2D = new Vector2(3f, 4f),
            Tint = new Vector4(0.1f, 0.2f, 0.3f, 0.4f),
            Facing = new Quaternion(0f, 0.70710677f, 0f, 0.70710677f),
            LocalMatrix = matrix,
        };
        world.Set(e, TestMover.Definition, in updated);

        Assert.True(world.TryGet(e, TestMover.Definition, out var readBack));
        Assert.Equal(updated, readBack);

        // Untyped dictionary and JSON encoding agree with typed storage.
        var dict = world.Get(e, TestMover.Definition)!;
        Assert.Equal(20.25f, (float)dict["speed"]!);
        Assert.Equal(Math.PI, (double)dict["precise"]!);
        Assert.False((bool)dict["active"]!);
        Assert.Equal(7u, (uint)dict["layer"]!);
        Assert.Equal(target, (Entity)dict["target"]!);
        Assert.Equal(11u, (uint)dict["mesh"]!);

        dict["mesh"] = 0u;
        var json = (JsonObject)ValueCodec.EncodeComponent(world, TestMover.Definition, dict, ValueCodec.EncodeEntityId)!;
        Assert.Equal(Math.PI, json["precise"]!.GetValue<double>());
        Assert.False(json["active"]!.GetValue<bool>());
        Assert.Equal(7u, json["layer"]!.GetValue<uint>());

        // TOML round-trip compatibility for generated schema.
        var tomlText = TomlEmitter.Emit(new JsonObject
        {
            ["speed"] = json["speed"]!.DeepClone(),
            ["precise"] = json["precise"]!.DeepClone(),
            ["signedCount"] = json["signedCount"]!.DeepClone(),
            ["active"] = json["active"]!.DeepClone(),
            ["layer"] = json["layer"]!.DeepClone(),
        });
        var parsedToml = TomlParser.Parse(tomlText);
        Assert.Equal(20.25, parsedToml["speed"]!.GetValue<double>(), 4);
        Assert.Equal(Math.PI, parsedToml["precise"]!.GetValue<double>(), 12);
        Assert.Equal(123L, parsedToml["signedCount"]!.GetValue<long>());
        Assert.False(parsedToml["active"]!.GetValue<bool>());
        Assert.Equal(7L, parsedToml["layer"]!.GetValue<long>());

        // ColumnView rejects AsSpan<T> on XOR-masked components to prevent mask leakage.
        var chunk = world.Archetypes.Single(a => a.Has(TestMover.Definition)).Chunks[0];
        Assert.True(chunk.TryGetColumn(TestMover.Definition, out var col));
        Assert.Throws<InvalidOperationException>(() => col.AsSpan<TestMover>());
        Assert.Equal(updated, col.Get<TestMover>(0));

        // JSON Schema preserves Min/Max bounds and defaults.
        var schema = TestMover.Definition.ToJsonSchema();
        var speedProp = (JsonObject)schema["properties"]!["speed"]!;
        Assert.Equal(0.0, speedProp["minimum"]!.GetValue<double>());
        Assert.Equal(100.0, speedProp["maximum"]!.GetValue<double>());
        Assert.Equal(5.5, speedProp["default"]!.GetValue<double>());
    }

    [Fact]
    public void GeneratedColumnRejectsDirectAccessWhenFieldOffsetsDifferDespiteEqualSize()
    {
        var component = TestReversed.Definition;
        using var world = new World(BuildRegistry(component));
        var value = new TestReversed { First = 3, Second = 7 };
        world.Spawn(component, value);
        var chunk = world.Archetypes.Single(a => a.Has(component)).Chunks[0];
        Assert.True(chunk.TryGetColumn(component, out var column));
        Assert.Equal(value, column.Get<TestReversed>(0));
        Assert.Throws<InvalidOperationException>(() => column.AsSpan<TestReversed>());
        Assert.Throws<InvalidOperationException>(() => column.GetRef<TestReversed>(0));
    }

    [Fact]
    public void TypedSpawnCommandsSetAsSpanAndTypedResourcesMessagesWork()
    {
        var scoreRes = ResourceDefinition.Define<float>("test.Score", ComponentSchema.Create(("v", FieldSchema.F32.Default(10f))));
        var safeObjRes = ResourceDefinition.DefineObject<string>("test.SafeCfg", state: false, threadSafe: true);
        var pingMsg = MessageDefinition.Define<int>("test.Ping", ComponentSchema.Create(("n", FieldSchema.I32)));
        var labelComp = ComponentDefinition.DefineObject<string>("test.Label");

        var reg = BuildRegistry(TestScalar.Definition, TestMover.Definition, labelComp, scoreRes, safeObjRes, pingMsg);
        using var world = new World(reg);

        Assert.True(safeObjRes.ThreadSafe);
        Assert.Equal(10f, world.GetResource(scoreRes));
        world.SetResource(scoreRes, 42.5f);
        Assert.Equal(42.5f, world.GetResource(scoreRes));

        world.InsertObjectResource(safeObjRes, "ok");
        Assert.Equal("ok", world.GetObjectResource(safeObjRes));

        // Direct zero-boxing Spawn<T> and zero-mask AsSpan<T>.
        var s = world.Spawn(TestScalar.Definition, new TestScalar { Value = 3.5f });
        var chunk = world.Archetypes.Single(a => a.Has(TestScalar.Definition)).Chunks[0];
        Assert.True(chunk.TryGetColumn(TestScalar.Definition, out var col));
        var span = col.AsSpan<TestScalar>();
        Assert.Equal(3.5f, span[0].Value);
        span[0] = new TestScalar { Value = 9.25f };
        Assert.True(world.TryGet(s, TestScalar.Definition, out var sVal));
        Assert.Equal(9.25f, sVal.Value);

        // Commands.Set<T> resolves temporary Entity references cleanly on replay.
        var cmds = new Commands();
        var t0 = cmds.Spawn();
        var t1 = cmds.Spawn();
        cmds.Set(t1, TestMover.Definition, new TestMover { Target = t0, Speed = 77f, Active = true });
        cmds.Replay(world);

        var alive = world.Roots().Where(e => world.TryGet(e, TestMover.Definition, out _)).Single();
        Assert.True(world.TryGet(alive, TestMover.Definition, out var moved));
        Assert.False(moved.Target.IsNone);
        Assert.False(moved.Target.IsTemporary);
        Assert.True(world.Alive(moved.Target));
        Assert.Equal(77f, moved.Speed);
        Assert.True(moved.Active);

        // Typed MessageStore.Write<T> + Read<T> and dynamic Read compatibility.
        world.Messages.Write(pingMsg, 99);
        var (first, end) = world.Messages.Live(pingMsg);
        var typedValues = new List<int>();
        foreach (var v in world.Messages.Read(pingMsg, first, end)) typedValues.Add(v);
        Assert.Equal([99], typedValues);
        var read = world.Messages.Read((MessageDefinition)pingMsg, first, end).Single();
        Assert.Equal(99, (int)read["n"]!);
    }

    private readonly record struct Speeds(float Walk, uint Gears, float Wind);

    [Fact]
    public async Task ASystemReadsAndWritesAPlainResourceAsItsValue()
    {
        var speeds = ResourceDefinition.Define<Speeds>("test.Speeds", ComponentSchema.Create(
            ("walk", FieldSchema.F32.Default(1.5f)), ("gears", FieldSchema.U32.Default(5u)), ("wind", FieldSchema.F32.Default(-2f))));
        var untyped = ResourceDefinition.Define("test.Untyped", ComponentSchema.Create(("n", FieldSchema.U32)));
        var crate = ComponentDefinition.Define("test.Crate", ComponentSchema.Create(
            ("materials", FieldSchema.Array(FieldSchema.AssetRef("icicle.scene"), 2)), ("sizes", FieldSchema.Array(FieldSchema.F32, 2).Default(new[] { 1f, 2f }))));
        List<Speeds> read = [];
        var allocated = -1L;
        var system = SystemDefinition.Define(
            "test.read",
            on: CoreSchedules.Update,
            paramsMap: new()
            {
                ["speeds"] = SystemParam.ResMut(speeds),
                ["untyped"] = SystemParam.Res(untyped),
                ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
                ["crates"] = SystemParam.Query([QueryTerm.Read(crate)]),
            },
            run: ctx =>
            {
                read.Add(ctx.Resource<Speeds>("speeds"));
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 100; i++) _ = ctx.Resource<Speeds>("speeds");
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Contains("\"test.Speeds\" does not hold a Single", Assert.Throws<InvalidOperationException>(() => ctx.Resource<float>("speeds")).Message);
                Assert.Contains("\"test.Untyped\" does not hold a UInt32", Assert.Throws<InvalidOperationException>(() => ctx.Resource<uint>("untyped")).Message);

                ctx.SetResource("speeds", read[^1] with { Walk = read[^1].Walk * 2f });
                Assert.Contains("read-only", Assert.Throws<InvalidOperationException>(() => ctx.SetResource("fixed", new FixedTimeData(1f, 0f, 1u))).Message);
                ctx.Query("crates").ForEach((_, row) =>
                {
                    Assert.Equal([3u, 4u], row.GetField<uint[]>(crate, "materials"));
                    Assert.Equal([1f, 2f], row.GetField<float[]>(crate, "sizes"));
                });
            });
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("test", register: [speeds, untyped, crate, system])]));
        await app.StartAsync();

        app.World.Spawn(crate.Init(("materials", new object[] { 3u, 4u })));
        app.Step(0.1);
        app.Step(0.1);
        app.World.InsertResource(speeds, ("gears", 7u));
        app.Step(0.1);

        Assert.Equal([new Speeds(1.5f, 5u, -2f), new Speeds(3f, 5u, -2f), new Speeds(1.5f, 7u, -2f)], read);
        Assert.Equal(0, allocated);
    }

    private readonly record struct Place(uint Kind, Vector2 At);

    [Fact]
    public void AResourceWhoseFieldsLieElsewhereInItsTypeIsRefusedWhenDefined()
    {
        var schema = ComponentSchema.Create(("kind", FieldSchema.U32), ("at", FieldSchema.Vec2f));

        Assert.Contains("\"test.Place\"", Assert.Throws<ArgumentException>(() => ResourceDefinition.Define<Place>("test.Place", schema)).Message);
        Assert.Throws<ArgumentException>(() => ResourceDefinition.Define<Vector4>("test.Place", schema));
        Assert.Throws<ArgumentException>(() => ResourceDefinition.Define<uint>("test.Place", ComponentSchema.Create(("a", FieldSchema.F32), ("b", FieldSchema.F32))));
    }

    [Fact]
    public async Task ThreadSafeObjectResourceReadDoesNotPinSystemWhileWriteStillPins()
    {
        var safeRes = ResourceDefinition.DefineObject<object>("test.Safe", state: false, threadSafe: true);
        var unsafeRes = ResourceDefinition.DefineObject<object>("test.Unsafe", state: false, threadSafe: false);

        var readSafe = SystemDefinition.Define(
            "test.readSafe",
            static _ => { },
            paramsMap: new() { ["r"] = SystemParam.Res(safeRes), ["a"] = SystemParam.Res(AssetStore.Resource) },
            on: CoreSchedules.Update);
        var writeSafe = SystemDefinition.Define(
            "test.writeSafe",
            static _ => { },
            paramsMap: new() { ["r"] = SystemParam.ResMut(safeRes) },
            on: CoreSchedules.Update,
            after: ["test.readSafe"]);
        var readUnsafe = SystemDefinition.Define(
            "test.readUnsafe",
            static _ => { },
            paramsMap: new() { ["r"] = SystemParam.Res(unsafeRes) },
            on: CoreSchedules.Update);

        Assert.False(SystemAccess.Of(readSafe).Pinned);
        Assert.True(SystemAccess.Of(writeSafe).Pinned);
        Assert.True(SystemAccess.Of(readUnsafe).Pinned);
        Assert.True(AssetStore.Resource.ThreadSafe);
        await Task.CompletedTask;
    }

    [Fact]
    public void QuerySlicesAlignIntraChunkBoundariesToSixteenRows()
    {
        var reg = BuildRegistry(TestScalar.Definition);
        using var world = new World(reg, new WorldOptions(ChunkRows: 256));
        for (var i = 0; i < 100; i++)
            world.Spawn(TestScalar.Definition, new TestScalar { Value = i });

        var q = world.Query(new QuerySpec([QueryTerm.Read(TestScalar.Definition)]));
        var slices = q.Slices(partitions: 32);
        Assert.True(slices.Count > 1);
        Assert.Equal(100, slices.Sum(s => s.To - s.From));
        foreach (var sl in slices)
        {
            Assert.Equal(0, sl.From % Query.MinSliceRows);
            if (sl.To < sl.Chunk.Length)
                Assert.Equal(0, sl.To % Query.MinSliceRows);
        }
    }

    [Fact]
    public void Xoshiro256StarStarIsDeterministicAndPreservesSeedField()
    {
        var sA = Xoshiro256StarStar.Seed(42UL);
        var sB = Xoshiro256StarStar.Seed(42UL);
        var sC = Xoshiro256StarStar.Seed(43UL);
        for (var i = 0; i < 16; i++)
        {
            var a = Xoshiro256StarStar.NextUInt64(ref sA);
            var b = Xoshiro256StarStar.NextUInt64(ref sB);
            Assert.Equal(a, b);
        }
        Assert.NotEqual(Xoshiro256StarStar.NextUInt64(ref sA), Xoshiro256StarStar.NextUInt64(ref sC));

        var reg = BuildRegistry(CoreResources.Rng);
        using var world = new World(reg);
        Xoshiro256StarStar.SeedWorld(world, 77u);
        Assert.Equal(77u, (uint)world.GetResource(CoreResources.Rng)["state"]!);

        var expectedState = Xoshiro256StarStar.Seed(77UL);
        for (var i = 0; i < 8; i++)
        {
            var expected = Xoshiro256StarStar.NextDouble(ref expectedState);
            var actual = Xoshiro256StarStar.NextDouble(world);
            Assert.Equal(expected, actual);
            Assert.InRange(actual, 0.0, 1.0);
        }
        Assert.Equal(77u, (uint)world.GetResource(CoreResources.Rng)["state"]!);
    }

    [Fact]
    public void PlaceRootsSimdMatchesScalarBitForBitAcross8Wide4WideAndTail()
    {
        var reg = BuildRegistry(CoreComponents.GlobalTransform, CoreComponents.Transform);
        using var world = new World(reg, new WorldOptions(ChunkRows: 32));
        const int count = 15; // 8 (Vector256) + 4 (Vector128) + 3 (scalar tail)
        var entities = new Entity[count];
        var expected = new float[count][];
        for (var i = 0; i < count; i++)
        {
            var rot = Quaternion.Normalize(new Quaternion(0.1f * (i + 1), -0.2f * i, 0.15f * i, 1f));
            var td = new Transform(new Vector3(i * 1.25f, -i * 0.75f, i * 0.5f), rot, new Vector3(1f + i * 0.1f, 2f, 0.5f + i * 0.05f));
            entities[i] = world.Spawn(CoreComponents.Transform.Init(
                ("translation", new[] { td.Translation.X, td.Translation.Y, td.Translation.Z }),
                ("rotation", new[] { td.Rotation.X, td.Rotation.Y, td.Rotation.Z, td.Rotation.W }),
                ("scale", new[] { td.Scale.X, td.Scale.Y, td.Scale.Z })));
            expected[i] = TransformMath.GlobalMatrix(td);
        }

        var chunk = world.Archetypes.Single(a => a.Has(CoreComponents.Transform)).Chunks[0];
        Assert.True(chunk.TryGetColumn(CoreComponents.Transform, out var tCol));
        Assert.True(chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol));
        unsafe
        {
            fixed (float* tp = tCol.Floats, gp = gCol.Floats)
            {
                TransformMath.PlaceRootsSimd(tp, gp, count);
            }
        }

        for (var i = 0; i < count; i++)
        {
            var actual = (float[])world.Get(entities[i], CoreComponents.GlobalTransform)!["matrix"]!;
            for (var k = 0; k < 12; k++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(expected[i][k]), BitConverter.SingleToInt32Bits(actual[k]));
            }
        }
    }
}
