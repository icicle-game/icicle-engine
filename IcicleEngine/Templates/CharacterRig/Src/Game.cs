using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>Moves an IK target orb deterministically along a smooth reachable Lissajous arc.</summary>
[IcicleComponent("rig.OrbitTarget")]
public partial struct RigOrbitTargetComponent
{
    public float CenterX;
    public float CenterY;
    public float CenterZ;
    public float AmpX;
    public float AmpY;
    public float AmpZ;
    public float FreqX;
    public float FreqY;
    public float FreqZ;
    public float Phase;
}

public static class Game
{
    public static ComponentDefinition<RigOrbitTargetComponent> OrbitTarget => RigOrbitTargetComponent.Definition;

    public static ComponentDefinition EventStats { get; } = ComponentDefinition.Define(
        "rig.EventStats",
        ComponentSchema.Create(
            ("footstepCount", FieldSchema.U32),
            ("waveCount", FieldSchema.U32),
            ("totalEvents", FieldSchema.U32),
            ("lastLayer", FieldSchema.U32),
            ("lastEventName", FieldSchema.FixedString(64)),
            ("lastEventPayload", FieldSchema.FixedString(64))));

    public static ComponentDefinition IkRigRefs { get; } = ComponentDefinition.Define(
        "rig.IkRigRefs",
        ComponentSchema.Create(
            ("hand", FieldSchema.EntityRef),
            ("handTarget", FieldSchema.EntityRef),
            ("tailTip", FieldSchema.EntityRef),
            ("tailTarget", FieldSchema.EntityRef),
            ("leftFoot", FieldSchema.EntityRef),
            ("rightFoot", FieldSchema.EntityRef)));

    public static ComponentDefinition IkMetrics { get; } = ComponentDefinition.Define(
        "rig.IkMetrics",
        ComponentSchema.Create(
            ("handError", FieldSchema.F32),
            ("tailError", FieldSchema.F32),
            ("leftFootY", FieldSchema.F32),
            ("rightFootY", FieldSchema.F32)));

    private static readonly SystemDefinition DriveTargetsSystem = SystemDefinition.Define(
        "rig.driveTargets",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["targets"] = SystemParam.Query([QueryTerm.Read(OrbitTarget), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("targets").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(OrbitTarget, out var oCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var o = oCol.Get<RigOrbitTargetComponent>(i);
                    var x = o.CenterX + o.AmpX * MathF.Sin(elapsed * o.FreqX + o.Phase);
                    var y = o.CenterY + o.AmpY * MathF.Cos(elapsed * o.FreqY + o.Phase);
                    var z = o.CenterZ + o.AmpZ * MathF.Sin(elapsed * o.FreqZ + o.Phase);
                    var tx = txCol.Get<TransformData>(i);
                    txCol.Set(i, tx with { Translation = new Vector3(x, y, z) });
                }
            });
        });

    private static readonly SystemDefinition ConsumeEventsSystem = SystemDefinition.Define(
        "rig.consumeEvents",
        on: CoreSchedules.PostUpdate,
        after: [AnimationPlugin.AnimationSetId],
        before: [TransformPlugin.TransformSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["events"] = SystemParam.ReadMessages(AnimationComponents.AnimationEvent),
            ["stats"] = SystemParam.Query([QueryTerm.Write(EventStats)]),
        },
        run: static ctx =>
        {
            var reader = ctx.MessagesReader("events");
            var stats = ctx.Query("stats");
            foreach (var ev in reader.Read())
            {
                var player = (Entity)ev["player"]!;
                var name = (string)ev["name"]!;
                var payload = (string)ev["payload"]!;
                var layer = (uint)ev["layer"]!;
                stats.ForEach((e, row) =>
                {
                    if (e != player) return;
                    var footsteps = row.GetField<uint>(EventStats, "footstepCount");
                    var waves = row.GetField<uint>(EventStats, "waveCount");
                    var total = row.GetField<uint>(EventStats, "totalEvents");
                    if (string.Equals(name, "footstep", StringComparison.Ordinal)) footsteps++;
                    else if (string.Equals(name, "wave", StringComparison.Ordinal)) waves++;
                    total++;
                    row.SetField(EventStats, "footstepCount", footsteps);
                    row.SetField(EventStats, "waveCount", waves);
                    row.SetField(EventStats, "totalEvents", total);
                    row.SetField(EventStats, "lastLayer", layer);
                    row.SetField(EventStats, "lastEventName", name);
                    row.SetField(EventStats, "lastEventPayload", payload);
                });
            }
        });

    private static bool TryWorldPos(Query globals, Entity e, out Vector3 pos)
    {
        if (e.IsNone)
        {
            pos = default;
            return false;
        }
        var row = globals.Get(e);
        if (row is null)
        {
            pos = default;
            return false;
        }
        var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
        pos = new Vector3(m[3], m[7], m[11]);
        return true;
    }

    private static readonly SystemDefinition MeasureIkSystem = SystemDefinition.Define(
        "rig.measureIk",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["rigs"] = SystemParam.Query([QueryTerm.Read(IkRigRefs), QueryTerm.Read(EventStats), QueryTerm.Write(IkMetrics)]),
            ["globals"] = SystemParam.Query([QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var globals = ctx.Query("globals");
            ctx.Query("rigs").ForEach((_, row) =>
            {
                var hand = row.GetField<Entity>(IkRigRefs, "hand");
                var handTarget = row.GetField<Entity>(IkRigRefs, "handTarget");
                var tailTip = row.GetField<Entity>(IkRigRefs, "tailTip");
                var tailTarget = row.GetField<Entity>(IkRigRefs, "tailTarget");
                var leftFoot = row.GetField<Entity>(IkRigRefs, "leftFoot");
                var rightFoot = row.GetField<Entity>(IkRigRefs, "rightFoot");

                var handErr = TryWorldPos(globals, hand, out var pHand) && TryWorldPos(globals, handTarget, out var pHandTgt)
                    ? Vector3.Distance(pHand, pHandTgt)
                    : -1f;
                var tailErr = TryWorldPos(globals, tailTip, out var pTail) && TryWorldPos(globals, tailTarget, out var pTailTgt)
                    ? Vector3.Distance(pTail, pTailTgt)
                    : -1f;
                var leftY = TryWorldPos(globals, leftFoot, out var pLeft) ? pLeft.Y : -1f;
                var rightY = TryWorldPos(globals, rightFoot, out var pRight) ? pRight.Y : -1f;

                row.SetField(IkMetrics, "handError", handErr);
                row.SetField(IkMetrics, "tailError", tailErr);
                row.SetField(IkMetrics, "leftFootY", leftY);
                row.SetField(IkMetrics, "rightFootY", rightY);

                var footsteps = row.GetField<uint>(EventStats, "footstepCount");
                var waves = row.GetField<uint>(EventStats, "waveCount");
                var label = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Events: {footsteps} steps, {waves} waves | IK err: hand {handErr:F3}m, chain {tailErr:F3}m | Feet Y: L={leftY:F2}m R={rightY:F2}m");
                ctx.Screen.Print(label, new ScreenPrintOptions
                {
                    Key = "rig.status",
                    Duration = Optional<double?>.Some(0.0),
                });
            });
        });

    /// <summary>
    /// Character Rig showcase: multi-layer Animation Graph (1D locomotion BlendTree, masked UpperBody
    /// override layer, additive breathing layer), deterministic Animation Events, Two-Bone IK hand reach,
    /// FABRIK multi-joint servo chain, and physics-raycast Foot IK on stepped platforms.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "rig",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
            PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["interpolate"] = false, ["workerThreads"] = 0 }),
        ],
        register: [OrbitTarget, EventStats, IkRigRefs, IkMetrics, DriveTargetsSystem, ConsumeEventsSystem, MeasureIkSystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.55f, 1.0f, 0.72f],
                    [2.9f, 2.75f, 2.55f],
                    [0.32f, 0.42f, 0.56f],
                    [0.14f, 0.13f, 0.12f]));
        });
}
