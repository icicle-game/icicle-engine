using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class EcsTests
{
    private static IRegistry BuildRegistry(params IRegistrable[] items)
    {
        var rb = new RegistryBuilder();
        var shim = new TestBuilder("game", rb);
        shim.Register(items);
        return rb.Build();
    }

    private sealed class TestBuilder(string plugin, RegistryBuilder rb) : IAppBuilder
    {
        public IAppBuilder Add<T>(RegistryKind<T> kind, T value) where T : class, IIdentified
        {
            var ns = RegistryRules.NamespaceOf(value.Id);
            var owner = ns == "icicle" || RegistryRules.IsReservedNamespace(ns) ? "icicle.test" : plugin;
            rb.Add(owner, kind, value);
            return this;
        }
        public IAppBuilder Replace<T>(RegistryKind<T> kind, string id, T value) where T : class, IIdentified { rb.Replace(plugin, kind, id, value); return this; }
        public IAppBuilder Disable<T>(RegistryKind<T> kind, string id) where T : class, IIdentified { rb.Disable(plugin, kind, id); return this; }
        public IAppBuilder Order<T>(RegistryKind<T> kind, string id, Anchors anchors) where T : class, IIdentified { rb.Order(plugin, kind, id, anchors); return this; }
        public IAppBuilder AddSystems(string scheduleId, IReadOnlyList<SystemDefinition> systems, SystemPlacementOptions? placement = null) => this;
        public IAppBuilder Register(params IRegistrable?[] items) => RegisterRange(items);
        public IAppBuilder RegisterRange(IEnumerable<IRegistrable?> items)
        {
            foreach (var item in items) item?.Apply(this);
            return this;
        }
        public IReadOnlyList<T> Added<T>(RegistryKind<T> kind) where T : class, IIdentified => [];
    }

    [Fact]
    public void EntityPacksIndexGenerationSentinelAndTemporaries()
    {
        var e = Entity.FromParts(12345u, 77u);
        Assert.Equal(12345u, e.Index);
        Assert.Equal(77u, e.Generation);
        Assert.False(e.IsNone);
        Assert.False(e.IsTemporary);

        Assert.Equal((1u << 21) - 1, Entity.MaxGeneration);
        Assert.Throws<ArgumentOutOfRangeException>(() => Entity.FromParts(0, Entity.MaxGeneration + 1));

        Assert.True(Entity.None.IsNone);
        Assert.Equal(0x001F_FFFF_FFFF_FFFFUL, Entity.None.Raw);

        var temp = Entity.Temporary(0);
        Assert.True(temp.IsTemporary);
        Assert.Equal(0u, temp.TempId);
        Assert.Equal(temp, Entity.FromSigned(-1));
    }

    [Fact]
    public void ComponentSchemaMatchesWgslAlignmentAndXorDefaultMasks()
    {
        Assert.Equal((4, 4), (FieldSchema.F32.Align, FieldSchema.F32.Size));
        Assert.Equal((8, 8), (FieldSchema.Vec2f.Align, FieldSchema.Vec2f.Size));
        Assert.Equal((16, 12), (FieldSchema.Vec3f.Align, FieldSchema.Vec3f.Size));
        Assert.Equal((16, 16), (FieldSchema.Vec4f.Align, FieldSchema.Vec4f.Size));
        Assert.Equal((8, 16), (FieldSchema.Mat2x2f.Align, FieldSchema.Mat2x2f.Size));
        Assert.Equal((8, 24), (FieldSchema.Mat3x2f.Align, FieldSchema.Mat3x2f.Size));
        Assert.Equal((8, 32), (FieldSchema.Mat4x2f.Align, FieldSchema.Mat4x2f.Size));
        Assert.Equal((16, 32), (FieldSchema.Mat2x3f.Align, FieldSchema.Mat2x3f.Size));
        Assert.Equal((16, 48), (FieldSchema.Mat3x3f.Align, FieldSchema.Mat3x3f.Size));
        Assert.Equal((16, 64), (FieldSchema.Mat4x3f.Align, FieldSchema.Mat4x3f.Size));
        Assert.Equal((16, 48), (FieldSchema.Mat3x4f.Align, FieldSchema.Mat3x4f.Size));
        Assert.Equal((16, 64), (FieldSchema.Mat4x4f.Align, FieldSchema.Mat4x4f.Size));
        Assert.Equal((8, 8), (FieldSchema.EntityRef.Align, FieldSchema.EntityRef.Size));
        Assert.Equal((4, 4), (FieldSchema.AssetRef("icicle.mesh").Align, FieldSchema.AssetRef("icicle.mesh").Size));

        var arrOfVec3 = FieldSchema.Array(FieldSchema.Vec3f, 2);
        Assert.Equal(16, arrOfVec3.Align);
        Assert.Equal(32, arrOfVec3.Size); // each vec3f padded to 16B

        var schema = ComponentSchema.Create(
            ("flag", FieldSchema.U32),
            ("pos", FieldSchema.Vec3f),
            ("hp", FieldSchema.F32.Default(100f).Bounds(min: 0, max: 200).Slider(0, 100, 1).Unit("hp").Label("Health")),
            ("rot", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 0f, 1f }).Animatable(asRotation: true)),
            ("tint", FieldSchema.Vec3f.Color("srgb", premultiplied: true)),
            ("mode", FieldSchema.EnumOf("idle", "run", "jump").Default("run")),
            ("name", FieldSchema.FixedString(12).Default("hero")));

        Assert.Equal(0, schema.GetField("flag").ByteOffset);
        Assert.Equal(16, schema.GetField("pos").ByteOffset);
        Assert.Equal(28, schema.GetField("hp").ByteOffset);
        Assert.Equal(32, schema.GetField("rot").ByteOffset);
        Assert.Equal(16, schema.Align);
        Assert.Equal(0, schema.Size % 16);

        // Zeroed memory reads as defaults via XOR mask.
        var words = new uint[schema.StrideWords];
        Assert.Equal(100f, (float)schema.GetField("hp").Field.Read(words, schema.GetField("hp").WordOffset));
        Assert.Equal(new[] { 0f, 0f, 0f, 1f }, (float[])schema.GetField("rot").Field.Read(words, schema.GetField("rot").WordOffset));
        Assert.Equal("run", (string)schema.GetField("mode").Field.Read(words, schema.GetField("mode").WordOffset));
        Assert.Equal("hero", (string)schema.GetField("name").Field.Read(words, schema.GetField("name").WordOffset));

        // Real zero round-trips cleanly through XOR mask.
        var hpField = schema.GetField("hp");
        hpField.Field.Write(words, hpField.WordOffset, 0f);
        Assert.NotEqual(0u, words[hpField.WordOffset]);
        Assert.Equal(0f, (float)hpField.Field.Read(words, hpField.WordOffset));

        // Chained default overrides earlier default cleanly.
        var chained = FieldSchema.F32.Default(10f).Default(25f);
        var cw = new uint[1];
        Assert.Equal(25f, (float)chained.Read(cw, 0));
        chained.Write(cw, 0, 0f);
        Assert.Equal(0f, (float)chained.Read(cw, 0));

        // NaN normalized to canonical 0x7fc00000.
        var nanWords = new uint[1];
        var signallingNan = BitConverter.UInt32BitsToSingle(0x7fc01234u);
        FieldSchema.F32.Write(nanWords, 0, signallingNan);
        Assert.Equal(0x7fc00000u, nanWords[0]);

        // Mat3x3f skips padding word between columns.
        var mWords = new uint[12];
        var mVal = new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        FieldSchema.Mat3x3f.Write(mWords, 0, mVal);
        Assert.Equal(0u, mWords[3]);
        Assert.Equal(0u, mWords[7]);
        Assert.Equal(mVal, (float[])FieldSchema.Mat3x3f.Read(mWords, 0));

        // Invalid modifiers throw.
        Assert.Throws<ArgumentOutOfRangeException>(() => FieldSchema.Vec3f.Animatable(asRotation: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => FieldSchema.Vec2f.Color());
        Assert.Throws<ArgumentOutOfRangeException>(() => FieldSchema.FixedString(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => FieldSchema.FixedString(4).Write(new uint[1], 0, "hello"));

        // JSON Schema 2020-12 includes draft URL, defaults and x-icicle metadata.
        var comp = ComponentDefinition.Define("game.Stats", schema, version: 2);
        var js = comp.ToJsonSchema();
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", js["$schema"]!.GetValue<string>());
        Assert.Equal(2, js["x-icicle"]!["version"]!.GetValue<int>());
        Assert.Equal(100, js["properties"]!["hp"]!["default"]!.GetValue<double>());
        Assert.Equal("Health", js["properties"]!["hp"]!["title"]!.GetValue<string>());
        Assert.True(js["properties"]!["rot"]!["x-icicle"]!["rotation"]!.GetValue<bool>());
    }

    [Fact]
    public void WorldHandlesSoaChunksSwapRemoveRecyclingAndRequiredComponents()
    {
        var baseComp = ComponentDefinition.Define(
            "game.Base",
            ComponentSchema.Create(("scale", FieldSchema.F32.Default(2f))));
        var midComp = ComponentDefinition.Define(
            "game.Mid",
            ComponentSchema.Create(("hp", FieldSchema.I32.Default(50))),
            requires: [baseComp]);
        var topComp = ComponentDefinition.Define(
            "game.Top",
            ComponentSchema.Create(("id", FieldSchema.U32)),
            requires: [midComp]);
        var tag = ComponentDefinition.DefineTag("game.Active");
        var obj = ComponentDefinition.DefineObject<string>("game.Label");

        // Unregistered required component fails World creation with component/unregistered-required.
        var badReg = BuildRegistry(topComp);
        var badEx = Assert.Throws<AppBuildError>(() => new World(badReg));
        Assert.Contains(badEx.Issues, i => i.Code == "component/unregistered-required");

        var reg = BuildRegistry(CoreComponents.ChildOf, baseComp, midComp, topComp, tag, obj);
        using var world = new World(reg, new WorldOptions(ChunkRows: 4));

        var e0 = world.Spawn(topComp.Init(("id", 10u)));
        Assert.True(world.Alive(e0));
        Assert.Equal(2f, (float)world.Get(e0, baseComp)!["scale"]!);
        Assert.Equal(50, (int)world.Get(e0, midComp)!["hp"]!);
        Assert.Equal(10u, (uint)world.Get(e0, topComp)!["id"]!);

        // Fill across 2 chunks (ChunkRows = 4) and verify 16B alignment + swap-remove.
        var spawned = new List<Entity> { e0 };
        for (uint i = 1; i < 6; i++) spawned.Add(world.Spawn(topComp.Init(("id", 10u + i))));
        Assert.Equal(2, world.Archetypes.Single(a => a.Has(topComp)).Chunks.Count);

        unsafe
        {
            var chunk = world.Archetypes.Single(a => a.Has(topComp)).Chunks[0];
            Assert.Equal(0UL, (ulong)chunk.BasePointer % 16UL);
        }

        // Remove first entity; tail row from chunk 1 swaps into row 0.
        world.Despawn(spawned[0]);
        Assert.False(world.Alive(spawned[0]));
        Assert.Equal(5, world.AliveEntityCount);
        Assert.Equal(15u, (uint)world.Get(spawned[5], topComp)!["id"]!);

        // FIFO recycle bumps generation; old handle stays dead.
        var recycled = world.Spawn(tag.Init(), obj.Init("hi"));
        Assert.Equal(spawned[0].Index, recycled.Index);
        Assert.Equal(spawned[0].Generation + 1, recycled.Generation);
        Assert.False(world.Alive(spawned[0]));
        Assert.Equal("hi", world.GetObject<string>(recycled, obj));

        // Despawn remaining entities in topComp archetype drops empty chunks to freelist.
        for (var i = 1; i < 6; i++) world.Despawn(spawned[i]);
        Assert.Empty(world.Archetypes.Single(a => a.Has(topComp)).Chunks);
    }

    [Fact]
    public void WorldRetiresEntityIndexPermanentlyAfterMaxGeneration()
    {
        var reg = BuildRegistry(CoreComponents.ChildOf);
        using var world = new World(reg);
        var retiredCount = 1u << 21;
        Entity last = default;
        for (uint g = 0; g < retiredCount; g++)
        {
            last = world.Spawn();
            world.Despawn(last);
        }
        Assert.Equal(0u, last.Index);
        Assert.Equal(Entity.MaxGeneration, last.Generation);

        var next = world.Spawn();
        Assert.Equal(1u, next.Index);
        Assert.Equal(0u, next.Generation);
    }

    [Fact]
    public void HierarchyPreservesSiblingOrderReordersDetectsCyclesAndCascadesBfs()
    {
        var label = ComponentDefinition.DefineObject<string>("game.Name");
        var reg = BuildRegistry(CoreComponents.ChildOf, label);
        using var world = new World(reg);

        var root = world.Spawn(label.Init("root"));
        var c1 = world.Spawn(label.Init("c1"), CoreComponents.ChildOf.Init(("parent", root)));
        var c2 = world.Spawn(label.Init("c2"), CoreComponents.ChildOf.Init(("parent", root)));
        var c3 = world.Spawn(label.Init("c3"), CoreComponents.ChildOf.Init(("parent", root)));
        var gc1 = world.Spawn(label.Init("gc1"), CoreComponents.ChildOf.Init(("parent", c1)));
        var gc2 = world.Spawn(label.Init("gc2"), CoreComponents.ChildOf.Init(("parent", c2)));

        Assert.Equal([c1, c2, c3], world.Children(root));

        // Inserting same parent keeps sibling position.
        world.Insert(c1, CoreComponents.ChildOf.Init(("parent", root)));
        Assert.Equal([c1, c2, c3], world.Children(root));

        // Reorder c3 before c1, and c1 to end.
        var observed = new List<(StructuralChangeKind Kind, Entity Entity)>();
        world.Observe = (kind, e, _) => observed.Add((kind, e));

        world.Reorder(c3, before: c1);
        Assert.Equal([c3, c1, c2], world.Children(root));
        Assert.Contains((StructuralChangeKind.Reorder, c3), observed);

        world.Reorder(c3);
        Assert.Equal([c1, c2, c3], world.Children(root));

        // Reject cycle (self and descendant).
        Assert.Throws<InvalidOperationException>(() =>
            world.Insert(root, CoreComponents.ChildOf.Init(("parent", gc1))));
        Assert.Throws<InvalidOperationException>(() =>
            world.Insert(root, CoreComponents.ChildOf.Init(("parent", root))));

        // Spawning under a dead parent immediately despawns the child.
        var orphan = world.Spawn(CoreComponents.ChildOf.Init(("parent", Entity.None)));
        Assert.False(world.Alive(orphan));

        // Despawn cascades breadth-first.
        observed.Clear();
        world.Despawn(root);
        Assert.Equal(
            [root, c1, c2, c3, gc1, gc2],
            observed.Where(o => o.Kind == StructuralChangeKind.Despawn).Select(o => o.Entity));
        Assert.Equal(0, world.AliveEntityCount);
    }

    [Fact]
    public void QueryFiltersChangedTickWithWrapAroundAndSlicesDeterministically()
    {
        var pos = ComponentDefinition.Define("game.Pos", ComponentSchema.Create(("x", FieldSchema.F32)));
        var vel = ComponentDefinition.Define("game.Vel", ComponentSchema.Create(("dx", FieldSchema.F32)));
        var frozen = ComponentDefinition.DefineTag("game.Frozen");
        var reg = BuildRegistry(CoreComponents.ChildOf, pos, vel, frozen);
        using var world = new World(reg, new WorldOptions(ChunkRows: 4));

        world.Tick = 1;
        var a = world.Spawn(pos.Init(("x", 1f)), vel.Init(("dx", 2f)));
        var b = world.Spawn(pos.Init(("x", 3f)), vel.Init(("dx", 4f)), frozen.Init());
        var c = world.Spawn(pos.Init(("x", 5f)));

        var q = world.Query(new QuerySpec(
            [QueryTerm.Write(pos), QueryTerm.Opt(vel)],
            new QueryFilter(Without: [frozen], Changed: [pos])));

        // First run matches all non-frozen entities (a and c).
        world.Tick = 2;
        q.Begin();
        var seen = new List<Entity>();
        q.ForEach((e, row) => seen.Add(e));
        Assert.Equal([a, c], seen);
        Assert.False(q.Has(b));

        // Second run with no external writes sees nothing changed.
        world.Tick = 3;
        q.Begin();
        Assert.False(q.Any());

        // Test 32-bit wrap-around: re-stamp chunks near uint.MaxValue, then wrap past 0.
        world.Tick = uint.MaxValue - 2;
        var stamper = world.Query(new QuerySpec([QueryTerm.Write(pos)]));
        stamper.Begin();
        stamper.ForEachChunk((_, _, _) => { });

        world.Tick = uint.MaxValue - 1;
        var wrapQuery = world.Query(new QuerySpec([QueryTerm.Read(pos)], new QueryFilter(Changed: [pos])));
        wrapQuery.Begin();
        Assert.True(wrapQuery.Any());

        world.Tick = uint.MaxValue;
        wrapQuery.Begin();
        Assert.False(wrapQuery.Any());

        world.Tick = 5; // wrapped past 0: (int)(5 - uint.MaxValue) == 6 > 0
        var writer = world.Query(new QuerySpec([QueryTerm.Write(pos)]));
        writer.Begin();
        var loc = new RowLocation();
        Assert.True(writer.Locate(a, ref loc));

        world.Tick = 6;
        wrapQuery.Begin();
        Assert.True(wrapQuery.Has(a));
        Assert.False(wrapQuery.Has(c));

        // Slicing with partitions interleaves row ranges covering all live rows once.
        for (var i = 0; i < 10; i++) world.Spawn(pos.Init(("x", (float)i)));
        var allPos = world.Query(new QuerySpec([QueryTerm.Read(pos)]));
        var slices = allPos.Slices(partitions: 4);
        var covered = slices.Sum(s => s.To - s.From);
        Assert.Equal(world.AliveEntityCount, covered);
        Assert.True(slices.Count > 1);
    }

    [Fact]
    public void CommandsResolveTemporaryEntitiesPerSliceMarkAndFireLifecycleMessages()
    {
        var link = ComponentDefinition.Define(
            "game.Link",
            ComponentSchema.Create(("target", FieldSchema.EntityRef)),
            track: true);
        var untracked = ComponentDefinition.DefineTag("game.Untracked");
        Assert.Throws<InvalidOperationException>(() => LifecycleMessage.Added(untracked));

        var addedLink = LifecycleMessage.Added(link);
        var removedLink = LifecycleMessage.Removed(link);
        var msg = MessageDefinition.Define("game.Ping", ComponentSchema.Create(("n", FieldSchema.I32)));

        var reg = BuildRegistry(CoreComponents.ChildOf, link, untracked, msg);
        using var world = new World(reg);

        var cmds = new Commands();
        var t0 = cmds.Spawn();
        var t1 = cmds.Spawn(link.Init(("target", t0)), CoreComponents.ChildOf.Init(("parent", t0)));
        cmds.Mark(); // new slice resets temporary numbering independently
        var s0 = cmds.Spawn();
        var s1 = cmds.Spawn(link.Init(("target", s0)));
        cmds.Despawn(Entity.FromParts(999, 0)); // dead target skipped silently

        cmds.Replay(world);
        Assert.Equal(4, world.AliveEntityCount);

        var roots = world.Roots();
        Assert.Equal(3, roots.Count); // t0, s0, s1 (t1 is child of t0)
        var realT0 = roots[0];
        var realT1 = world.Children(realT0)[0];
        Assert.Equal(realT0, (Entity)world.Get(realT1, link)!["target"]!);
        Assert.Equal(roots[1], (Entity)world.Get(roots[2], link)!["target"]!);

        // Lifecycle messages recorded for both added links.
        var reader = new MessageReader(world.Messages, addedLink);
        reader.BeginWindow();
        var notReadYet = world.Messages.Live(addedLink);
        Assert.Equal((0L, 2L), notReadYet);
        // Without iterating, cursor must not advance.
        reader.BeginWindow();
        var addedEntities = reader.Read().Select(r => (Entity)r["entity"]!).ToArray();
        Assert.Equal([realT1, roots[2]], addedEntities);

        // Two-step lifetime: survives one EndStep, expires on the second.
        world.Messages.Write(msg, new Dictionary<string, object?> { ["n"] = 1 });
        world.Messages.EndStep();
        world.Messages.Write(msg, new Dictionary<string, object?> { ["n"] = 2 });
        Assert.Equal([1, 2], world.Messages.Read(msg, 0, 2).Select(r => (int)r["n"]!));
        world.Messages.EndStep();
        var (first, end) = world.Messages.Live(msg);
        Assert.Equal((1L, 2L), (first, end));
        Assert.Equal([2], world.Messages.Read(msg, first, end).Select(r => (int)r["n"]!));

        // Despawn triggers removed lifecycle message.
        world.Despawn(realT0);
        var (rf, re) = world.Messages.Live(removedLink);
        Assert.Equal(1, re - rf);
        Assert.Equal(realT1, (Entity)world.Messages.Read(removedLink, rf, re).Single()["entity"]!);
    }
}
