using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Orbits a SpotLight along a smooth arc and aims it continuously at a world target.</summary>
[IcicleComponent("glass.OrbitSpot")]
public partial struct OrbitSpotComponent
{
    [IcicleField(Default = 3.6f)]
    public float Radius;

    [IcicleField(Default = 3.6f)]
    public float Height;

    [IcicleField(Default = 0.65f)]
    public float Speed;

    [IcicleField(Default = 0.72f)]
    public float Phase;

    [IcicleField(Default = -0.4f)]
    public float TargetX;

    [IcicleField(Default = 0.9f)]
    public float TargetY;

    [IcicleField(Default = -0.8f)]
    public float TargetZ;
}

/// <summary>Applies a gentle vertical wave to translucent panels and holographic light curtains.</summary>
[IcicleComponent("glass.Float")]
public partial struct GlassFloatComponent
{
    [IcicleField(Default = 1.3f)]
    public float BaseY;

    [IcicleField(Default = 0.14f)]
    public float Amplitude;

    [IcicleField(Default = 1.2f)]
    public float Speed;

    [IcicleField(Default = 0f)]
    public float Phase;
}

public static class Game
{
    /// <summary>Orbits a SpotLight along a smooth arc and aims it continuously at a world target.</summary>
    public static ComponentDefinition<OrbitSpotComponent> OrbitSpot => OrbitSpotComponent.Definition;

    /// <summary>Applies a gentle vertical wave to translucent panels and holographic light curtains.</summary>
    public static ComponentDefinition<GlassFloatComponent> Float => GlassFloatComponent.Definition;

    private static Vector4 LookAtQuat(Vector3 eye, Vector3 target)
    {
        var z = Vector3.Normalize(eye - target);
        var up = MathF.Abs(z.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var x = Vector3.Normalize(Vector3.Cross(up, z));
        var y = Vector3.Cross(z, x);
        var m = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        return new Vector4(q.X, q.Y, q.Z, q.W);
    }

    private static readonly SystemDefinition OrbitSpotSystem = SystemDefinition.Define(
        "glass.orbit_spot",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(OrbitSpot), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var tSec = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(OrbitSpot, out var spotCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var s = spotCol.Get<OrbitSpotComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var angle = s.Phase + tSec * s.Speed;
                    var pos = new Vector3(
                        MathF.Sin(angle) * s.Radius,
                        s.Height,
                        0.4f + MathF.Cos(angle) * (s.Radius * 0.65f));
                    var target = new Vector3(s.TargetX, s.TargetY, s.TargetZ);
                    txCol.Set(i, tx with
                    {
                        Translation = pos,
                        Rotation = LookAtQuat(pos, target),
                    });
                }
            });
        });

    private static readonly SystemDefinition FloatSystem = SystemDefinition.Define(
        "glass.float",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(Float), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var tSec = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Float, out var fltCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var f = fltCol.Get<GlassFloatComponent>(i);
                    var tx = txCol.Get<TransformData>(i);
                    var y = f.BaseY + MathF.Sin(tSec * f.Speed + f.Phase) * f.Amplitude;
                    txCol.Set(i, tx with { Translation = new Vector3(tx.Translation.X, y, tx.Translation.Z) });
                }
            });
        });

    /// <summary>
    /// Layered clear glass panes, an additive holographic light curtain, and sweeping shadow-casting
    /// SpotLight + PointLight gallery exercising back-to-front translucency, PBR Fresnel preservation,
    /// and the local Shadow Atlas.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "glass",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
        ],
        register: [OrbitSpot, Float, OrbitSpotSystem, FloatSystem]);
}
