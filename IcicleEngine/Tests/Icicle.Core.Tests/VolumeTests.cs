using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class VolumeTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extraPlugins)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            VolumePlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.assets", register: [source]));
        foreach (var p in extraPlugins) plugins.Add(p);
        return App.Create(new AppOptions(Plugins: plugins, Mode: mode));
    }

    private static float[] IdentityMatrix() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    private static float[] ReadFloatList(object? value) => value switch
    {
        float[] fa => fa,
        object[] oa => oa.Select(static o => Convert.ToSingle(o)).ToArray(),
        _ => throw new InvalidOperationException($"Unexpected array type {value?.GetType().Name}."),
    };

    private static List<Dictionary<string, object?>> DrainMessages(World world, MessageDefinition def, ref long cursor)
    {
        var (first, end) = world.Messages.Live(def);
        var from = Math.Max(cursor, first);
        var list = world.Messages.Read(def, from, end).ToList();
        cursor = end;
        return list;
    }

    [Fact]
    public async Task VolumeSdfWeightAabbAndPriorityOrderingHandleRotationAndNonUniformScale()
    {
        var box = new Volume { HalfExtents = new(2f, 1f, 3f), BlendRadius = 2f, Channel = 0xFFu };
        var id = IdentityMatrix();
        Assert.Equal(-1.0, VolumeMath.EvaluateVolumeSdf(Vector3.Zero, id, box), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(2f, 0f, 0f), id, box), 5);
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeSdf(new Vector3(3f, 0f, 0f), id, box), 5);

        // Smoothstep falloff: inside => 1, midpoint of blendRadius => 0.5, outside => 0.
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeWeight(new Vector3(1.5f, 0f, 0f), id, box), 5);
        Assert.Equal(0.5, VolumeMath.EvaluateVolumeWeight(new Vector3(3f, 0f, 0f), id, box), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeWeight(new Vector3(4.1f, 0f, 0f), id, box), 5);

        // Disabled & unbound flags.
        var disabled = box with { Flags = VolumeFlags.None };
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeWeight(Vector3.Zero, id, disabled), 5);
        var unbound = box with { Flags = VolumeFlags.Enabled | VolumeFlags.Unbound };
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeWeight(new Vector3(1000f, -500f, 200f), id, unbound), 5);

        // 90-degree Y rotation swaps local X and Z; non-uniform scale (2, 1, 1) stretches local X.
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        var rotScale = TransformMath.GlobalMatrix(new Transform(
            new Vector3(10f, 0f, 0f),
            q,
            new Vector3(2f, 1f, 1f)));
        var rotatedBox = new Volume { HalfExtents = new(1f, 1f, 0.5f) };
        // Local +X maps to world -Z with scale 2 => half-extent along world Z is 2.
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(10f, 0f, -2f), rotScale, rotatedBox), 4);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(10.5f, 0f, 0f), rotScale, rotatedBox), 4);

        // Non-uniform sphere (ellipsoid approximation) & capsule along Y axis.
        var sphere = new Volume { Shape = VolumeShape.Sphere };
        var stretched = TransformMath.GlobalMatrix(new Transform(Vector3.Zero, Quaternion.Identity, new Vector3(2f, 1f, 1f)));
        Assert.True(VolumeMath.EvaluateVolumeSdf(new Vector3(1.5f, 0f, 0f), stretched, sphere) < 0.0);
        Assert.True(VolumeMath.EvaluateVolumeSdf(new Vector3(2.5f, 0f, 0f), stretched, sphere) > 0.0);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(2f, 0f, 0f), stretched, sphere), 3);

        var capsule = new Volume { Shape = VolumeShape.Capsule, Radius = 0.5f, HalfHeight = 1.5f };
        Assert.Equal(-0.5, VolumeMath.EvaluateVolumeSdf(new Vector3(0f, 1.5f, 0f), id, capsule), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(0f, 2.0f, 0f), id, capsule), 5);
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeSdf(new Vector3(1.5f, 0.5f, 0f), id, capsule), 5);

        // Degenerate zero scale => +Infinity SDF.
        var zeroScale = TransformMath.GlobalMatrix(new Transform(Vector3.Zero, Quaternion.Identity, new Vector3(0f, 1f, 1f)));
        Assert.True(double.IsPositiveInfinity(VolumeMath.EvaluateVolumeSdf(Vector3.Zero, zeroScale, box)));

        // Tight world AABB encloses the bounded shape.
        var aabb = VolumeMath.VolumeWorldAabb(id, box);
        Assert.Equal([-2f, -1f, -3f, 2f, 1f, 3f], aabb);

        // Priority ordering (ascending priority, then entity id) + channelMask filter.
        await using var app = CreateApp();
        await app.StartAsync();
        var high = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("priority", 10), ("channel", 0x3u), ("halfExtents", new[] { 5f, 5f, 5f })));
        var low1 = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("priority", 1), ("channel", 0x1u), ("halfExtents", new[] { 5f, 5f, 5f })));
        var low2 = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("priority", 1), ("channel", 0x2u), ("halfExtents", new[] { 5f, 5f, 5f })));
        app.Step(1.0 / 60.0);

        var ch1 = VolumeMath.CollectActiveVolumes(app.World, Vector3.Zero, channelMask: 0x1u);
        Assert.Equal([low1, high], ch1.Select(static v => v.Entity).ToArray());
        var all = VolumeMath.CollectActiveVolumes(app.World, Vector3.Zero, channelMask: 0x3u);
        Assert.Equal([low1, low2, high], all.Select(static v => v.Entity).ToArray());
    }

    [Fact]
    public void ARowBlendsItsFloatsByWeightAndSwitchesItsOtherFieldsAtHalf()
    {
        var schema = ComponentSchema.Create(
            ("scale", FieldSchema.F32.Default(2f)),
            ("offset", FieldSchema.Vec3f.Default(new[] { 1f, 1f, 1f })),
            ("curve", FieldSchema.Array(FieldSchema.F32, 2)),
            ("mode", FieldSchema.EnumOf("first", "second")),
            ("on", FieldSchema.Bool.Default(true)),
            ("count", FieldSchema.I32.Default(5)));
        var under = new uint[schema.StrideWords];
        var over = new uint[schema.StrideWords];
        schema.WriteRecord(over, 0, new Dictionary<string, object?>
        {
            ["scale"] = 4f, ["offset"] = new[] { 1f, 3f, 5f }, ["curve"] = new[] { 8f, -8f }, ["mode"] = "second", ["on"] = false, ["count"] = 9,
        });
        Dictionary<string, object?> Blend(float weight)
        {
            var blended = new uint[schema.StrideWords];
            VolumeMath.BlendRow(schema, under, over, weight, blended);
            return schema.ReadRecord(blended, 0);
        }

        var quarter = Blend(0.25f);
        Assert.Equal((2.5f, "first", true, 5), (quarter["scale"], quarter["mode"], quarter["on"], quarter["count"]));
        Assert.Equal(new[] { 1f, 1.5f, 2f }, quarter["offset"]);
        Assert.Equal(new[] { 2f, -2f }, ((System.Collections.IEnumerable)quarter["curve"]!).Cast<float>());

        var half = Blend(0.5f);
        Assert.Equal((3f, "second", false, 9), (half["scale"], half["mode"], half["on"], half["count"]));
    }

    [Fact]
    public async Task BetweenStepsAVolumeIsWhereItsParentPutsIt()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var parent = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        var volume = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 0f, 0f })),
            CoreComponents.ChildOf.Init(("parent", parent)),
            VolumeComponents.Volume.Init(("halfExtents", new[] { 0.5f, 0.5f, 0.5f })));

        var client = new ProtocolClient(app.Inspection.CreateHandler());
        async Task AssertAt(double x)
        {
            var list = (JsonObject)(await client.CallAsync("volume.list"))!;
            Assert.Equal(x, Assert.Single(list["volumes"]!.AsArray())!["matrix"]![3]!.GetValue<double>());
            var here = (JsonObject)(await client.CallAsync("volume.query_point", new JsonObject { ["point"] = new JsonArray(x, 0, 0) }))!;
            Assert.Single(here["volumes"]!.AsArray());
            var evaluated = (JsonObject)(await client.CallAsync("volume.evaluate", new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(volume),
                ["point"] = new JsonArray(x, 0, 0),
            }))!;
            Assert.True(evaluated["inside"]!.GetValue<bool>());
        }

        await AssertAt(11.0);
        app.Step(1.0 / 60.0);
        app.World.Insert(parent, CoreComponents.Transform.Init(("translation", new[] { 20f, 0f, 0f })));
        await AssertAt(21.0);
    }

    [Fact]
    public async Task TriggerVolumeKillVolumeAndVolumeRpcsWorkDeterministically()
    {
        await using var app = CreateApp();
        await app.StartAsync();

        var trigger = app.World.Spawn(
            CoreComponents.SceneId.Init("trig"),
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 2f), ("channel", 1u)),
            VolumeComponents.TriggerVolume.Init(("filterMask", 1u), ("cooldown", 0.5f), ("flags", 0u)));

        var onceTrigger = app.World.Spawn(
            CoreComponents.SceneId.Init("trig_once"),
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 1f), ("channel", 1u)),
            VolumeComponents.TriggerVolume.Init(("filterMask", 1u), ("flags", (uint)TriggerVolumeFlags.Once)));

        var kill = app.World.Spawn(
            CoreComponents.SceneId.Init("lava"),
            CoreComponents.Transform.Init(("translation", new[] { -10f, 0f, 0f })),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", new[] { 1f, 1f, 1f }), ("channel", 1u)),
            VolumeComponents.KillVolume.Init(("damagePerSecond", 20f)));

        var target = app.World.Spawn(
            CoreComponents.SceneId.Init("player"),
            CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0f, 0f })),
            VolumeComponents.VolumeTarget.Init(("mask", 1u)));

        long enteredCur = 0, stayedCur = 0, exitedCur = 0, hazardCur = 0;

        // Frame 1: enter trigger.
        app.Step(0.1);
        Assert.Single(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur));
        Assert.Empty(DrainMessages(app.World, VolumeMessages.Stayed, ref stayedCur));
        Assert.Empty(DrainMessages(app.World, VolumeMessages.Exited, ref exitedCur));

        // Inspect via volume.* RPCs while overlapping.
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var list = (JsonObject)(await client.CallAsync("volume.list"))!;
        Assert.Equal(3, list["volumes"]!.AsArray().Count);

        var qp = (JsonObject)(await client.CallAsync("volume.query_point", new JsonObject
        {
            ["point"] = new JsonArray(0.5, 0, 0),
        }))!;
        Assert.Single(qp["volumes"]!.AsArray());
        Assert.Equal(trigger.Raw, qp["volumes"]![0]!["entity"]!.GetValue<ulong>());

        var overlaps = (JsonObject)(await client.CallAsync("volume.overlaps"))!;
        Assert.Single(overlaps["overlaps"]!.AsArray());

        var eval = (JsonObject)(await client.CallAsync("volume.evaluate", new JsonObject
        {
            ["entity"] = "trig",
            ["point"] = new JsonArray(0.5, 0, 0),
        }))!;
        Assert.Equal(1.0, eval["weight"]!.GetValue<double>(), 4);
        Assert.True(eval["distance"]!.GetValue<double>() < 0.0);
        Assert.True(eval["inside"]!.GetValue<bool>());

        // Frame 2: stay inside trigger.
        app.Step(0.1);
        Assert.Empty(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur));
        Assert.Single(DrainMessages(app.World, VolumeMessages.Stayed, ref stayedCur));

        // Frame 3: move outside trigger => exit.
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 5f, 0f, 0f })));
        app.Step(0.1);
        Assert.Single(DrainMessages(app.World, VolumeMessages.Exited, ref exitedCur));

        // Frame 4: re-enter inside cooldown (elapsed diff 0.3 < 0.5) => suppressed.
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(0.1);
        Assert.Empty(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur));

        // Advance past cooldown & re-enter.
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 5f, 0f, 0f })));
        app.Step(0.6);
        _ = DrainMessages(app.World, VolumeMessages.Exited, ref exitedCur);
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(0.1);
        Assert.Single(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur));

        // Once trigger fires once, then never again after leaving and re-entering.
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        app.Step(0.1);
        Assert.Contains(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur), r => (Entity)r["volume"]! == onceTrigger);
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 15f, 0f, 0f })));
        app.Step(0.1);
        _ = DrainMessages(app.World, VolumeMessages.Exited, ref exitedCur);
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        app.Step(0.1);
        Assert.DoesNotContain(DrainMessages(app.World, VolumeMessages.Entered, ref enteredCur), r => (Entity)r["volume"]! == onceTrigger);

        // Continuous KillVolume emits damagePerSecond * dt.
        app.World.Insert(target, CoreComponents.Transform.Init(("translation", new[] { -10f, 0f, 0f })));
        app.Step(0.25);
        var hz = DrainMessages(app.World, VolumeMessages.Hazard, ref hazardCur);
        Assert.Single(hz);
        Assert.Equal(kill, (Entity)hz[0]["volume"]!);
        Assert.Equal(5f, (float)hz[0]["damage"]!, 3);
        Assert.Equal(0u, (uint)hz[0]["lethal"]!);

        // Instant lethal KillVolume (damagePerSecond == 0).
        app.World.Insert(kill, VolumeComponents.KillVolume.Init(("damagePerSecond", 0f)));
        app.Step(0.1);
        hz = DrainMessages(app.World, VolumeMessages.Hazard, ref hazardCur);
        Assert.Single(hz);
        Assert.Equal(1u, (uint)hz[0]["lethal"]!);
    }

    /// <summary>What the triggers said in one Step, as "entered door hero", in order.</summary>
    private static List<string> StepAndTell(App app, double dt)
    {
        var from = new[] { VolumeMessages.Entered, VolumeMessages.Stayed, (MessageDefinition)VolumeMessages.Exited }.Select(kind => app.World.Messages.Live(kind).End).ToArray();
        app.Step(dt);
        string NameOf(object? entity) => ValueCodec.SceneIdOf(app.World, (Entity)entity!) ?? "?";
        return
        [
            .. new[] { ("entered", (MessageDefinition)VolumeMessages.Entered), ("stayed", VolumeMessages.Stayed), ("exited", VolumeMessages.Exited) }
                .SelectMany((kind, i) => app.World.Messages.Read(kind.Item2, from[i], app.World.Messages.Live(kind.Item2).End)
                    .Select(m => $"{kind.Item1} {NameOf(m["volume"])} {NameOf(m["target"])}")),
        ];
    }

    private static async Task<App> LoadedCopyAsync(App app)
    {
        var text = SceneCodec.SceneText(SceneCodec.SaveScene(app.World).Scene, app.Registry);
        var copy = CreateApp();
        await copy.StartAsync();
        SceneCodec.LoadScene(copy.World, SceneCodec.ParseRaw(text), SceneLoadMode.Replace);
        Assert.Equal(WorldHasher.Compute(app.World).Hash, WorldHasher.Compute(copy.World).Hash);
        return copy;
    }

    private static Entity Place(App app, string id, float x, params ComponentInit[] more) =>
        app.World.Spawn([CoreComponents.SceneId.Init(id), new Transform(new Vector3(x, 0f, 0f)), .. more]);

    private static void Walk(App app, string id, float x) => app.World.Set(app.World.FindBySceneId(id)!.Value, new Transform(new Vector3(x, 0f, 0f)));

    [Fact]
    public async Task ASavedTriggerKnowsWhoIsInsideThatItHasFiredAndHowLongItWaits()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        Place(app, "door", 0f, new Volume { HalfExtents = new(1f) }, new TriggerVolume());
        Place(app, "alarm", 10f, new Volume { HalfExtents = new(1f) }, new TriggerVolume { Flags = TriggerVolumeFlags.Once });
        Place(app, "bell", 20f, new Volume { HalfExtents = new(1f) }, new TriggerVolume { Cooldown = 0.75f });
        Place(app, "hero", 10f, new VolumeTarget());
        Place(app, "guard", 20f, new VolumeTarget());
        Assert.Equal(["entered alarm hero", "entered bell guard"], StepAndTell(app, 0.25));
        Walk(app, "hero", 0f);
        Walk(app, "guard", 25f);
        Assert.Equal(["entered door hero", "exited alarm hero", "exited bell guard"], StepAndTell(app, 0.25));

        await using var loaded = await LoadedCopyAsync(app);
        foreach (var each in new[] { app, loaded })
        {
            Walk(each, "guard", 20f);
            // Half a second has passed since the bell rang, so it still waits.
            Assert.Equal(["stayed door hero"], StepAndTell(each, 0.25));
            Walk(each, "hero", 10f);
            // The alarm notices the first entry of all alone; the bell has waited three quarters of a second.
            Assert.Equal(["entered bell guard", "exited door hero"], StepAndTell(each, 0.25));
            Assert.Equal(WorldHasher.Compute(app.World).Hash, WorldHasher.Compute(each.World).Hash);
        }
    }

    [Fact]
    public async Task ASaveRemembersEightTriggersOfAnEntityAndTheGameSaysWhenThereAreMore()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        for (var i = 0; i < 9; i++) Place(app, $"zone{i}", 0f, new Volume(), new TriggerVolume());
        Place(app, "hero", 0f, new VolumeTarget());
        Assert.Equal(9, StepAndTell(app, 0.1).Count(static line => line.StartsWith("entered")));
        Assert.Equal(9, StepAndTell(app, 0.1).Count(static line => line.StartsWith("stayed")));
        Assert.Contains("is in more than 8 triggers at once", Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Warn).Message);

        await using var loaded = await LoadedCopyAsync(app);
        var told = StepAndTell(loaded, 0.1);
        Assert.Equal((1, 8), (told.Count(static line => line.StartsWith("entered")), told.Count(static line => line.StartsWith("stayed"))));

        Walk(app, "hero", 5f);
        Assert.Equal(9, StepAndTell(app, 0.1).Count(static line => line.StartsWith("exited")));
        Assert.False(app.World.Has<VolumeVisits>(app.World.FindBySceneId("hero")!.Value));
    }

    [Fact]
    public async Task ATriggerThatWentWhileAGameWasAwayIsForgotten()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        Place(app, "door", 0f, new Volume(), new TriggerVolume());
        Place(app, "hero", 0f, new VolumeTarget());
        app.Step(0.1);
        app.World.Despawn(app.World.FindBySceneId("door")!.Value);

        var text = SceneCodec.SceneText(SceneCodec.SaveScene(app.World).Scene, app.Registry);
        await using var loaded = CreateApp();
        await loaded.StartAsync();
        SceneCodec.LoadScene(loaded.World, SceneCodec.ParseRaw(text), SceneLoadMode.Replace);
        Assert.Empty(StepAndTell(loaded, 0.1));
        Assert.False(loaded.World.Has<VolumeVisits>(loaded.World.FindBySceneId("hero")!.Value));

        // The game that went on still says that the Entity left a trigger that is gone.
        Assert.Equal(["exited ? hero"], StepAndTell(app, 0.1));
    }
}
