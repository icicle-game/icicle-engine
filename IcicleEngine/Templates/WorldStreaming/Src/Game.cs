using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Moves a Streaming Source glider back and forth along the scenic boulevard.</summary>
[IcicleComponent("worldstream.Carrier")]
public partial struct StreamingCarrierComponent
{
    [IcicleField(Default = 18.0f)]
    public float Speed;

    [IcicleField(Default = -2.0f)]
    public float StartX;

    [IcicleField(Default = 72.0f)]
    public float EndX;
}

public static class Game
{
    public static ComponentDefinition<StreamingCarrierComponent> Carrier => StreamingCarrierComponent.Definition;

    private static readonly SystemDefinition GlideSystem = SystemDefinition.Define(
        "worldstream.glide",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["carriers"] = SystemParam.Query([QueryTerm.Read(Carrier), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("carriers").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Carrier, out var cCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var c = cCol.Get<StreamingCarrierComponent>(i);
                    var span = MathF.Max(1f, c.EndX - c.StartX);
                    var travel = (elapsed * c.Speed) % (2f * span);
                    var x = travel <= span ? c.StartX + travel : c.EndX - (travel - span);
                    var bobY = 0.75f + 0.08f * MathF.Sin(elapsed * 3.0f);
                    var tx = txCol.Get<TransformData>(i);
                    txCol.Set(i, tx with { Translation = new Vector3(x, bobY, tx.Translation.Z) });
                }
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "worldstream.hud",
        on: CoreSchedules.PostUpdate,
        after: [WorldStreamingPlugin.UpdateSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["carriers"] = SystemParam.Query([QueryTerm.Read(Carrier), QueryTerm.Read(CoreComponents.Transform)]),
            ["subs"] = SystemParam.Query([QueryTerm.Read(WorldStreamingComponents.SubSceneState)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var x = 0f;
            ctx.Query("carriers").ForEach((_, row) =>
                x = row.Get(CoreComponents.Transform).Translation.X);

            var loaded = 0;
            var total = 0;
            ctx.Query("subs").ForEach((_, row) =>
            {
                total++;
                if (string.Equals(row.GetField<string>(WorldStreamingComponents.SubSceneState, "state"), "loaded", StringComparison.Ordinal))
                    loaded++;
            });

            var line = string.Create(CultureInfo.InvariantCulture, $"Streaming Source X={x:F1} m | Loaded Sub-Scenes: {loaded}/{total}");
            ctx.Screen.Print(line, new ScreenPrintOptions
            {
                Key = "worldstream.status",
                Duration = Optional<double?>.Some(0.0),
            });
        });

    /// <summary>
    /// World Streaming showcase: demonstrates Scene Variants, Scene Instance Overrides, and budgeted
    /// hysteresis Sub-Scene streaming with Cascade Release and runtime pinning.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "worldstream",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
        ],
        register: [Carrier, GlideSystem, HudSystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.65f, 1.0f, 0.45f],
                    [2.8f, 2.65f, 2.4f],
                    [0.34f, 0.44f, 0.58f],
                    [0.14f, 0.13f, 0.12f]));
        });
}
