using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Jolt;
using Icicle.Render.Extract;

/// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
[IcicleComponent("showcase.Spin")]
public partial struct ShowcaseSpinComponent
{
    public float Speed;
}

public static class Game
{
    /// <summary>Turns its Entity about the world Y axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition<ShowcaseSpinComponent> Spin => ShowcaseSpinComponent.Definition;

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
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Spin, out var spinCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                var spins = spinCol.AsSpan<ShowcaseSpinComponent>();
                for (var i = from; i < to; i++)
                {
                    var tx = txCol.Get<TransformData>(i);
                    var delta = Quaternion.CreateFromAxisAngle(Vector3.UnitY, spins[i].Speed * dt);
                    var cur = new Quaternion(tx.Rotation.X, tx.Rotation.Y, tx.Rotation.Z, tx.Rotation.W);
                    var next = Quaternion.Normalize(delta * cur);
                    txCol.Set(i, tx with { Rotation = new Vector4(next.X, next.Y, next.Z, next.W) });
                }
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
            var text = string.Create(CultureInfo.InvariantCulture, $"Simulated {elapsed:F1} s");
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
            PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 2 }),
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
