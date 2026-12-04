using System;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Bepu;
using Icicle.Render.Extract;
using Icicle.Types;

public static class Game
{
    /// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition Spin { get; } = ComponentDefinition.Define(
        "showcase.Spin",
        ComponentSchema.Create(("speed", FieldSchema.F32)));

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "showcase.spin",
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
                // (0, s, 0, c) * rotation: a turn about world Y after the current one.
                row.SetField(CoreComponents.Transform, "rotation", new float[]
                {
                    (float)(c * x + s * z),
                    (float)(c * y + s * w),
                    (float)(c * z - s * x),
                    (float)(c * w - s * y),
                });
            });
        });

    /// <summary>Shows the simulated time over the picture, in the same line each Step.</summary>
    private static readonly SystemDefinition ClockSystem = SystemDefinition.Define(
        "showcase.clock",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var elapsed = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            var text = $"Simulated {elapsed.ToString("F1", CultureInfo.InvariantCulture)} s";
            ctx.Screen.Print(text, new ScreenPrintOptions
            {
                Key = "showcase.clock",
                Duration = Optional<double?>.Some(0.0),
            });
        });

    /// <summary>
    /// The showcase: PBR props, a toon mascot and a skinned toon dancer playing its Sway Clip, from
    /// glTF files; physics boxes that fall and stack, a 2D badge over the 3D View, and a sun whose shadows
    /// fall across them.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "showcase",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
            ToonPlugin.Plugin,
            PluginRef.From(BepuPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 2 }),
        ],
        register: [Spin, SpinSystem, ClockSystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.8f, 1f, 0.45f],
                    [2.6f, 2.5f, 2.3f],
                    [0.32f, 0.36f, 0.45f],
                    [0.12f, 0.1f, 0.08f]));
        });
}
