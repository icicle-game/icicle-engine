using System;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>Slides an occluder smoothly along the world X axis to demonstrate dynamic GI updates.</summary>
    public static ComponentDefinition Oscillate { get; } = ComponentDefinition.Define(
        "atrium.Oscillate",
        ComponentSchema.Create(
            ("originX", FieldSchema.F32.Default(0f)),
            ("amplitude", FieldSchema.F32.Default(1.35f)),
            ("speed", FieldSchema.F32.Default(0.9f))));

    /// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition Spin { get; } = ComponentDefinition.Define(
        "atrium.Spin",
        ComponentSchema.Create(("speed", FieldSchema.F32.Default(0.5f))));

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
            ctx.Query("q").ForEach((_, row) =>
            {
                var originX = (double)row.GetField<float>(Oscillate, "originX");
                var amplitude = (double)row.GetField<float>(Oscillate, "amplitude");
                var speed = (double)row.GetField<float>(Oscillate, "speed");
                var pos = row.GetField<float[]>(CoreComponents.Transform, "translation");
                row.SetField(CoreComponents.Transform, "translation", new float[]
                {
                    (float)(originX + Math.Sin(tSec * speed) * amplitude),
                    pos[1],
                    pos[2],
                });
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
            var dt = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            ctx.Query("q").ForEach((_, row) =>
            {
                var speed = (double)row.GetField<float>(Spin, "speed");
                var rot = row.GetField<float[]>(CoreComponents.Transform, "rotation");
                double x = rot[0], y = rot[1], z = rot[2], w = rot[3];
                var half = (speed * dt) / 2.0;
                var s = Math.Sin(half);
                var c = Math.Cos(half);
                row.SetField(CoreComponents.Transform, "rotation", new float[]
                {
                    (float)(c * x + s * z),
                    (float)(c * y + s * w),
                    (float)(c * z - s * x),
                    (float)(c * w - s * y),
                });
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
