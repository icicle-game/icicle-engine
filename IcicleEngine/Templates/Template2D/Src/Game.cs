using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Turns its Entity about the world Z axis at <c>speed</c> radians per second.</summary>
[IcicleComponent("game.Spin")]
public partial struct SpinComponent
{
    public float Speed;
}

public static class Game
{
    /// <summary>Turns its Entity about the world Z axis at <c>speed</c> radians per second.</summary>
    public static ComponentDefinition<SpinComponent> Spin => SpinComponent.Definition;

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
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Spin, out var spinCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                var spins = spinCol.AsSpan<SpinComponent>();
                for (var i = from; i < to; i++)
                {
                    var tx = txCol.Get<TransformData>(i);
                    var delta = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, spins[i].Speed * dt);
                    var cur = new Quaternion(tx.Rotation.X, tx.Rotation.Y, tx.Rotation.Z, tx.Rotation.W);
                    var next = Quaternion.Normalize(delta * cur);
                    txCol.Set(i, tx with { Rotation = new Vector4(next.X, next.Y, next.Z, next.W) });
                }
            });
        });

    /// <summary>The Game: renders with the Forward+ and 2D paths and spins.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        requires: [RenderPlugin.Plugin, RenderPlugins.Default],
        register: [Spin, SpinSystem]);
}
