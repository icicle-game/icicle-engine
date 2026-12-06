using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Slides an occluder smoothly along the world X axis to demonstrate dynamic GI updates.</summary>
[IcicleComponent("atrium.Oscillate")]
public partial struct OscillateComponent
{
    [IcicleField(Default = 0f)]
    public float OriginX;

    [IcicleField(Default = 1.35f)]
    public float Amplitude;

    [IcicleField(Default = 0.9f)]
    public float Speed;
}

/// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
[IcicleComponent("atrium.Spin")]
public partial struct AtriumSpinComponent
{
    [IcicleField(Default = 0.5f)]
    public float Speed;
}

public static class Game
{
    /// <summary>Slides an occluder smoothly along the world X axis to demonstrate dynamic GI updates.</summary>
    public static ComponentDefinition<OscillateComponent> Oscillate => OscillateComponent.Definition;

    /// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition<AtriumSpinComponent> Spin => AtriumSpinComponent.Definition;

    private static readonly SystemDefinition OscillateSystem = SystemDefinition.Define(
        "atrium.oscillate",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(Oscillate), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var tSec = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Oscillate, out var oscCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var osc = oscCol.Get<OscillateComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var x = (float)(osc.OriginX + Math.Sin(tSec * osc.Speed) * osc.Amplitude);
                    txCol.Set(i, tx with { Translation = new Vector3(x, tx.Translation.Y, tx.Translation.Z) });
                }
            });
        });

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "atrium.spin",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(Spin), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Spin, out var spinCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var spin = spinCol.Get<AtriumSpinComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var delta = Quaternion.CreateFromAxisAngle(Vector3.UnitY, spin.Speed * dt);
                    var cur = new Quaternion(tx.Rotation.X, tx.Rotation.Y, tx.Rotation.Z, tx.Rotation.W);
                    var next = Quaternion.Normalize(delta * cur);
                    txCol.Set(i, tx with { Rotation = new Vector4(next.X, next.Y, next.Z, next.W) });
                }
            });
        });

    /// <summary>
    /// Real-Time GI Cornell-box atrium: vivid red and green walls, emissive light strips, a moving
    /// occluder pillar, PBR metallic/matte spheres, and an MToon figure lit by multi-bounce Global SDF
    /// + DDGI probes.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "atrium",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
            ToonPlugin.Plugin,
        ],
        register: [Oscillate, Spin, OscillateSystem, SpinSystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.55f, 1.0f, 0.28f],
                    [4.0f, 3.7f, 3.2f],
                    [0.22f, 0.26f, 0.34f],
                    [0.08f, 0.07f, 0.06f]));
        });
}
