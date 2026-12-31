using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public enum Mood
{
    Calm,
    VeryAngry,
}

[Flags]
public enum Tricks : uint
{
    None = 0,
    Jump = 1,
    Roll = 4,
    Both = Jump | Roll,
    /// <summary>Another name of a bit that has one.</summary>
    Leap = Jump,
    DoubleFlip = 1u << 31,
}

/// <summary>Nothing of it is a switch of its own.</summary>
[Flags]
public enum Unnamed : byte
{
    None = 0,
    Two = 3,
}

[InlineArray(3)]
public struct Three<T> where T : unmanaged
{
    private T _first;
}

/// <summary>How fast an <see cref="Entity"/> goes &amp; how it looks:
/// see <c>Pace</c>.</summary>
[IcicleComponent("typed.Speed", Track = true)]
public partial struct Speed
{
    /// <summary>A plain initial value is the default of the field.</summary>
    [IcicleField(Min = 0, Max = 50, Slider = new[] { 0d, 10d }, Unit = "m/s", Label = "Pace")]
    public float Value = 4.5f;

    [IcicleField(Color = true)] public Vector3 Tint = new(1f, 0.5f, 0f);
    public Mood Mood = Mood.VeryAngry;
    public Tricks Tricks = Tricks.Jump | Tricks.Roll;
    public Three<Vector3> Marks;
    public Three<AssetHandle> Meshes;
    public Three<Tricks> Turns;
    public Unnamed Unnamed;
    public FixedString64 Name = "bolt";
    public int Laps;

    public Speed(float value) => Value = value;
}

[IcicleComponent("typed.Place", Requires = [typeof(Speed)])]
public partial record struct Place
{
    public Vector2 At;
}

[IcicleComponent("typed.Hat")]
public partial struct Hat
{
    public float Height;
}

[IcicleComponent("typed.Marked")]
public partial struct Marked;

[IcicleComponent("typed.Follow")]
public partial struct Follow
{
    public Entity Target;
    public float Distance;
    public Follow(float distance) : this() => Distance = distance;
}

/// <summary>What its own constructor sets is the default, as an initial value is.</summary>
[IcicleComponent("typed.Bag")]
public partial struct Bag
{
    public float Weight;
    public InlineArray4<byte> Slots;

    public Bag()
    {
        Weight = 5f;
        Slots[1] = 7;
    }
}

[IcicleResource("typed.Score")]
public partial struct Score
{
    public int Points = 3;
    public bool Won;
}

[IcicleMessage("typed.Hit")]
public partial struct Hit
{
    public Entity Target;
    public bool Hard;
    public FixedString64 Reason;
}

public sealed class Journal : IResource<Journal>
{
    public static ResourceDefinition<Journal> Definition { get; } = ResourceDefinition.DefineObject<Journal>("typed.Journal", state: false);

    public List<string> Lines { get; } = [];
}

public interface IWeather : IResource<IWeather>
{
    static ResourceDefinition<IWeather> IResource<IWeather>.Definition { get; } = ResourceDefinition.DefineObject<IWeather>("typed.weather", state: false);
}

public sealed class TypedSystemTests
{
    [Fact]
    public void ASchemaSaysWhatTheSummaryOfTheStructAndItsFieldsSay()
    {
        var schema = Speed.Definition.ToJsonSchema();
        Assert.Equal("How fast an Entity goes & how it looks: see Pace.", schema["description"]!.GetValue<string>());
        Assert.Equal("A plain initial value is the default of the field.", schema["properties"]!["value"]!["description"]!.GetValue<string>());
        Assert.Null(schema["properties"]!["laps"]!["description"]);
        Assert.Null(Hat.Definition.ToJsonSchema()["description"]);
    }

    [Fact]
    public void AnInterfaceIsNoParameter()
    {
        var refused = Assert.Throws<ArgumentException>(() => SystemDefinition.Define("typed.weather", on: CoreSchedules.Update, run: static (IWeather _) => { }));
        Assert.Equal("IWeather is an interface, and a System can only ask for a class or a struct.", refused.Message);
    }

    private static async Task<App> StartAsync(params IDefinedEntry[] systems)
    {
        var app = App.Create(new AppOptions(Plugins:
        [
            new PluginDefinition(
                "typed",
                register: [Speed.Definition, Place.Definition, Marked.Definition, Hat.Definition, Follow.Definition, Bag.Definition, Score.Definition, Hit.Definition, Journal.Definition, .. systems],
                startSync: static (ctx, _) => ctx.World.InsertObjectResource(Journal.Definition, new Journal())),
        ]));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public void APlainInitialValueIsTheDefaultOfTheFieldEverywhere()
    {
        var schema = (JsonObject)Speed.Definition.ToJsonSchema()["properties"]!;

        Assert.Equal(4.5, schema["value"]!["default"]!.GetValue<double>());
        Assert.Equal(50, schema["value"]!["maximum"]!.GetValue<double>());
        Assert.Equal("Pace", schema["value"]!["title"]!.GetValue<string>());
        Assert.Equal("m/s", schema["value"]!["x-icicle"]!["unit"]!.GetValue<string>());
        Assert.Equal(10, schema["value"]!["x-icicle"]!["slider"]!["max"]!.GetValue<double>());
        Assert.Equal("linear", schema["tint"]!["x-icicle"]!["color"]!["space"]!.GetValue<string>());
        Assert.Equal("""["calm","veryAngry"]""", schema["mood"]!["enum"]!.ToJsonString());
        Assert.Equal("veryAngry", schema["mood"]!["default"]!.GetValue<string>());
        Assert.Equal("bolt", schema["name"]!["default"]!.GetValue<string>());
        Assert.Equal(0, schema["laps"]!["default"]!.GetValue<int>());

        Assert.Equal(4.5f, new Speed().Value);
        Assert.Equal((2f, Mood.VeryAngry), (new Speed(2f).Value, new Speed(2f).Mood));
    }

    [Fact]
    public void AFieldOfFlagsNamesEachBitThatIsASwitchOfItsOwn()
    {
        var schema = (JsonObject)Speed.Definition.ToJsonSchema()["properties"]!;

        const string bits = """{"jump":1,"roll":4,"doubleFlip":2147483648}""";
        Assert.Equal(bits, schema["tricks"]!["x-icicle"]!["flags"]!.ToJsonString());
        Assert.Equal(("integer", 5u), (schema["tricks"]!["type"]!.GetValue<string>(), schema["tricks"]!["default"]!.GetValue<uint>()));
        Assert.Equal(bits, schema["turns"]!["items"]!["x-icicle"]!["flags"]!.ToJsonString());
        Assert.Null(schema["unnamed"]!["x-icicle"]);
    }

    [Fact]
    public void AFlagIsOneBitWithANameOfItsOwn()
    {
        Assert.Equal(6u, FieldSchema.FlagsOf(("a", 2u), ("b", 4u)).Default(6u).JsonSchema["default"]!.GetValue<uint>());
        foreach (var bad in new (string, uint)[][] { [], [("none", 0u)], [("both", 3u)], [("a", 1u), ("a", 2u)], [("a", 1u), ("b", 1u)], [("", 1u)] })
            Assert.ThrowsAny<ArgumentException>(() => FieldSchema.FlagsOf(bad));
    }

    [Fact]
    public async Task EveryKindOfFieldRoundTripsBetweenTheTypeAndTheNames()
    {
        await using var app = await StartAsync();
        var world = app.World;
        var entity = world.Spawn(Speed.Definition.Init());

        var speed = world.Get<Speed>(entity);
        Assert.Equal((4.5f, Mood.VeryAngry, Tricks.Jump | Tricks.Roll, "bolt"), (speed.Value, speed.Mood, speed.Tricks, speed.Name.ToString()));

        speed.Mood = Mood.Calm;
        speed.Marks[2] = new Vector3(1, 2, 3);
        speed.Meshes[1] = new AssetHandle(0);
        speed.Name = "çedilla";
        world.Set(entity, speed);

        var byName = world.Get(entity, Speed.Definition)!;
        Assert.Equal(("calm", "çedilla", 5u), ((string)byName["mood"]!, (string)byName["name"]!, (uint)byName["tricks"]!));
        Assert.Equal([1f, 2f, 3f], (float[])((object[])byName["marks"]!)[2]);
        Assert.Equal(new Vector3(1, 2, 3), world.Get<Speed>(entity).Marks[2]);
    }

    [Fact]
    public async Task ValuesSpawnAsTheyAreAndBringWhatTheyRequire()
    {
        await using var app = await StartAsync();
        var world = app.World;

        var entity = world.Spawn(new Place { At = new(1, 2) }, new Marked());

        Assert.Equal(new Place { At = new(1, 2) }, world.Get<Place>(entity));
        Assert.True(world.Has<Marked>(entity));
        Assert.Equal(4.5f, world.Get<Speed>(entity).Value);

        world.Remove<Marked>(entity);
        Assert.False(world.Has<Marked>(entity));
        Assert.False(world.TryGet<Marked>(entity, out _));
        Assert.Contains("typed.Marked", Assert.Throws<InvalidOperationException>(() => world.Get<Marked>(entity)).Message);
    }

    [Fact]
    public async Task ASystemNamesWhatItReadsAndWritesByTheTypesOfItsParameters()
    {
        var move = SystemDefinition.Define(
            "typed.move",
            on: CoreSchedules.Update,
            run: static (TimeData time, Score score, Query<Speed, Mut<Place>, Without<Marked>> movers) =>
            {
                foreach (var (speed, place, _) in movers)
                    place.Value = place.Value with { At = place.Value.At + new Vector2(speed.Value * time.Dt * score.Points, 0f) };
            });
        await using var app = await StartAsync(move);
        var moved = app.World.Spawn(new Speed(2f), new Place { At = new(1, 5) });
        var still = app.World.Spawn(new Speed(2f), new Place { At = new(1, 5) }, new Marked());

        app.Step(0.5);

        Assert.Equal(new Vector2(4, 5), app.World.Get<Place>(moved).At);
        Assert.Equal(new Vector2(1, 5), app.World.Get<Place>(still).At);
        var access = SystemAccess.Of(move);
        Assert.Equal(["icicle.Time", "typed.Score", "typed.Speed"], access.Read);
        Assert.Equal(["typed.Place"], access.Write);
        Assert.False(access.Exclusive);
    }

    [Fact]
    public async Task ASystemFindsRowsByEntityAndSeesOptionalAndChangedComponents()
    {
        List<string> seen = [];
        var look = SystemDefinition.Define(
            "typed.look",
            on: CoreSchedules.Update,
            run: (Query<Speed, Opt<Hat>, Opt<Marked>> speeds, Query<Changed<Speed>> changed) =>
            {
                var moved = 0;
                foreach (var _ in changed) moved++;
                foreach (var (entity, speed, hat, marked) in speeds)
                {
                    Assert.True(speeds.TryGet(entity, out var same, out var sameHat, out _));
                    Assert.Equal((speed.Value, hat.HasValue), (same.Value, sameHat.HasValue));
                    seen.Add($"{speed.Value} {(hat.TryGet(out var value) ? value.Height : -1)} {marked.HasValue} {moved} {changed.Any()}");
                }
                Assert.False(speeds.TryGet(Entity.None, out _, out _, out _));
            });
        await using var app = await StartAsync(look);
        var one = app.World.Spawn(new Speed(7f), new Hat { Height = 2f }, new Marked());
        app.Step(0.1);
        app.World.Remove<Hat>(one);
        app.World.Remove<Marked>(one);
        app.Step(0.1);
        app.Step(0.1);

        Assert.Equal(["7 2 True 1 True", "7 -1 False 1 True", "7 -1 False 0 False"], seen);
    }

    [Fact]
    public async Task ALoopOverOneTermNamesItAlone()
    {
        await using var app = await StartAsync();
        for (var i = 1; i <= 300; i++) app.World.Spawn(new Speed(i));
        app.World.Spawn(new Speed(1000f), new Hat { Height = 2f });
        var fast = Query<Speed>.In(app.World);
        var hatless = Query<Mut<Speed>, Without<Hat>>.In(app.World);
        var changed = Query<Changed<Speed>>.In(app.World);

        var sum = 0f;
        foreach (Speed speed in fast) sum += speed.Value;
        Assert.Equal(46150f, sum);
        Assert.Equal((301, 300, 301), (fast.Count(), hatless.Count(), changed.Count()));
        Assert.True(Query<Speed, Hat>.In(app.World).TryFirst(out var fastest, out var hat));
        Assert.Equal((1000f, 2f), (fastest.Value, hat.Height));
        Assert.False(Query<Marked>.In(app.World).TryFirst(out _));

        foreach (Mut<Speed> speed in Query<Mut<Speed>>.In(app.World)) speed.Value = new Speed(1f);
        sum = 0f;
        foreach (Speed speed in fast) sum += speed.Value;
        Assert.Equal(301f, sum);
    }

    [Fact]
    public async Task ASystemDrawsRandomNumbersThatTheSeedDecides()
    {
        async Task<List<float>> DrawAsync(uint seed)
        {
            List<float> drawn = [];
            var draw = SystemDefinition.Define("typed.draw", on: CoreSchedules.Update, run: (Rng random) =>
            {
                for (var i = 0; i < 500; i++) drawn.Add(random.Range(-3f, 5f));
            });
            await using var app = await StartAsync(draw);
            Xoshiro256StarStar.SeedWorld(app.World, seed);
            app.Step(0.1);
            app.Step(0.1);
            return drawn;
        }

        var drawn = await DrawAsync(7);
        Assert.All(drawn, static number => Assert.InRange(number, -3f, 4.9999995f));
        Assert.InRange(drawn.Average(), 0.8f, 1.2f);
        Assert.Equal(1000, drawn.Count);
        Assert.Equal(1000, drawn.Distinct().Count());
        Assert.Equal(drawn, await DrawAsync(7));
        Assert.NotEqual(drawn, await DrawAsync(8));
    }

    [Fact]
    public async Task ASystemWritesResourcesMessagesAndCommands()
    {
        var hurt = SystemDefinition.Define(
            "typed.hurt",
            on: CoreSchedules.Update,
            run: static (ResMut<Score> score, MessageWriter<Hit> hits, Commands commands, Query<Marked> marked) =>
            {
                foreach (var (entity, _) in marked)
                {
                    hits.Write(new Hit { Target = entity, Hard = true, Reason = "fell" });
                    commands.Remove<Marked>(entity);
                    commands.Set(entity, new Speed(9f));
                }
                score.Value = score.Value with { Points = score.Value.Points + 1 };
            });
        var note = SystemDefinition.Define(
            "typed.note",
            on: CoreSchedules.Update,
            after: ["typed.hurt"],
            run: static (MessageReader<Hit> hits, Added<Speed> added, Removed<Speed> removed, Score score, Journal journal, Hierarchy hierarchy, SystemLogger log) =>
            {
                foreach (var hit in hits) journal.Lines.Add($"{hit.Target.Index} {hit.Hard} {hit.Reason} {score.Points}");
                foreach (var entity in added) journal.Lines.Add($"added {entity.Index}");
                foreach (var entity in removed) journal.Lines.Add($"removed {entity.Index} {hierarchy.HasChildren(entity)}");
                log.Info("noted");
            });
        await using var app = await StartAsync(hurt, note);
        var journal = app.World.Resource<Journal>().Lines;
        var target = app.World.Spawn(new Marked());

        app.Step(0.1);
        app.World.Remove<Speed>(target);
        app.Step(0.1);

        Assert.Equal([$"{target.Index} True fell 4", $"added {target.Index}", $"removed {target.Index} False"], journal);
        Assert.Equal(5, app.World.Resource<Score>().Points);
        Assert.False(app.World.Has<Marked>(target));
    }

    [Fact]
    public async Task AParallelSystemSplitsItsFirstQueryAndEndsWithTheSameWorld()
    {
        static SystemDefinition Grow(bool parallel) => SystemDefinition.Define(
            "typed.grow",
            on: CoreSchedules.Update,
            parallel: parallel,
            slicePartitions: 4,
            run: static (Query<Mut<Place>> places, Query<Speed> speeds) =>
            {
                foreach (var (entity, place) in places)
                {
                    if (speeds.TryGet(entity, out var speed)) place.Value = new Place { At = place.Value.At + new Vector2(speed.Value, 1f) };
                }
            });

        async Task<string> RunAsync(bool parallel)
        {
            var grow = Grow(parallel);
            Assert.Equal(parallel, grow.ParallelParam is not null);
            await using var app = await StartAsync(grow);
            for (var i = 0; i < 1000; i++) app.World.Spawn(new Place { At = new(i, 0) }, new Speed(i * 0.25f));
            for (var i = 0; i < 3; i++) app.Step(0.1);
            var rows = new List<string>();
            foreach (var (entity, place) in Query<Place>.In(app.World)) rows.Add($"{entity.Index}:{place.At}");
            return string.Join(' ', rows);
        }

        Assert.Equal(await RunAsync(false), await RunAsync(true));
    }

    [Fact]
    public async Task ReadingRowsAllocatesNothing()
    {
        var allocated = -1L;
        var sum = 0f;
        var read = SystemDefinition.Define(
            "typed.read",
            on: CoreSchedules.Update,
            run: (Query<Speed, Mut<Place>> rows) =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                foreach (var (speed, place) in rows)
                {
                    sum += speed.Value;
                    place.Value = place.Value with { At = new(sum, 0f) };
                }
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });
        await using var app = await StartAsync(read);
        for (var i = 0; i < 600; i++) app.World.Spawn(new Place(), new Speed(1f));
        app.Step(0.1);
        app.Step(0.1);

        Assert.Equal((0L, 1200f), (allocated, sum));
    }

    [Fact]
    public async Task AParentGivenAsAValueLinksTheChildHoweverItIsGiven()
    {
        var spawn = SystemDefinition.Define(
            "typed.spawn",
            on: CoreSchedules.Startup,
            run: static (Commands commands) =>
            {
                var mast = commands.Spawn(new Hat { Height = 1f });
                commands.Spawn(new Hat { Height = 2f }, new ChildOf(mast));
                commands.Set(commands.Spawn(new Hat { Height = 3f }), new ChildOf(mast));
            });
        await using var app = await StartAsync(spawn);
        app.Step(0.1);
        var world = app.World;
        var mast = world.Roots().Single(root => world.TryGet<Hat>(root, out _));
        float[] Heights(Entity parent) => [.. world.Children(parent).Select(child => world.Get<Hat>(child).Height)];
        Assert.Equal([2f, 3f], Heights(mast));

        var other = world.Spawn(new Hat { Height = 4f });
        var third = world.Spawn(new Hat { Height = 5f }, new ChildOf(other));
        Assert.Equal([5f], Heights(other));
        world.Set(third, new ChildOf(mast));
        Assert.Equal([2f, 3f, 5f], Heights(mast));
        Assert.Empty(Heights(other));
        world.Despawn(mast);
        Assert.False(world.Alive(third));
    }

    [Fact]
    public void AParentIsNotAFieldAQueryWrites()
    {
        var refused = Assert.ThrowsAny<Exception>(static () => SystemDefinition.Define("typed.move", run: static (Query<Mut<ChildOf>> rows) => { }));
        Assert.Equal("A Query cannot write \"icicle.ChildOf\": set the parent with Commands or World.", refused.GetBaseException().Message);
    }

    [Fact]
    public async Task WhatAKeptQueryWritesCountsAsChangedEveryTime()
    {
        List<int> seen = [];
        var watch = SystemDefinition.Define("typed.watch", on: CoreSchedules.Update, run: (Query<Changed<Place>> places) => seen.Add(places.Count()));
        await using var app = await StartAsync(watch);
        app.World.Spawn(new Place());
        var kept = Query<Mut<Place>>.In(app.World);
        for (var i = 0; i < 3; i++)
        {
            foreach (Mut<Place> place in kept) place.Value = new Place { At = new(i, 0) };
            app.Step(0.1);
        }
        app.Step(0.1);

        Assert.Equal([1, 1, 1, 0], seen);
    }

    [Fact]
    public async Task ALoopWhoseRowsMoveStopsInsteadOfMissingOne()
    {
        async Task<App> RunAsync(Action<World, Entity, Mut<Hat>> visit)
        {
            var app = await StartAsync(SystemDefinition.Define("typed.reap", on: CoreSchedules.Update, run: (World world, Query<Mut<Hat>> hats) =>
            {
                foreach (var (entity, hat) in hats) visit(world, entity, hat);
            }));
            for (var i = 0; i < 4; i++) app.World.Spawn(new Hat { Height = i });
            return app;
        }

        // The last row takes the place of the one that goes, so the loop would write where nobody lives.
        foreach (var move in (Action<World, Entity>[])[static (world, entity) => world.Despawn(entity), static (world, entity) => world.Set(entity, new Marked()), static (world, _) => world.Spawn(new Hat())])
        {
            await using var app = await RunAsync((world, entity, hat) =>
            {
                if (hat.Value.Height == 0f) move(world, entity);
            });
            Assert.StartsWith("The rows of this Query moved", Assert.Throws<InvalidOperationException>(() => app.Step(0.1)).Message, StringComparison.Ordinal);
        }

        // Nor can a place that is written be kept until its row is another's.
        Assert.True(typeof(Mut<Hat>).IsByRefLike);

        // Entities of another kind may come and go.
        await using var other = await RunAsync(static (world, _, hat) =>
        {
            world.Spawn(new Marked());
            hat.Value = new Hat { Height = 9f };
        });
        other.Step(0.1);
        Assert.Equal(4, Query<Marked>.In(other.World).Count());
    }

    [Fact]
    public async Task OnlyCommandsStoreAnEntityTheyHaveYetToSpawn()
    {
        const string refusal = "cannot hold an Entity that Commands has yet to spawn";
        async Task RefusesAsync(string id, SystemDefinition system)
        {
            await using var app = await StartAsync(system);
            app.World.Spawn(new Follow(1f));
            Assert.StartsWith($"\"{id}\" {refusal}", Assert.Throws<InvalidOperationException>(() => app.Step(0.1)).Message, StringComparison.Ordinal);
            Assert.True(Query<Follow>.In(app.World).TryFirst(out var follow) && follow.Target.IsNone);
        }

        await RefusesAsync("typed.Follow", SystemDefinition.Define("typed.link", on: CoreSchedules.Update, run: static (Commands commands, Query<Mut<Follow>> follows) =>
        {
            foreach (Mut<Follow> follow in follows) follow.Value = follow.Value with { Target = commands.Spawn(new Hat()) };
        }));
        await RefusesAsync("typed.Hit", SystemDefinition.Define("typed.tell", on: CoreSchedules.Update,
            run: static (Commands commands, MessageWriter<Hit> hits) => hits.Write(new Hit { Target = commands.Spawn(new Hat()) })));

        await using var app = await StartAsync(SystemDefinition.Define("typed.link", on: CoreSchedules.Startup, run: static (Commands commands, Query<Follow> follows) =>
        {
            foreach (var (entity, follow) in follows) commands.Set(entity, follow with { Target = commands.Spawn(new Hat { Height = 3f }) });
        }));
        var follower = app.World.Spawn(new Follow(1f));
        app.Step(0.1);
        Assert.Equal(3f, app.World.Get<Hat>(app.World.Get<Follow>(follower).Target).Height);
    }

    [Fact]
    public async Task AnEntityThatAnEarlierRunWasYetToSpawnIsNobodyInThisOne()
    {
        foreach (var use in (Action<Commands, Entity>[])
        [
            static (commands, kept) => commands.Despawn(kept),
            static (commands, kept) => commands.Set(commands.Spawn(), new Follow(1f) { Target = kept }),
        ])
        {
            var kept = Entity.None;
            await using var app = await StartAsync(SystemDefinition.Define("typed.keep", on: CoreSchedules.Update, run: (Commands commands) =>
            {
                var spawned = commands.Spawn(new Hat { Height = 1f });
                if (kept.IsNone) kept = spawned;
                else use(commands, kept);
            }));
            app.Step(0.1);
            Assert.StartsWith("Entity(Temp:0) comes from other Commands", Assert.Throws<InvalidOperationException>(() => app.Step(0.1)).Message, StringComparison.Ordinal);
            Assert.Equal(2, Query<Hat>.In(app.World).Count());
        }
    }

    [Fact]
    public async Task ALoopByNameWhoseRowsMoveStopsAsWell()
    {
        await using var app = await StartAsync();
        var world = app.World;
        foreach (var loop in (Action<Query>[])
        [
            query => query.ForEach((entity, _) => world.Despawn(entity)),
            query => query.ForEachChunk((chunk, from, _) => world.Despawn(chunk.AllEntities[from])),
        ])
        {
            for (var i = 0; i < 4; i++) world.Spawn(new Hat { Height = i });
            Assert.StartsWith("The rows of this Query moved", Assert.Throws<InvalidOperationException>(() => loop(Query<Mut<Hat>>.In(world).Rows)).Message, StringComparison.Ordinal);
        }
        Assert.Equal(6, Query<Hat>.In(world).Count());
    }

    [Fact]
    public async Task ARandomNumberFromARangeNeverReachesItsEnd()
    {
        List<float> drawn = [];
        await using var app = await StartAsync(SystemDefinition.Define("typed.draw", on: CoreSchedules.Update, run: (Rng random) => drawn.Add(random.Range(1f, 2f))));
        // With this state the generator gives 64 ones, so Next is as close to 1 as it can be.
        app.World.GetResourceWords(CoreResources.Rng)[3] = 0xC71C71C7;
        app.World.GetResourceWords(CoreResources.Rng)[4] = 0x4FC71C71;
        app.Step(0.1);
        Assert.Equal([1.9999999f], drawn);
    }

    [Fact]
    public async Task AValueThatItsEnumDoesNotNameIsRefusedWhereItIsWritten()
    {
        await using var app = await StartAsync();
        var world = app.World;
        var entity = world.Spawn(new Speed(2f) { Mood = Mood.Calm });
        var wrong = new Speed(9f) { Mood = (Mood)7 };
        foreach (var write in (Action[])
        [
            () => world.Set(entity, wrong),
            () => world.Insert(entity, wrong),
            () => world.Spawn(wrong),
            () => new Commands().Set(entity, wrong),
            () => { foreach (Mut<Speed> speed in Query<Mut<Speed>>.In(world)) speed.Value = wrong; },
        ])
        {
            Assert.StartsWith("7 is not one of calm, veryAngry, which \"mood\" of \"typed.Speed\" can be.", Assert.Throws<ArgumentOutOfRangeException>(write).Message, StringComparison.Ordinal);
        }
        Assert.Equal((2f, Mood.Calm), (world.Get<Speed>(entity).Value, world.Get<Speed>(entity).Mood));
        Assert.Equal(1, Query<Speed>.In(world).Count());

        // Words written past the type are not saved under the name of another value either.
        world.GetRawWords(entity, Speed.Definition)[Speed.Definition.Schema.GetField("mood").WordOffset] ^= 6u;
        Assert.Throws<InvalidOperationException>(() => SceneCodec.SaveScene(world));
    }

    [Fact]
    public async Task AParallelSystemDoesNotRaceWithItself()
    {
        Assert.Equal(
            "System \"typed.flock\" is parallel and writes \"typed.Place\" in the rows it splits, so another Query of it cannot use that Component: a worker may be writing the row. (Parameter 'parallel')",
            Assert.Throws<ArgumentException>(static () => SystemDefinition.Define("typed.flock", parallel: true, run: static (Query<Mut<Place>> mine, Query<Place> all) => { })).Message);

        // Each worker reaches single rows of a second Query, but none may walk it.
        foreach (var mode in (ExecutorMode[])[ExecutorMode.Single, ExecutorMode.Parallel])
        {
            foreach (var walks in (bool[])[false, true])
            {
                var push = SystemDefinition.Define("typed.push", on: CoreSchedules.Update, parallel: true, run: (Query<Follow> follows, Query<Mut<Hat>> hats) =>
                {
                    foreach (Follow follow in follows)
                    {
                        if (hats.TryGet(follow.Target, out var hat)) hat.Value = new Hat { Height = 1f };
                    }
                    if (!walks) return;
                    foreach (Mut<Hat> hat in hats) hat.Value = new Hat { Height = hat.Value.Height + 1f };
                });
                await using var app = App.Create(new AppOptions(
                    Plugins: [new PluginDefinition("typed", register: [Follow.Definition, Hat.Definition, push])],
                    Host: new MultithreadedHost("test", coreBudget: 4),
                    ExecutorMode: mode));
                await app.StartAsync();
                var hat = app.World.Spawn(new Hat());
                app.World.Spawn(new Follow { Target = hat });
                if (walks)
                {
                    Assert.StartsWith("System \"typed.push\" is parallel, and every worker would write all rows", Assert.Throws<InvalidOperationException>(() => app.Step(0.1)).Message, StringComparison.Ordinal);
                    continue;
                }
                app.Step(0.1);
                Assert.Equal(1f, app.World.Get<Hat>(hat).Height);
            }
        }
    }

    [Fact]
    public async Task AParallelSystemThatCannotRunInParallelSaysWhatPreventsIt()
    {
        foreach (var (system, why) in ((SystemDefinition, string)[])
        [
            (SystemDefinition.Define("typed.push", on: CoreSchedules.Update, parallel: true, run: static (Query<Mut<Hat>> hats, Journal journal) => { }), "reads the Resource \"typed.Journal\""),
            (SystemDefinition.Define("typed.push", on: CoreSchedules.Update, parallel: true, run: static (Query<Mut<Hat>> hats, ResOpt<Journal> journal) => { }), "reads the Resource \"typed.Journal\""),
            (SystemDefinition.Define("typed.push", on: CoreSchedules.Update, parallel: true, pinned: true, run: static (Query<Mut<Hat>> hats) => { }), "is pinned"),
            (SystemDefinition.Define("typed.push", on: CoreSchedules.Extract, parallel: true, run: static (Query<Hat> hats) => { }), $"is in Schedule \"{CoreSchedules.Extract}\""),
        ])
        {
            var issue = Assert.Single((await Assert.ThrowsAsync<AppBuildError>(() => StartAsync(system))).Issues);
            Assert.Equal("system/parallel", issue.Code);
            Assert.StartsWith($"System \"typed.push\" is parallel, but {why}", issue.Message, StringComparison.Ordinal);
        }

        await using var app = await StartAsync(SystemDefinition.Define("typed.push", on: CoreSchedules.Update, parallel: true, run: static (Query<Mut<Hat>> hats, TimeData time, AssetStore assets) => { }));
        app.Step(0.1);
    }

    [Fact]
    public async Task WhatTheConstructorsOfTheAuthorSetIsWhatAnEntityGets()
    {
        await using var app = await StartAsync();
        var world = app.World;
        Assert.True(new Follow(2f).Target.IsNone);

        var bag = world.Spawn(Bag.Definition.Init());
        Assert.Equal((5f, 7, 0), (world.Get<Bag>(bag).Weight, world.Get<Bag>(bag).Slots[1], world.Get<Bag>(bag).Slots[2]));

        // Bytes after a 0 are kept, for they are no text.
        var filled = new Bag();
        filled.Slots[3] = 200;
        world.Set(bag, filled);
        Assert.Equal([0u, 7u, 0u, 200u], (object[])world.Get(bag, Bag.Definition)!["slots"]!);
        var saved = SceneCodec.SaveScene(world).Scene;
        SceneCodec.LoadScene(world, saved, SceneLoadMode.Replace);
        Assert.True(Query<Bag>.In(world).TryFirst(out var loaded));
        Assert.Equal((7, 200), (loaded.Slots[1], loaded.Slots[3]));
    }
}
