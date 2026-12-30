using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Animation.Tests;

public sealed class AnimationSlotsTests
{
    private const string HitRef = "icicle.animationClip:anims/hit.anim";
    private const string HoldRef = "icicle.animationClip:anims/hold.anim";
    private const uint Unloaded = 0xFFFF_0001u;

    private static async Task<(App App, uint Hit, uint Hold)> StartAsync()
    {
        var targetId = AnimationCodec.TargetId("Part");
        byte[] Clip(params AnimationEventData[] events) => Encoding.UTF8.GetBytes(AnimationCodec.ToToml(new AnimationClipData(
            [new AnimationChannelData(targetId, "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
            Duration: 1f,
            Events: events)));
        var source = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/hit.anim"] = Clip(new AnimationEventData(0.25f, "hit")),
            ["anims/hold.anim"] = Clip(),
        });
        var app = App.Create(new AppOptions(Plugins:
        [
            TransformPlugin.Instance,
            AnimationPlugin.Instance,
            InspectionPlugin.Instance,
            new PluginDefinition("test.assets", register: [source]),
        ]));
        await app.StartAsync();
        var hit = app.Assets.Load(HitRef);
        var hold = app.Assets.Load(HoldRef);
        await app.Assets.SettledAsync();
        app.Step(0.0); // commits the loaded clips
        return (app, hit, hold);
    }

    private static uint[] PlayerRow() => new uint[AnimationComponents.AnimationPlayer.Schema.StrideWords];

    private static uint[] LayersRow() => new uint[AnimationComponents.AnimationLayers.Schema.StrideWords];

    private static MessageWriter Collect(MessageDefinition message, List<IReadOnlyDictionary<string, object?>> into) =>
        new((_, words) => into.Add(message.Schema.ReadRecord(words, 0)), message);

    /// <summary>
    /// Every read here initialises the animation types' static fields, so each case loads its own copy of the engine
    /// and touches another type first.
    /// </summary>
    [Theory]
    [InlineData(typeof(AnimationComponents))]
    [InlineData(typeof(AnimationSlots))]
    [InlineData(typeof(AnimationPlugin))]
    public async Task StoredPlayerAndLayersReadBackBeforeAnyAnimationSystemRunsWhicheverTypeInitialisesFirst(Type first)
    {
#pragma warning disable IL2026, IL2059, IL2075, IL3000 // Test assemblies are neither trimmed nor published as one file.
        var fresh = new FreshEngine();
        var engine = fresh.LoadFromAssemblyPath(first.Assembly.Location);
        RuntimeHelpers.RunClassConstructor(engine.GetType(first.FullName!, throwOnError: true)!.TypeHandle);
        var probe = fresh.LoadFromAssemblyPath(typeof(AnimationSlotsTests).Assembly.Location)
            .GetType(typeof(AnimationSlotsTests).FullName!, throwOnError: true)!
            .GetMethod(nameof(ReadStoredRowsBeforeTheFirstStepAsync), BindingFlags.Static | BindingFlags.NonPublic)!;
#pragma warning restore IL2026, IL2059, IL2075, IL3000

        Assert.Equal(
            [
                "clips 5 7 9 11, time <0.25, 0.5, 0.75, 1>, speed <1, -2, 3, 0.5>, weight <0.5, 0.75, 0.25, 1>, rate <1, -4, 2, -1>, modes 0 1 1 0",
                """{"index":0,"name":"upper","blendMode":"override","weight":0.25,"state":"aim","stateIndex":0,"stateTime":1.5,"nextState":"fire","nextStateIndex":1,"transitioning":true,"transitionTime":0.5,"transitionDuration":2,"transitionProgress":0.25}""",
                """{"index":1,"name":"recoil","blendMode":"additive","weight":3,"state":"kick","stateIndex":-1,"stateTime":0,"nextState":null,"nextStateIndex":-1,"transitioning":false,"transitionTime":0,"transitionDuration":0,"transitionProgress":0}""",
                // Without a stored row a layer reads as the graph defines it.
                """{"index":0,"name":"upper","blendMode":"override","weight":0.5,"state":"aim","stateIndex":-1,"stateTime":0,"nextState":null,"nextStateIndex":-1,"transitioning":false,"transitionTime":0,"transitionDuration":0,"transitionProgress":0}""",
            ],
            await (Task<string[]>)probe.Invoke(null, null)!);
    }

    private static async Task<string[]> ReadStoredRowsBeforeTheFirstStepAsync()
    {
        var graph = """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[states]]
            name = "idle"
            clip = "a.anim"

            [[layers]]
            name = "upper"
            weight = 0.5
            defaultState = "aim"

            [[layers.states]]
            name = "aim"
            clip = "a.anim"

            [[layers.states]]
            name = "fire"
            clip = "a.anim"

            [[layers]]
            name = "recoil"
            defaultState = "kick"

            [[layers.states]]
            name = "kick"
            clip = "a.anim"
            """;
        await using var app = App.Create(new AppOptions(Plugins: [TransformPlugin.Instance, AnimationPlugin.Instance, InspectionPlugin.Instance]));
        await app.StartAsync();
        var handle = app.Assets.Create($"{AnimationGraphCodec.KindId}:#g", AnimationGraphCodec.Resolve(AnimationGraphCodec.FromToml(graph), _ => 1u));
        app.Assets.ApplyPending();
        var hero = app.World.Spawn(
            AnimationComponents.AnimationController.Init(("graph", handle)),
            AnimationComponents.AnimationPlayer.Init(
                ("clip", new uint[] { 5, 7, 9, 11 }),
                ("time", new[] { 0.25f, 0.5f, 0.75f, 1f }),
                ("speed", new[] { 1f, -2f, 3f, 0.5f }),
                ("weight", new[] { 0.5f, 0.75f, 0.25f, 1f }),
                ("weightRate", new[] { 1f, -4f, 2f, -1f }),
                ("mode", new[] { "loop", "once", "once", "loop" })),
            AnimationComponents.AnimationLayers.Init(
                ("stateIndex", new[] { 0, -1, -1 }),
                ("nextStateIndex", new[] { 1, -1, -1 }),
                ("stateTime", new[] { 1.5f, 0f, 0f }),
                ("transitionTime", new[] { 0.5f, 0f, 0f }),
                ("transitionDuration", new[] { 2f, 0f, 0f }),
                ("layerWeight", new[] { 0.25f, 3f, 1f }),
                ("blendMode", new[] { "override", "additive", "override" })));
        var bare = app.World.Spawn(AnimationComponents.AnimationController.Init(("graph", handle)));

        Assert.True(app.World.TryGet(hero, AnimationComponents.AnimationPlayer, out var p));
        app.World.Set(bare, AnimationComponents.AnimationPlayer, p);
        Assert.True(app.World.TryGet(bare, AnimationComponents.AnimationPlayer, out var copy));
        Assert.True(MemoryMarshal.AsBytes(new ReadOnlySpan<AnimationPlayer>(in p)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<AnimationPlayer>(in copy))));
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        static System.Numerics.Vector4 Four(PerSlot<float> of) => new(of[0], of[1], of[2], of[3]);
        async Task<IEnumerable<string>> Layers(Entity entity) =>
            (await client.CallAsync("animation.controller_state", new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(entity) }))!["layers"]!
                .AsArray().Select(static l => l!.ToJsonString());
        return
        [
            FormattableString.Invariant($"clips {p.Clip[0].Value} {p.Clip[1].Value} {p.Clip[2].Value} {p.Clip[3].Value}, time {Four(p.Time)}, speed {Four(p.Speed)}, weight {Four(p.Weight)}, rate {Four(p.WeightRate)}, modes {(uint)p.Mode[0]} {(uint)p.Mode[1]} {(uint)p.Mode[2]} {(uint)p.Mode[3]}"),
            .. await Layers(hero),
            (await Layers(bare)).First(),
        ];
    }

    /// <summary>Loads its own copy of every engine assembly, so their static fields start uninitialised.</summary>
    private sealed class FreshEngine() : AssemblyLoadContext("fresh engine")
    {
#pragma warning disable IL2026 // Test assemblies are not trimmed.
        protected override Assembly? Load(AssemblyName name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, $"{name.Name}.dll");
            return name.Name!.StartsWith("Icicle.", StringComparison.Ordinal) && File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
#pragma warning restore IL2026
    }

    [Fact]
    public async Task NonFiniteOrNonPositiveWeightsNeverMakeASlotLiveOrEmitEvents()
    {
        var (app, hit, _) = await StartAsync();
        await using var _app = app;
        var entity = app.World.Spawn();
        var events = new List<IReadOnlyDictionary<string, object?>>();
        var finished = new List<IReadOnlyDictionary<string, object?>>();

        var player = AnimationSlots.Player(PlayerRow(), 0);
        player.Play(0, hit, "loop", 1f, float.NaN);
        player.Play(1, hit, "loop", 1f, float.PositiveInfinity);
        player.Play(2, hit, "loop", 1f, 0f);
        player.Play(3, hit, "loop", 1f, -1f);
        player.Advance(0.5f, app.Assets, entity, Collect(AnimationComponents.AnimationEvent, events), Collect(AnimationComponents.AnimationFinished, finished));
        for (var s = 0; s < AnimationSlots.Count; s++)
        {
            Assert.False(player.IsLive(s));
            Assert.Equal(0.5f, player.Time(s));
        }
        Assert.Empty(events);

        var layers = AnimationSlots.Layers(LayersRow(), 0);
        layers.Play(0, 0, hit, "loop", 1f, 1f, layerWeight: 1f, "override");
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f })
        {
            layers.SetWeight(0, bad, blendMode: 0u);
            Assert.Equal(0f, layers.Weight(0));
            Assert.False(layers.Slots(0).IsLive(0));
            layers.Slots(0).Advance(0.5f, app.Assets, entity, Collect(AnimationComponents.AnimationEvent, events), Collect(AnimationComponents.AnimationFinished, finished));
        }
        Assert.Empty(events);

        // A finite layer weight above 1 clamps, and the slot becomes live again.
        layers.SetWeight(0, 3f, blendMode: 0u);
        Assert.Equal(1f, layers.Weight(0));
        Assert.True(layers.Slots(0).IsLive(0));
        layers.Slots(0).Advance(0.5f, app.Assets, entity, Collect(AnimationComponents.AnimationEvent, events), Collect(AnimationComponents.AnimationFinished, finished));
        Assert.Single(events);
        Assert.Empty(finished);
    }

    [Fact]
    public async Task CrossfadeMovesWeightFromPlayingSlotsToTheNewClipOverItsDuration()
    {
        var (app, hit, hold) = await StartAsync();
        await using var _app = app;
        var entity = app.World.Spawn();
        var events = new List<IReadOnlyDictionary<string, object?>>();
        var finished = new List<IReadOnlyDictionary<string, object?>>();
        var ev = Collect(AnimationComponents.AnimationEvent, events);
        var fin = Collect(AnimationComponents.AnimationFinished, finished);

        var player = AnimationSlots.Player(PlayerRow(), 0);
        player.Play(0, hold, "loop", 1f, 1f);
        Assert.Equal(1, player.Crossfade(hit, 1f, "loop", 1f));
        Assert.Equal(-1f, player.WeightRate(0));
        Assert.Equal(0f, player.Weight(1));
        Assert.Equal(1f, player.WeightRate(1));

        player.Advance(0.5f, app.Assets, entity, ev, fin);
        Assert.Equal(0.5f, player.Weight(0), 4);
        Assert.Equal(0.5f, player.Weight(1), 4);

        // The fade-out reaching 0 empties its slot; the fade-in caps at 1 and stops ramping.
        player.Advance(0.6f, app.Assets, entity, ev, fin);
        Assert.Equal(0u, player.Clip(0));
        Assert.Equal(0f, player.Weight(0));
        Assert.Equal(hit, player.Clip(1));
        Assert.Equal(1f, player.Weight(1));
        Assert.Equal(0f, player.WeightRate(1));

        // With every slot taken, an instant crossfade replaces the lightest slot and empties the others.
        player.Play(0, hold, "loop", 1f, 0.3f);
        player.Play(2, hold, "loop", 1f, 0.2f);
        player.Play(3, hold, "loop", 1f, 0.4f);
        Assert.Equal(2, player.Crossfade(hold, 0f, "once", 2f));
        for (var s = 0; s < AnimationSlots.Count; s++)
            Assert.Equal(s == 2 ? hold : 0u, player.Clip(s));
        Assert.Equal(1f, player.Weight(2));
        Assert.Equal(0f, player.WeightRate(2));
        Assert.Equal(2f, player.Speed(2));
        Assert.False(player.Loops(2));
    }

    [Fact]
    public async Task BaseAndOverlaySlotsTagEventsWithTheirLayerAndOnlyBaseSlotsReportFinished()
    {
        var (app, hit, _) = await StartAsync();
        await using var _app = app;
        var entity = app.World.Spawn();
        var events = new List<IReadOnlyDictionary<string, object?>>();
        var finished = new List<IReadOnlyDictionary<string, object?>>();
        var ev = Collect(AnimationComponents.AnimationEvent, events);
        var fin = Collect(AnimationComponents.AnimationFinished, finished);

        var player = AnimationSlots.Player(PlayerRow(), 0);
        var layers = AnimationSlots.Layers(LayersRow(), 0);
        player.Play(1, hit, "once", 1f, 1f);
        layers.Play(1, 2, hit, "once", 1f, 1f, layerWeight: 0.75f, "additive");
        layers.Play(2, 0, hit, "once", 1f, 1f, layerWeight: 0f, "override");

        player.Advance(1.1f, app.Assets, entity, ev, fin);
        for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
            layers.Slots(l).Advance(1.1f, app.Assets, entity, ev, fin);

        Assert.Equal(2, events.Count);
        Assert.Equal((0u, 1u), ((uint)events[0]["layer"]!, (uint)events[0]["slot"]!));
        Assert.Equal((2u, 2u), ((uint)events[1]["layer"]!, (uint)events[1]["slot"]!));
        Assert.Single(finished);
        Assert.Equal(1u, (uint)finished[0]["slot"]!);

        // A zero-weight layer stays silent while its time still advances.
        Assert.Equal(1f, layers.Slots(2).Time(0));
        Assert.Equal(1u, layers.BlendMode(1));
        Assert.Equal(0u, layers.BlendMode(2));
    }

    [Fact]
    public async Task ReconcileKeepsLiveDesiredClipsMergedByClipCarriesTheirTimesAndEmptiesTheRest()
    {
        var (app, hit, hold) = await StartAsync();
        await using var _app = app;
        var entity = app.World.Spawn();
        var ev = Collect(AnimationComponents.AnimationEvent, []);
        var fin = Collect(AnimationComponents.AnimationFinished, []);
        DesiredSlot[] desired =
        [
            new(hold, 0.25f, 1f, 0u),
            new(hit, float.NaN, 1f, 0u),
            new(hold, 0.5f, 4f, 1u),
            new(0u, 1f, 1f, 0u),
            new(hit, 0.25f, 2f, 0u),
            new(Unloaded, 0.5f, 1f, 0u),
        ];

        var layers = AnimationSlots.Layers(LayersRow(), 0);
        layers.Play(0, 3, hit, "loop", 1f, 1f, layerWeight: 1f, "override");
        layers.Play(2, 3, hit, "loop", 1f, 1f, layerWeight: 1f, "override");
        Check(AnimationSlots.Player(PlayerRow(), 0));
        Check(layers.Slots(1));

        // Reconciling one layer leaves its neighbours alone.
        Assert.Equal(hit, layers.Slots(0).Clip(3));
        Assert.Equal(hit, layers.Slots(2).Clip(3));

        void Check(AnimationSlots.SlotGroup slots)
        {
            slots.Play(3, hold, "loop", 1f, 1f);
            slots.Play(1, hit, "loop", 3f, 1f);
            slots.Advance(0.4f, app.Assets, entity, ev, fin);

            slots.Reconcile(desired, resetTimes: false);
            Assert.Equal(hold, slots.Clip(0));
            Assert.Equal(0.75f, slots.Weight(0), 5);
            Assert.Equal(3f, slots.Speed(0), 5);
            Assert.False(slots.Loops(0));
            Assert.Equal(0.4f, slots.Time(0), 5);
            Assert.Equal(hit, slots.Clip(1));
            Assert.Equal(0.25f, slots.Weight(1));
            Assert.Equal(2f, slots.Speed(1));
            Assert.Equal(0.2f, slots.Time(1), 5);
            Assert.Equal(Unloaded, slots.Clip(2));
            Assert.Equal(0f, slots.Time(2));
            for (var s = 3; s < AnimationSlots.Count; s++)
            {
                Assert.Equal(0u, slots.Clip(s));
                Assert.Equal(0f, slots.Weight(s));
                Assert.Equal(1f, slots.Speed(s));
                Assert.True(slots.Loops(s));
            }
            for (var s = 0; s < AnimationSlots.Count; s++) Assert.Equal(0f, slots.WeightRate(s));

            slots.Reconcile(desired, resetTimes: true);
            Assert.Equal(0f, slots.Time(0));
            Assert.Equal(0f, slots.Time(1));
        }
    }

    [Fact]
    public async Task AssignClipFillsTheFirstEmptySlotAtFullWeightAndItsInverseUndoesIt()
    {
        var (app, hit, hold) = await StartAsync();
        await using var _app = app;
        var root = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        app.World.Spawn(CoreComponents.SceneId.Init("bare"), CoreComponents.Transform.Init());
        AnimationCodec.Play(app.World, root, hold, slot: 0, weight: 1f);
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        var assigned = (JsonObject)(await client.CallAsync("animation.assign_clip", new JsonObject
        {
            ["entity"] = "hero",
            ["clip"] = HitRef,
        }))!;
        Assert.Equal(1, assigned["slot"]!.GetValue<int>());
        var slots = AnimationSlots.Player(app.World, root);
        Assert.Equal((hold, 1f), (slots.Clip(0), slots.Weight(0)));
        Assert.Equal((hit, 1f), (slots.Clip(1), slots.Weight(1)));

        await client.CallAsync("world.apply", new JsonObject { ["ops"] = assigned["inverse"]!.DeepClone() });
        slots = AnimationSlots.Player(app.World, root);
        Assert.Equal((hold, 1f), (slots.Clip(0), slots.Weight(0)));
        Assert.Equal((0u, 0f), (slots.Clip(1), slots.Weight(1)));

        // With every slot taken, slot 0 is replaced and keeps its weight.
        AnimationCodec.Play(app.World, root, hold, slot: 0, weight: 0.25f);
        for (var s = 1; s < AnimationSlots.Count; s++) AnimationCodec.Play(app.World, root, hold, slot: s, weight: 0.5f);
        assigned = (JsonObject)(await client.CallAsync("animation.assign_clip", new JsonObject
        {
            ["entity"] = "hero",
            ["clip"] = HitRef,
        }))!;
        Assert.Equal(0, assigned["slot"]!.GetValue<int>());
        slots = AnimationSlots.Player(app.World, root);
        Assert.Equal((hit, 0.25f), (slots.Clip(0), slots.Weight(0)));

        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("animation.assign_clip", new JsonObject
        {
            ["entity"] = "bare",
            ["clip"] = HitRef,
        }));
    }

    [Fact]
    public async Task FindPlayerKeepsReportingTheBoundPlayerAfterATargetIsReparentedUnderAnotherPlayer()
    {
        var (app, _, _) = await StartAsync();
        await using var _app = app;
        var first = app.World.Spawn(CoreComponents.SceneId.Init("first"), CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init());
        var second = app.World.Spawn(CoreComponents.SceneId.Init("second"), CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init());
        var part = app.World.Spawn(
            CoreComponents.SceneId.Init("part"),
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", first)),
            RigComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Part"))));
        app.Step(0.0);
        app.World.Insert(part, CoreComponents.ChildOf.Init(("parent", second)));
        app.Step(0.0);
        Assert.Equal(first, (Entity)app.World.Get(part, RigComponents.AnimationTarget)!["player"]!);
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        var found = (JsonObject)(await client.CallAsync("animation.find_player", new JsonObject { ["entity"] = "part" }))!;

        Assert.Equal("first", found["player"]!.GetValue<string>());
    }

    [Fact]
    public async Task FindPlayerReturnsThePlayerBindSystemBindsAndTheNearestSceneInstanceInsideNestedInstances()
    {
        var tipTag = ComponentDefinition.DefineTag("game.Tip");
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["anims/hit.anim"] = AnimationCodec.ToToml(new AnimationClipData(
                [new AnimationChannelData(AnimationCodec.TargetId("Part"), "translation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f])],
                Duration: 1f)),
            // A rig whose Player sits two ChildOf hops above the tip.
            ["assets/rig.scene"] = """
                id = "rig1234567"
                format = "icicle.scene@1"

                [components]
                "icicle.AnimationPlayer" = 1
                "icicle.AnimationTarget" = 1
                "icicle.ChildOf" = 1
                "game.Tip" = 1

                [[entities]]
                id = "rig"

                [entities.components."icicle.AnimationPlayer"]
                clip = ["icicle.animationClip:anims/hit.anim", "", "", ""]
                weight = [1.0, 0.0, 0.0, 0.0]

                [[entities]]
                id = "hand"

                [entities.components."icicle.ChildOf"]
                parent = "rig"

                [[entities]]
                id = "tip"

                [entities.components."icicle.ChildOf"]
                parent = "hand"

                [entities.components."icicle.AnimationTarget"]
                id = 1

                [entities.components."game.Tip"]
                """,
            // A stage with its own Player that holds the rig as a nested Scene Instance.
            ["assets/stage.scene"] = """
                id = "stage12345"
                format = "icicle.scene@1"

                [components]
                "icicle.AnimationPlayer" = 1
                "icicle.ChildOf" = 1
                "icicle.SceneInstance" = 1

                [[entities]]
                id = "stage"

                [entities.components."icicle.AnimationPlayer"]

                [[entities]]
                id = "nested"

                [entities.components."icicle.ChildOf"]
                parent = "stage"

                [entities.components."icicle.SceneInstance"]
                scene = "icicle.scene:assets/rig.scene"
                """,
        });
        await using var app = App.Create(new AppOptions(Plugins:
        [
            TransformPlugin.Instance,
            AnimationPlugin.Instance,
            InspectionPlugin.Instance,
            new PluginDefinition("game.rig", register: [tipTag, source]),
        ]));
        await app.StartAsync();
        var stage = app.Assets.Load("icicle.scene:assets/stage.scene");
        var rig = app.Assets.Load("icicle.scene:assets/rig.scene");
        app.Assets.Load(HitRef);
        await app.Assets.SettledAsync();
        app.World.Spawn(CoreComponents.SceneId.Init("level"), SceneComponents.SceneInstance.Init(("scene", stage)));
        for (var i = 0; i < 3; i++) app.Step(0.0);

        var tip = app.World.Archetypes.Where(a => a.Has(tipTag)).SelectMany(a => a.Chunks).SelectMany(c => c.Entities.ToArray()).Single();
        var bound = (Entity)app.World.Get(tip, RigComponents.AnimationTarget)!["player"]!;
        Assert.False(bound.IsNone);
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        async Task<JsonObject> FindAsync(JsonNode entity) =>
            (JsonObject)(await client.CallAsync("animation.find_player", new JsonObject { ["entity"] = entity }))!;
        Entity Resolve(JsonNode? entityRef) => ValueCodec.ResolveEntity(app.World, entityRef, "ref");

        // From the tip: the rig's Player (the one BindSystem bound) and the nested rig instance, not the stage's.
        var fromTip = await FindAsync(ValueCodec.EncodeEntityId(tip));
        Assert.Equal(bound, Resolve(fromTip["player"]));
        Assert.Equal([HitRef], fromTip["slots"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(rig, app.Assets.Lookup(fromTip["scene"]!.GetValue<string>()));
        var nested = Resolve(fromTip["sceneInstance"]);
        Assert.True(ValueCodec.IsSceneInstance(app.World, nested));

        // From the nested instance itself: it is its own Scene Instance, and the stage's Player drives it.
        var fromNested = await FindAsync(fromTip["sceneInstance"]!.DeepClone());
        Assert.Equal(nested, Resolve(fromNested["sceneInstance"]));
        var stagePlayer = Resolve(fromNested["player"]);
        Assert.NotEqual(bound, stagePlayer);
        Assert.True(app.World.Get(stagePlayer, AnimationComponents.AnimationPlayer) is not null);
        Assert.Empty(fromNested["slots"]!.AsArray());

        // From the level root: no Player above it.
        var fromLevel = await FindAsync("level");
        Assert.Null(fromLevel["player"]);
        Assert.Empty(fromLevel["slots"]!.AsArray());
        Assert.Equal("level", fromLevel["sceneInstance"]!.GetValue<string>());
        Assert.Equal(stage, app.Assets.Lookup(fromLevel["scene"]!.GetValue<string>()));
    }
}
