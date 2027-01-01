using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class StateTreeTests
{
    private const string Path = "Assets/Guard.statetree";
    private const string Reference = "icicle.stateTree:" + Path;

    private static readonly ComponentDefinition Alive = ComponentDefinition.DefineTag("mygame.Alive");
    private static readonly ComponentDefinition Walk = ComponentDefinition.Define("mygame.Walk", ComponentSchema.Create(
        ("speed", FieldSchema.F32.Default(1f)), ("done", FieldSchema.F32)));
    private static readonly ComponentDefinition Wait = ComponentDefinition.DefineTag("mygame.Wait");
    private static readonly ComponentDefinition Chase = ComponentDefinition.Define("mygame.Chase", ComponentSchema.Create(("speed", FieldSchema.F32)), track: true);
    private static readonly ComponentDefinition Dead = ComponentDefinition.DefineTag("mygame.Dead");
    private static readonly ComponentDefinition Health = ComponentDefinition.Define("mygame.Health", ComponentSchema.Create(
        ("value", FieldSchema.I32.Default(100)), ("kind", FieldSchema.EnumOf("flesh", "metal")), ("frozen", FieldSchema.Bool), ("name", FieldSchema.FixedString(16))));
    private static readonly ComponentDefinition Target = ComponentDefinition.Define("mygame.Target", ComponentSchema.Create(
        ("entity", FieldSchema.EntityRef), ("home", FieldSchema.Vec3f)));
    private static readonly ComponentDefinition Lamp = ComponentDefinition.Define("mygame.Lamp", ComponentSchema.Create(("power", FieldSchema.F32)), requires: [CoreComponents.Transform]);
    private static readonly ComponentDefinition TripState = ComponentDefinition.Define("mygame.TripState", ComponentSchema.Create(("arrived", FieldSchema.Bool)), derived: true);
    private static readonly ComponentDefinition Trip = ComponentDefinition.Define("mygame.Trip", ComponentSchema.Create(("speed", FieldSchema.F32)), requires: [CoreComponents.Transform, TripState]);

    private const string Guard = """
        format = "icicle.stateTree@1"

        [[states]]
        name = "Dead"
        when = [{ component = "mygame.Health", field = "value", op = "atMost", value = 0 }]
        [states.components."mygame.Dead"]

        [[states]]
        name = "Life"
        [states.components."mygame.Alive"]

        [[states]]
        name = "Patrol"
        parent = "Life"

        [[states]]
        name = "Walk"
        parent = "Patrol"
        [states.components."mygame.Walk"]
        speed = 2.0
        [[states.transitions]]
        to = "Wait"
        when = [{ component = "mygame.Walk", field = "done", op = "atLeast", value = 1.0 }]

        [[states]]
        name = "Wait"
        parent = "Patrol"
        [states.components."mygame.Wait"]
        [[states.transitions]]
        to = "Patrol"
        after = 0.5

        [[states]]
        name = "Chase"
        parent = "Life"
        [states.components."mygame.Chase"]
        speed = 6.0
        [[states.transitions]]
        to = "Patrol"
        on = "lostPlayer"

        [[transitions]]
        to = "Dead"
        when = [{ component = "mygame.Health", field = "value", op = "atMost", value = 0 }]

        [[transitions]]
        to = "Chase"
        on = "sawPlayer"
        """;

    private sealed class Rig(App app, uint tree, MemoryAssetSource files) : IAsyncDisposable
    {
        public App App => app;
        public World World => app.World;
        public uint Tree => tree;
        public Entity Guard { get; set; }

        /// <summary>What is active, outermost first, and the Components of the game that the Entity has.</summary>
        public string Now => $"{string.Join(" > ", StateTreePlugin.ActiveStates(World, Guard))} | {string.Join(" ", new[] { Alive, Walk, Wait, Chase, Dead }.Where(c => World.Get(Guard, c) is not null).Select(static c => c.Id[7..]))}";

        public void Send(string name, Entity? to = null) =>
            World.Messages.Write(StateTreePlugin.Event, new Dictionary<string, object?> { ["entity"] = to ?? Guard, ["name"] = name });

        public void Step(double dt = 0.1) => app.Step(dt);

        /// <summary>Another text for the file, or another file.</summary>
        public async Task<uint> WriteAsync(string text, string path = Path)
        {
            files.SetText(path, text);
            var handle = path == Path ? app.Assets.Reload(Reference) : app.Assets.Load("icicle.stateTree:" + path);
            await app.Assets.SettledAsync();
            Step(0);
            return handle;
        }

        public string Log => string.Join("\n", app.Log.Read().Records.Where(static r => r.Level == LogLevel.Error).Select(static r => r.Message));

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static async Task<Rig> StartAsync(string text = Guard, AppMode mode = AppMode.Play, ExecutorMode executor = ExecutorMode.Single)
    {
        var files = MemoryAssetSource.FromText("mygame.files", new Dictionary<string, string> { [Path] = text });
        var app = App.Create(new AppOptions(
            [
                StateTreePlugin.Instance, InspectionPlugin.Instance,
                new PluginDefinition("mygame", register: [Alive, Walk, Wait, Chase, Dead, Health, Target, Lamp, TripState, Trip, files]),
            ],
            Host: new MultithreadedHost(coreBudget: 2), ExecutorMode: executor, Mode: mode));
        await app.StartAsync();
        var tree = app.Assets.Load(Reference);
        await app.Assets.SettledAsync();
        app.Step(0);
        var rig = new Rig(app, tree, files);
        rig.Guard = app.World.Spawn(
            StateTreePlugin.Component.Init(("tree", tree)), Health.Init(), Target.Init(), CoreComponents.Transform.Init(new Transform()));
        return rig;
    }

    [Fact]
    public async Task TheFirstStateThatCanBeEnteredIsActiveWithEveryStateAroundIt()
    {
        await using var rig = await StartAsync();
        Assert.Equal(" | ", rig.Now);
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        Assert.Equal(2f, rig.World.Get(rig.Guard, Walk)!["speed"]);

        rig.Guard = rig.World.Spawn(StateTreePlugin.Component.Init(("tree", rig.Tree)), Health.Init(("value", 0)));
        rig.Step();
        Assert.Equal("Dead | Dead", rig.Now);
    }

    [Fact]
    public async Task AConditionTimeAndAnEventMoveItOn()
    {
        await using var rig = await StartAsync();
        rig.Step();
        rig.Step();
        rig.World.Insert(rig.Guard, Walk, new Dictionary<string, object?> { ["speed"] = 2f, ["done"] = 1f });
        rig.Step();
        Assert.Equal("Life > Patrol > Wait | Alive Wait", rig.Now);
        for (var i = 0; i < 4; i++) rig.Step();
        Assert.Equal("Life > Patrol > Wait | Alive Wait", rig.Now);
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        Assert.Equal(0f, rig.World.Get(rig.Guard, Walk)!["done"]);

        rig.Send("lostPlayer");
        rig.Send("sawPlayer", rig.World.Spawn());
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal("Life > Chase | Alive Chase", rig.Now);
        rig.Send("lostPlayer");
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
    }

    [Fact]
    public async Task ItGoesOnUntilNothingMovesItSoNothingFromOutsideIsLost()
    {
        await using var rig = await StartAsync();
        rig.Step();
        rig.World.Insert(rig.Guard, Walk, new Dictionary<string, object?> { ["done"] = 1f });
        rig.Send("sawPlayer");
        rig.World.Insert(rig.Guard, Health, new Dictionary<string, object?> { ["value"] = -5 });
        rig.Step();
        Assert.Equal("Dead | Dead", rig.Now);
        rig.Send("sawPlayer");
        rig.Step();
        // No way out of it says otherwise: the transition to Dead holds again at once.
        Assert.Equal("Dead | Dead", rig.Now);
    }

    [Fact]
    public async Task OnlyFromInsideDoesAnActiveStateStartOver()
    {
        await using var rig = await StartAsync();
        rig.Send("sawPlayer");
        rig.Step();
        rig.Step();
        rig.World.Insert(rig.Guard, Chase, new Dictionary<string, object?> { ["speed"] = 9f });
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal(9f, rig.World.Get(rig.Guard, Chase)!["speed"]);

        await using var again = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Chase"
            [states.components."mygame.Chase"]
            speed = 6.0
            [[states.transitions]]
            to = "Chase"
            on = "again"
            """);
        again.Step();
        again.World.Insert(again.Guard, Chase, new Dictionary<string, object?> { ["speed"] = 9f });
        again.Send("again");
        again.Step();
        Assert.Equal(6f, again.World.Get(again.Guard, Chase)!["speed"]);
    }

    [Fact]
    public async Task ATargetThatCannotBeEnteredLeavesItWhereItIsAndTheNextTransitionIsTried()
    {
        const string text = """
            format = "icicle.stateTree@1"
            [[states]]
            name = "Idle"
            [[states.transitions]]
            to = "Attack"
            on = "go"
            [[states.transitions]]
            to = "Hide"
            on = "go"
            when = [{ component = "mygame.Health", field = "frozen", op = "is", value = true }]
            [[states]]
            name = "Attack"
            [[states]]
            name = "Bite"
            parent = "Attack"
            when = [{ component = "mygame.Health", field = "kind", op = "is", value = "metal" }]
            [[states]]
            name = "Hide"
            """;
        await using var rig = await StartAsync(text);
        rig.Step();
        rig.Send("go");
        rig.Step();
        Assert.StartsWith("Idle |", rig.Now, StringComparison.Ordinal);
        rig.World.Insert(rig.Guard, Health, new Dictionary<string, object?> { ["frozen"] = true });
        rig.Send("go");
        rig.Step();
        Assert.StartsWith("Hide |", rig.Now, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ component = "mygame.Health", field = "value", op = "less", value = 100 }""", false)]
    [InlineData("""{ component = "mygame.Health", field = "value", op = "greater", value = 99 }""", true)]
    [InlineData("""{ component = "mygame.Health", field = "value", op = "isNot", value = 100 }""", false)]
    [InlineData("""{ component = "mygame.Health", field = "name", op = "is", value = "Bob" }""", true)]
    [InlineData("""{ component = "mygame.Health", field = "kind", op = "isNot", value = "metal" }""", true)]
    [InlineData("""{ component = "mygame.Health", op = "present" }""", true)]
    [InlineData("""{ component = "mygame.Dead", op = "present" }""", false)]
    [InlineData("""{ component = "mygame.Dead", op = "absent" }""", true)]
    // What a Component says that is not there is neither one thing nor the other.
    [InlineData("""{ component = "mygame.Chase", field = "speed", op = "isNot", value = 3.0 }""", false)]
    // From (0, 0, 0) to the player at (3, 0, 4), and to a place at (0, 2, 0).
    [InlineData("""{ component = "mygame.Target", field = "entity", op = "closer", value = 5.1 }""", true)]
    [InlineData("""{ component = "mygame.Target", field = "entity", op = "farther", value = 5.1 }""", false)]
    [InlineData("""{ component = "mygame.Target", field = "home", op = "closer", value = 1.9 }""", false)]
    [InlineData("""{ component = "mygame.Target", field = "home", op = "farther", value = 1.9 }""", true)]
    public async Task AConditionReadsAComponent(string condition, bool holds)
    {
        await using var rig = await StartAsync($"""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Yes"
            when = [{condition}]
            [[states]]
            name = "No"
            """);
        var player = rig.World.Spawn(CoreComponents.Transform.Init(new Transform { Translation = new Vector3(3, 0, 4) }));
        rig.World.Insert(rig.Guard, Health, new Dictionary<string, object?> { ["name"] = "Bob" });
        rig.World.Insert(rig.Guard, Target, new Dictionary<string, object?> { ["entity"] = player, ["home"] = new[] { 0f, 2f, 0f } });
        rig.Step();
        Assert.StartsWith(holds ? "Yes |" : "No |", rig.Now, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStateSetsFieldsOfWhatTheEntityHasWhenItIsEntered()
    {
        const string text = """
            format = "icicle.stateTree@1"
            [[states]]
            name = "Freeze"
            [states.set."mygame.Health"]
            frozen = true
            """;
        await using var rig = await StartAsync(text);
        rig.World.Insert(rig.Guard, Health, new Dictionary<string, object?> { ["value"] = 7 });
        rig.Step();
        var health = rig.World.Get(rig.Guard, Health)!;
        Assert.Equal((7, true), (health["value"], health["frozen"]));

        rig.World.Remove(rig.Guard, Health);
        rig.World.Insert(rig.Guard, StateTreePlugin.Component, new Dictionary<string, object?> { ["state"] = 0u });
        var error = Assert.ThrowsAny<Exception>(() => rig.Step());
        Assert.Contains($"State \"Freeze\" sets mygame.Health, which Entity {rig.Guard} does not have.", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryStateOnTheWayIsReallyEnteredAndLeft()
    {
        await using var rig = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Rest"
            [[states.transitions]]
            to = "Shout"
            on = "go"
            [[states]]
            name = "Shout"
            [states.set."mygame.Health"]
            frozen = true
            [states.components."mygame.Chase"]
            speed = 2.0
            [[states.transitions]]
            to = "Run"
            after = 0.0
            [[states]]
            name = "Run"
            [states.components."mygame.Chase"]
            """);
        var (added, removed) = (0ul, 0ul);
        rig.App.OnStep(() =>
        {
            var (a, b) = (rig.World.Messages.Live(LifecycleMessage.Added(Chase)), rig.World.Messages.Live(LifecycleMessage.Removed(Chase)));
            (added, removed) = ((ulong)(a.End - a.First), (ulong)(b.End - b.First));
        });
        rig.Step();
        rig.Send("go");
        rig.Step();
        Assert.Equal("Run | Chase", rig.Now);
        Assert.Equal(true, rig.World.Get(rig.Guard, Health)!["frozen"]);
        Assert.Equal(0f, rig.World.Get(rig.Guard, Chase)!["speed"]);
        Assert.Equal((2ul, 1ul), (added, removed));
    }

    [Fact]
    public async Task WhatTheRestOfTheEntityRequiresStaysWhenAStateIsLeft()
    {
        await using var rig = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Off"
            [[states.transitions]]
            to = "Low"
            on = "next"
            [[states]]
            name = "Low"
            [states.components."mygame.Lamp"]
            power = 1.0
            [[states.transitions]]
            to = "High"
            on = "next"
            [[states]]
            name = "High"
            [states.components."mygame.Lamp"]
            power = 2.0
            [[states.transitions]]
            to = "Off"
            on = "next"
            """);
        var there = new Transform { Translation = new Vector3(5, 6, 7) };
        rig.World.Insert(rig.Guard, CoreComponents.Transform.Init(there));
        var others = Enumerable.Range(0, 3).Select(_ => rig.World.Spawn(
            StateTreePlugin.Component.Init(("tree", rig.Tree)), Health.Init(), Target.Init(), CoreComponents.Transform.Init(there))).ToArray();
        Entity[] all = [rig.Guard, .. others];
        rig.Step();
        foreach (var (state, power) in new[] { ("Low", 1f), ("High", 2f), ("Off", (float?)null), ("Low", 1f) })
        {
            foreach (var each in all) rig.Send("next", each);
            rig.Step();
            foreach (var each in all)
            {
                Assert.Equal(state, Assert.Single(StateTreePlugin.ActiveStates(rig.World, each)));
                Assert.Equal(power, rig.World.Get(each, Lamp)?["power"]);
                var place = (float[])rig.World.Get(each, CoreComponents.GlobalTransform)!["matrix"]!;
                Assert.Equal((5f, 6f, 7f), (place[3], place[7], place[11]));
            }
        }
        Assert.Equal(4, rig.World.Archetypes.Where(static a => a.Has(StateTreePlugin.Component)).Sum(static a => a.Chunks.Sum(static c => c.Length)));
    }

    [Fact]
    public async Task ANewStateStartsWithItsOwnComponentsNotWithWhatTheLastOneFound()
    {
        await using var rig = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "ToGate"
            [states.components."mygame.Trip"]
            [[states.transitions]]
            to = "ToTower"
            when = [{ component = "mygame.TripState", field = "arrived", op = "is", value = true }]
            [[states]]
            name = "ToTower"
            [states.components."mygame.Trip"]
            [[states.transitions]]
            to = "ToGate"
            when = [{ component = "mygame.TripState", field = "arrived", op = "is", value = true }]
            """);
        rig.Step();
        foreach (var state in new[] { "ToTower", "ToGate" })
        {
            rig.World.Insert(rig.Guard, TripState, new Dictionary<string, object?> { ["arrived"] = true });
            rig.Step();
            Assert.Equal(state, Assert.Single(StateTreePlugin.ActiveStates(rig.World, rig.Guard)));
            Assert.Equal(false, rig.World.Get(rig.Guard, TripState)!["arrived"]);
        }
    }

    [Fact]
    public async Task AnEntityFieldThatAStateLeavesOutPointsAtNone()
    {
        await using var rig = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Look"
            [states.components."mygame.Target"]
            home = [1.0, 0.0, 0.0]
            """);
        rig.Step();
        Assert.Equal(Entity.None, rig.World.Get(rig.Guard, Target)!["entity"]);
    }

    [Fact]
    public async Task AChangedFileIsEnteredAnewInTheSameState()
    {
        await using var rig = await StartAsync();
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);

        // Walk gives something else, and has a state inside.
        var changed = Guard.Replace("""
            [states.components."mygame.Walk"]
            speed = 2.0
            """, """
            [states.components."mygame.Wait"]
            """, StringComparison.Ordinal).Replace("\n[[transitions]]\nto = \"Dead\"", "\n[[states]]\nname = \"Stroll\"\nparent = \"Walk\"\n\n[[transitions]]\nto = \"Dead\"", StringComparison.Ordinal);
        await rig.WriteAsync(changed);
        rig.Step();
        Assert.Equal("Life > Patrol > Walk > Stroll | Alive Wait", rig.Now);

        // Without that state it starts over.
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal("Life > Chase | Alive Chase", rig.Now);
        await rig.WriteAsync(Guard.Replace("\"Chase\"", "\"Hunt\"", StringComparison.Ordinal));
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        Assert.Equal(1, rig.World.Archetypes.Where(static a => a.Has(StateTreePlugin.Component)).Sum(static a => a.Chunks.Sum(static c => c.Length)));
    }

    [Fact]
    public async Task AnotherTreeStartsFromItsBeginning()
    {
        await using var rig = await StartAsync();
        rig.Step();
        var other = await rig.WriteAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Rest"
            [states.components."mygame.Wait"]
            [[states]]
            name = "Walk"
            """, "Assets/Other.statetree");
        rig.World.Insert(rig.Guard, StateTreePlugin.Component, new Dictionary<string, object?> { ["tree"] = other });
        rig.Step();
        Assert.Equal("Rest | Wait", rig.Now);
    }

    [Fact]
    public async Task AWorldThatWentBackGoesOnInTheTreeThatItHadThen()
    {
        await using var rig = await StartAsync();
        var other = await rig.WriteAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "Rest"
            [states.components."mygame.Wait"]
            [[states.transitions]]
            to = "Watch"
            on = "sawPlayer"
            [[states]]
            name = "Watch"
            """, "Assets/Other.statetree");
        void Take(uint tree) => rig.World.Insert(rig.Guard, StateTreePlugin.Component, new Dictionary<string, object?> { ["tree"] = tree });
        rig.Step();
        using var walking = rig.App.Capture();
        Take(other);
        rig.Step();
        rig.Send("sawPlayer");
        rig.Step();
        using var watching = rig.App.Capture();
        for (var i = 0; i < 2; i++)
        {
            Take(rig.Tree);
            rig.Step();
            Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);

            rig.App.GoBack(watching);
            rig.Step();
            Assert.Equal("Watch | ", rig.Now);
        }
    }

    [Fact]
    public async Task GoingRoundAndRoundInOneStepIsAnError()
    {
        await using var rig = await StartAsync("""
            format = "icicle.stateTree@1"
            [[states]]
            name = "A"
            [[states.transitions]]
            to = "B"
            when = [{ component = "mygame.Health", op = "present" }]
            [[states]]
            name = "B"
            [[states.transitions]]
            to = "A"
            when = [{ component = "mygame.Health", op = "present" }]
            """);
        var error = Assert.ThrowsAny<Exception>(() => rig.Step());
        Assert.Contains($"The State Tree of Entity {rig.Guard} does not settle: after 16 transitions in one Step it goes from \"A\" to \"B\".", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[[states]]\nname = \"A\"\n[[states]]\nname = \"A\"", "there are two states \"A\"")]
    [InlineData("[[states]]\nname = \"A\"\n[[states.transitions]]\nto = \"A\"\non = \"一个名字太长太长的事件\"", "transition 1 of state \"A\": \"一个名字太长太长的事件\" is longer than the 32 bytes of an event")]
    [InlineData("[[states]]\nname = \"A\"\nparent = \"B\"", "state \"A\": there is no parent \"B\"")]
    [InlineData("[[states]]\nname = \"A\"\nparent = \"B\"\n[[states]]\nname = \"B\"\nparent = \"A\"", "state \"A\" is inside itself")]
    [InlineData("[[states]]\nname = \"A\"\n[[transitions]]\nto = \"B\"\non = \"x\"", "transition 1 of the tree: there is no state \"B\"")]
    [InlineData("[[states]]\nname = \"A\"\n[[states.transitions]]\nto = \"A\"", "transition 1 of state \"A\": needs on, after or when")]
    [InlineData("[[states]]\nname = \"A\"\nspeed = 1", "state \"A\": \"speed\" is not one of name, parent, when, components, set, transitions")]
    [InlineData("[[states]]\nname = \"A\"\n[states.components.\"mygame.Walk\"]\n[[states]]\nname = \"B\"\nparent = \"A\"\n[states.components.\"mygame.Walk\"]", "states \"A\" and \"B\", which is inside it, both give mygame.Walk")]
    [InlineData("[[states]]\nname = \"A\"\n[states.components.\"mygame.Wlak\"]", "state \"A\": there is no Component \"mygame.Wlak\"")]
    [InlineData("[[states]]\nname = \"A\"\n[states.components.\"mygame.Walk\"]\nsped = 1", "components.mygame.Walk.sped is not a field")]
    [InlineData("[[states]]\nname = \"A\"\nwhen = [{ component = \"mygame.Health\", field = \"kind\", op = \"less\", value = 1 }]", "condition 1 of state \"A\": less does not work on mygame.Health.kind")]
    [InlineData("[[states]]\nname = \"A\"\nwhen = [{ component = \"mygame.Health\", field = \"kind\", op = \"is\", value = \"wood\" }]", "kind must be one of flesh, metal")]
    [InlineData("[[states]]\nname = \"A\"\nwhen = [{ component = \"mygame.Health\", op = \"is\", value = 1 }]", "condition 1 of state \"A\": is needs a field")]
    public async Task ATreeThatMakesNoSenseIsNotLoaded(string text, string why)
    {
        await using var rig = await StartAsync("format = \"icicle.stateTree@1\"\n" + text);
        Assert.Equal(AssetState.Failed, rig.App.Assets.GetState(rig.Tree));
        Assert.Contains(why, rig.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsWrittenIsReadBack()
    {
        var json = StateTree.Parse(TomlCodec.Parse(Guard)).ToJson();
        Assert.True(JsonNode.DeepEquals(TomlCodec.Parse(Guard), json), JsonUtil.ToCompactJson(json));
        Assert.True(JsonNode.DeepEquals(json, StateTree.Parse(TomlCodec.Parse(TomlCodec.Emit(json))).ToJson()));
    }

    [Fact]
    public async Task ItStandsStillInAnEditAppAndWhileItIsOff()
    {
        await using var edited = await StartAsync(mode: AppMode.Edit);
        edited.Step(0);
        Assert.Equal(" | ", edited.Now);

        await using var rig = await StartAsync();
        rig.Step();
        void Enable(bool on) => rig.World.Insert(rig.Guard, StateTreePlugin.Component, new Dictionary<string, object?>(rig.World.Get(rig.Guard, StateTreePlugin.Component)!) { ["enabled"] = on });
        Enable(false);
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        Enable(true);
        rig.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", rig.Now);
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal("Life > Chase | Alive Chase", rig.Now);
    }

    [Fact]
    public async Task ASavedSceneGoesOnWhereItWasAndBothExecutorsAgree()
    {
        await using var rig = await StartAsync();
        await using var other = await StartAsync(executor: ExecutorMode.Parallel);
        foreach (var each in new[] { rig, other })
        {
            each.World.Insert(each.Guard, CoreComponents.SceneId, "guard");
            each.Step();
            each.World.Insert(each.Guard, Walk, new Dictionary<string, object?> { ["done"] = 1f });
            each.Step();
            each.Step(0.4);
        }
        string Hash(Rig of) => WorldHasher.Compute(of.World).Hash;
        Assert.Equal(Hash(rig), Hash(other));

        var saved = SceneCodec.SaveScene(rig.App).Scene;
        await using var loaded = await StartAsync();
        loaded.World.Despawn(loaded.Guard);
        loaded.Guard = Assert.Single(SceneCodec.LoadScene(loaded.World, saved));
        Assert.Equal("Life > Patrol > Wait | Alive Wait", loaded.Now);
        loaded.Step();
        Assert.Equal("Life > Patrol > Walk | Alive Walk", loaded.Now);
    }

    private static string[] RecentOf(JsonNode state) =>
        [.. state["recent"]!.AsArray().Select(static r => $"{r!["from"]?.GetValue<string>() ?? "start"} -> {r["to"]!.GetValue<string>()}: {r["why"]!.GetValue<string>()}")];

    [Fact]
    public async Task TheLastTransitionsGoBackWithTheSteps()
    {
        await using var rig = await StartAsync();
        var client = new ProtocolClient(rig.App.Inspection.CreateHandler());
        async Task<string[]> RecentAsync() => RecentOf((await client.CallAsync("ai.state_tree", new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(rig.Guard) }))!);
        rig.Step();
        var before = rig.App.Capture();
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal(["start -> Walk: it started", "Walk -> Chase: on sawPlayer"], await RecentAsync());

        rig.App.GoBack(before);
        Assert.Equal(["start -> Walk: it started"], await RecentAsync());
        rig.Step();
        rig.Send("sawPlayer");
        rig.Step();
        Assert.Equal(["start -> Walk: it started", "Walk -> Chase: on sawPlayer"], await RecentAsync());
    }

    [Fact]
    public async Task TheProtocolTellsWhatIsActiveAndWhyAndSendsEvents()
    {
        await using var rig = await StartAsync();
        rig.Step();
        rig.World.Insert(rig.Guard, Walk, new Dictionary<string, object?> { ["done"] = 1f });
        rig.Step();
        rig.Step(0.25);
        var client = new ProtocolClient(rig.App.Inspection.CreateHandler());
        var entity = ValueCodec.EncodeEntityId(rig.Guard);
        async Task<JsonNode> StateAsync() => (await client.CallAsync("ai.state_tree", new JsonObject { ["entity"] = entity.DeepClone() }))!;

        var state = await StateAsync();
        Assert.Equal(Reference, state["tree"]!.GetValue<string>());
        Assert.Equal("""[{"name":"Life","seconds":0.35},{"name":"Patrol","seconds":0.35},{"name":"Wait","seconds":0.25}]""", JsonUtil.ToCompactJson(state["active"]));
        Assert.Equal(
            ["start -> Walk: it started", "Walk -> Wait: mygame.Walk.done atLeast 1"],
            RecentOf(state));

        await client.CallAsync("ai.send_event", new JsonObject { ["entity"] = entity.DeepClone(), ["event"] = "sawPlayer" });
        rig.Step();
        Assert.Equal("Life > Chase | Alive Chase", rig.Now);
        Assert.Equal("on sawPlayer", (await StateAsync())["recent"]!.AsArray()[^1]!["why"]!.GetValue<string>());
    }
}
