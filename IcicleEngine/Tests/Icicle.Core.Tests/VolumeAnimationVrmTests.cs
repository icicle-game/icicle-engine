using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class VolumeAnimationVrmTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extraPlugins)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            VolumePlugin.Instance,
            AnimationPlugin.Instance,
            VrmPlugin.Instance,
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
        var box = new VolumeData("box", new Vector3(2f, 1f, 3f), 1f, 1f, 0, 2f, 1f, 0xFFu, (uint)VolumeFlags.Enabled);
        var id = IdentityMatrix();
        Assert.Equal(-1.0, VolumeMath.EvaluateVolumeSdf(Vector3.Zero, id, box), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(2f, 0f, 0f), id, box), 5);
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeSdf(new Vector3(3f, 0f, 0f), id, box), 5);

        // Smoothstep falloff: inside => 1, midpoint of blendRadius => 0.5, outside => 0.
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeWeight(new Vector3(1.5f, 0f, 0f), id, box), 5);
        Assert.Equal(0.5, VolumeMath.EvaluateVolumeWeight(new Vector3(3f, 0f, 0f), id, box), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeWeight(new Vector3(4.1f, 0f, 0f), id, box), 5);

        // Disabled & unbound flags.
        var disabled = box with { Flags = 0u };
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeWeight(Vector3.Zero, id, disabled), 5);
        var unbound = box with { Flags = (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound) };
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeWeight(new Vector3(1000f, -500f, 200f), id, unbound), 5);

        // 90-degree Y rotation swaps local X and Z; non-uniform scale (2, 1, 1) stretches local X.
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        var rotScale = TransformMath.GlobalMatrix(new TransformData(
            new Vector3(10f, 0f, 0f),
            new Vector4(q.X, q.Y, q.Z, q.W),
            new Vector3(2f, 1f, 1f)));
        var rotatedBox = new VolumeData("box", new Vector3(1f, 1f, 0.5f), 1f, 1f, 0, 0f, 1f, 1u, (uint)VolumeFlags.Enabled);
        // Local +X maps to world -Z with scale 2 => half-extent along world Z is 2.
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(10f, 0f, -2f), rotScale, rotatedBox), 4);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(10.5f, 0f, 0f), rotScale, rotatedBox), 4);

        // Non-uniform sphere (ellipsoid approximation) & capsule along Y axis.
        var sphere = new VolumeData("sphere", Vector3.One, 1f, 1f, 0, 0f, 1f, 1u, (uint)VolumeFlags.Enabled);
        var stretched = TransformMath.GlobalMatrix(new TransformData(Vector3.Zero, new Vector4(0, 0, 0, 1), new Vector3(2f, 1f, 1f)));
        Assert.True(VolumeMath.EvaluateVolumeSdf(new Vector3(1.5f, 0f, 0f), stretched, sphere) < 0.0);
        Assert.True(VolumeMath.EvaluateVolumeSdf(new Vector3(2.5f, 0f, 0f), stretched, sphere) > 0.0);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(2f, 0f, 0f), stretched, sphere), 3);

        var capsule = new VolumeData("capsule", Vector3.One, 0.5f, 1.5f, 0, 0f, 1f, 1u, (uint)VolumeFlags.Enabled);
        Assert.Equal(-0.5, VolumeMath.EvaluateVolumeSdf(new Vector3(0f, 1.5f, 0f), id, capsule), 5);
        Assert.Equal(0.0, VolumeMath.EvaluateVolumeSdf(new Vector3(0f, 2.0f, 0f), id, capsule), 5);
        Assert.Equal(1.0, VolumeMath.EvaluateVolumeSdf(new Vector3(1.5f, 0.5f, 0f), id, capsule), 5);

        // Degenerate zero scale => +Infinity SDF.
        var zeroScale = TransformMath.GlobalMatrix(new TransformData(Vector3.Zero, new Vector4(0, 0, 0, 1), new Vector3(0f, 1f, 1f)));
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

        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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

    [Fact]
    public async Task AnimationClipTomlBinaryRoundTripAndSamplingModesAreAccurate()
    {
        var customComp = ComponentDefinition.Define(
            "game.Glow",
            ComponentSchema.Create(
                ("intensity", FieldSchema.F32.Default(0f).Animatable()),
                ("stage", FieldSchema.I32.Default(0).Animatable()),
                ("label", FieldSchema.F32.Default(0f))));
        await using var app = CreateApp(extraPlugins: new PluginDefinition("game.glow", register: [customComp]));

        var armId = AnimationCodec.TargetId("Root/Arm");
        var clipData = new AnimationClipData(
            [
                new AnimationChannelData(armId, "translation", [0f, 2f], [0f, 0f, 0f, 4f, 2f, -2f], AnimationInterpolation.Linear),
                new AnimationChannelData(armId, "rotation", [0f, 1f], [0f, 0f, 0f, 1f, 0f, 0f, 0f, -1f], AnimationInterpolation.Linear),
                new AnimationChannelData(armId, "game.Glow.intensity", [0f, 1f], [0f, 0f, 0f, 0f, 1f, 0f], AnimationInterpolation.CubicSpline),
                new AnimationChannelData(armId, "game.Glow.stage", [0f, 1f], [1f, 3f], AnimationInterpolation.Step),
            ],
            Duration: 2f,
            TargetPaths: new Dictionary<uint, string> { [armId] = "Root/Arm" });

        var toml = AnimationCodec.ToToml(clipData);
        var fromToml = AnimationCodec.FromToml(toml);
        Assert.Equal(2f, fromToml.Duration!.Value, 4);
        Assert.Equal(4, fromToml.Channels.Count);

        var bin = AnimationCodec.EncodeBinary(fromToml);
        var decoded = AnimationCodec.DecodeBinary(bin, app.Registry);
        var byPath = decoded.Channels.ToDictionary(static c => c.Path, StringComparer.Ordinal);
        Assert.Equal(armId, byPath["translation"].Target);

        // Linear translation at midpoint.
        Span<float> vec3 = stackalloc float[3];
        AnimationCodec.SampleChannel(byPath["translation"], 1f, vec3);
        Assert.Equal(2f, vec3[0], 4);
        Assert.Equal(1f, vec3[1], 4);
        Assert.Equal(-1f, vec3[2], 4);

        // Quaternion slerp takes shortest hemisphere path between q and -q (stays identity).
        Span<float> q = stackalloc float[4];
        AnimationCodec.SampleChannel(byPath["rotation"], 0.5f, q);
        Assert.Equal(1f, MathF.Abs(q[3]), 4);
        Assert.Equal(0f, q[0], 4);

        // CubicSpline with zero tangents from 0 to 1 at t=0.5 evaluates to 0.5.
        Span<float> scalar = stackalloc float[1];
        AnimationCodec.SampleChannel(byPath["game.Glow.intensity"], 0.5f, scalar);
        Assert.Equal(0.5f, scalar[0], 4);

        // Step integer holds previous key until exact next key.
        AnimationCodec.SampleChannel(byPath["game.Glow.stage"], 0.99f, scalar);
        Assert.Equal(1f, scalar[0], 4);
        AnimationCodec.SampleChannel(byPath["game.Glow.stage"], 1.0f, scalar);
        Assert.Equal(3f, scalar[0], 4);

        // Non-animatable field & non-step integer field rejected.
        var badField = new AnimationClipData([new AnimationChannelData(armId, "game.Glow.label", [0f], [1f], AnimationInterpolation.Step)], Duration: 1f);
        Assert.Throws<FormatException>(() => AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(badField), app.Registry));

        var badInterp = new AnimationClipData([new AnimationChannelData(armId, "game.Glow.stage", [0f, 1f], [0f, 2f], AnimationInterpolation.Linear)], Duration: 1f);
        Assert.Throws<FormatException>(() => AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(badInterp), app.Registry));
    }

    [Fact]
    public async Task AnimationPluginBindsAppliesCustomAnimatableComponentCrossfadesAndFiresFinished()
    {
        var customComp = ComponentDefinition.Define(
            "game.Pulse",
            ComponentSchema.Create(("level", FieldSchema.F32.Default(0f).Animatable())));

        var childId = AnimationCodec.TargetId("Child");
        var clipA = new AnimationClipData([new AnimationChannelData(childId, "game.Pulse.level", [0f, 1f], [0f, 10f], AnimationInterpolation.Linear)], Duration: 1f, TargetPaths: new Dictionary<uint, string> { [childId] = "Child" });
        var clipB = new AnimationClipData([new AnimationChannelData(childId, "game.Pulse.level", [0f, 1f], [20f, 20f], AnimationInterpolation.Linear)], Duration: 1f, TargetPaths: new Dictionary<uint, string> { [childId] = "Child" });

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["anims/a.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipA)),
            ["anims/b.anim"] = Encoding.UTF8.GetBytes(AnimationCodec.ToToml(clipB)),
        });

        await using var app = CreateApp(AppMode.Play, mem, new PluginDefinition("game.pulse", register: [customComp]));
        await app.StartAsync();
        // Dynamic apply system registered in Finish phase.
        Assert.NotNull(app.Registry.GetEntry(SystemDefinition.Kind, "icicle.animation.apply.game.Pulse"));

        var hA = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/a.anim");
        var hB = app.Assets.Load($"{AnimationCodec.ClipKind.Id}:anims/b.anim");
        await app.Assets.SettledAsync();

        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationPlayer.Init());
        var child = app.World.Spawn(
            CoreComponents.Transform.Init(),
            CoreComponents.ChildOf.Init(("parent", root)),
            AnimationComponents.AnimationTarget.Init(("id", childId)),
            customComp.Init(("level", 0f)));

        long finishedCur = 0;

        // Apply loaded assets & play once.
        AnimationCodec.Play(app.World, root, hA, slot: 0, mode: "once", speed: 1f, weight: 1f);
        app.Step(0.5);
        Assert.Equal(5f, (float)app.World.Get(child, customComp)!["level"]!, 2);
        Assert.Empty(DrainMessages(app.World, AnimationComponents.AnimationFinished, ref finishedCur));

        // Reaching duration finishes once clip and emits AnimationFinished.
        app.Step(0.6);
        Assert.Equal(10f, (float)app.World.Get(child, customComp)!["level"]!, 2);
        Assert.Single(DrainMessages(app.World, AnimationComponents.AnimationFinished, ref finishedCur));

        // Crossfade from clipA (at 10) to clipB (at 20) over 1.0s => halfway is ~15.
        AnimationCodec.Crossfade(app.World, root, hB, duration: 1f, mode: "loop");
        app.Step(0.5);
        Assert.Equal(15f, (float)app.World.Get(child, customComp)!["level"]!, 1);
    }

    [Fact]
    public async Task VrmExpressionsLookAtAndSpringBoneWithColliderWorkEndToEnd()
    {
        var vrmJson = new JsonObject
        {
            ["nodes"] = new JsonArray("Head", "Face", "Hair0", "Hair1", "Col"),
            ["materials"] = new JsonArray("MatFace"),
            ["VRMC_vrm"] = new JsonObject
            {
                ["humanoid"] = new JsonObject
                {
                    ["humanBones"] = new JsonObject
                    {
                        ["head"] = new JsonObject { ["node"] = 0 },
                    },
                },
                ["expressions"] = new JsonObject
                {
                    ["preset"] = new JsonObject
                    {
                        ["happy"] = new JsonObject
                        {
                            ["isBinary"] = true,
                            ["overrideBlink"] = "block",
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 0, ["weight"] = 1.0 }),
                        },
                        ["blink"] = new JsonObject
                        {
                            ["overrideBlink"] = "block", // self-category override ignored
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 1, ["weight"] = 1.0 }),
                        },
                    },
                    ["custom"] = new JsonObject
                    {
                        ["sparkle"] = new JsonObject
                        {
                            ["morphTargetBinds"] = new JsonArray(
                                new JsonObject { ["node"] = 1, ["index"] = 2, ["weight"] = 0.8 }),
                        },
                    },
                },
                ["lookAt"] = new JsonObject
                {
                    ["type"] = "expression",
                    ["offsetFromHeadBone"] = new JsonArray(0, 0, 0),
                    ["rangeMapHorizontalOuter"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                    ["rangeMapVerticalUp"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                    ["rangeMapVerticalDown"] = new JsonObject { ["inputMaxValue"] = 90, ["outputScale"] = 1 },
                },
            },
            ["VRMC_springBone"] = new JsonObject
            {
                ["colliders"] = new JsonArray(
                    new JsonObject
                    {
                        ["node"] = 4,
                        ["shape"] = new JsonObject
                        {
                            ["sphere"] = new JsonObject { ["offset"] = new JsonArray(0, 0, 0), ["radius"] = 0.5 },
                        },
                    }),
                ["colliderGroups"] = new JsonArray(
                    new JsonObject { ["colliders"] = new JsonArray(0) }),
                ["springs"] = new JsonArray(
                    new JsonObject
                    {
                        ["colliderGroups"] = new JsonArray(0),
                        ["joints"] = new JsonArray(
                            new JsonObject { ["node"] = 2, ["stiffness"] = 0.2, ["gravityPower"] = 1.0, ["gravityDir"] = new JsonArray(0, -1, 0), ["dragForce"] = 0.1, ["hitRadius"] = 0.1 },
                            new JsonObject { ["node"] = 3 }),
                    }),
            },
        };

        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["avatars/hero.vrm"] = Encoding.UTF8.GetBytes(vrmJson.ToJsonString()),
        });

        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var vh = app.Assets.Load($"{VrmPlugin.VrmKind.Id}:avatars/hero.vrm");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var data = app.Assets.GetData<VrmModelData>(vh)!;
        Assert.Equal(VrmComponents.PresetExpressions.Count + 1, data.Expressions.Count);

        // EvaluateExpressions: happy isBinary (0.6 -> 1.0) and blocks blink (0.8 -> 0.0).
        var raw = new float[VrmComponents.MaxExpressions];
        raw[0] = 0.6f; // happy
        raw[10] = 0.8f; // blink (index 10 in PresetExpressions)
        var evaluated = VrmPlugin.EvaluateExpressions(data, raw);
        Assert.Equal(1f, evaluated[0], 4);
        Assert.Equal(0f, evaluated[10], 4);

        // Without happy, blink ignores its own self-category override.
        raw[0] = 0.0f;
        evaluated = VrmPlugin.EvaluateExpressions(data, raw);
        Assert.Equal(0.8f, evaluated[10], 4);

        // Live world: LookAt (expression), ExpressionsSystem -> MorphWeights, and SpringBone + sphere collider.
        var root = app.World.Spawn(
            CoreComponents.Transform.Init(),
            VrmComponents.Model.Init(("vrm", vh)),
            VrmComponents.Expressions.Init(),
            VrmComponents.LookAt.Init(("mode", "point"), ("point", new[] { 10f, 0f, 10f })));

        var head = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Head"))));

        var face = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Face"))),
            AnimationComponents.MorphWeights.Init());

        var hair0 = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f })),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Hair0"))));

        var hair1 = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", hair0)),
            CoreComponents.Transform.Init(("translation", new[] { 1f, 0f, 0f })),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Hair1"))));

        _ = app.World.Spawn(
            CoreComponents.ChildOf.Init(("parent", head)),
            CoreComponents.Transform.Init(("translation", new[] { 0.8f, 0.3f, 0f })),
            AnimationComponents.AnimationTarget.Init(("id", AnimationCodec.TargetId("Col"))));

        VrmPlugin.SetExpression(app.World, root, "happy", 0.9f);
        VrmPlugin.SetExpression(app.World, root, "blink", 0.9f);

        for (var i = 0; i < 6; i++) app.Step(1.0 / 60.0);

        // MorphWeights[0] (happy) driven to 1, MorphWeights[1] (blink) blocked to 0.
        var mw = ReadFloatList(app.World.Get(face, AnimationComponents.MorphWeights)!["weights"]);
        Assert.Equal(1f, mw[0], 3);
        Assert.Equal(0f, mw[1], 3);

        // LookAt expression mode set lookLeft (index 15, yaw > 0 for point (10, 0, 10) => 45 deg => 0.5).
        var exprW = ReadFloatList(app.World.Get(root, VrmComponents.Expressions)!["weights"]);
        Assert.Equal(0.5f, exprW[15], 2);

        // SpringBone swung hair1 down under gravity and updated its GlobalTransform; collider prevents penetration.
        var hair1Global = (float[])app.World.Get(hair1, CoreComponents.GlobalTransform)!["matrix"]!;
        var tip = new Vector3(hair1Global[3], hair1Global[7], hair1Global[11]);
        Assert.True(tip.Y < 0.999f, $"Expected hair tip to swing downward under gravity, got Y={tip.Y}");
        var distToCol = Vector3.Distance(tip, new Vector3(0.8f, 0.3f, 0f));
        Assert.True(distToCol >= 0.59f, $"Expected collider (r=0.5 + hit=0.1) to keep tip outside, got dist={distToCol}");
    }
}
