using System;
using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>Turns its Entity about the world Z axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition Spin { get; } = ComponentDefinition.Define(
        "game.Spin",
        ComponentSchema.Create(("speed", FieldSchema.F32)));

    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "game.spin",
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
                // (0, 0, s, c) * rotation: a turn about world Z after the current one.
                row.SetField(CoreComponents.Transform, "rotation", new float[]
                {
                    (float)(c * x - s * y),
                    (float)(c * y + s * x),
                    (float)(c * z + s * w),
                    (float)(c * w - s * z),
                });
            });
        });

    /// <summary>The Game: renders with the Forward+ and 2D paths and spins.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        requires: [RenderPlugin.Plugin, RenderPlugins.Default],
        register: [Spin, SpinSystem]);
}
