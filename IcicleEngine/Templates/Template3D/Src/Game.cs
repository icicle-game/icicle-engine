using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Turns its Entity about the Y axis, in radians per second.</summary>
[IcicleComponent("game.Spin")]
public partial struct SpinComponent
{
    public float Speed;
}

public static class Game
{
    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "game.spin",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["spinning"] = SystemParam.Query([QueryTerm.Read(SpinComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
        },
        run: static ctx =>
        {
            var dt = ctx.Resource<TimeData>("time").Dt;
            ctx.Query("spinning").ForEach((_, row) =>
            {
                var at = row.Get(CoreComponents.Transform);
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, row.Get(SpinComponent.Definition).Speed * dt);
                row.Set(CoreComponents.Transform, at with { Rotation = Quaternion.Normalize(turn * at.Rotation.AsQuaternion()).AsVector4() });
            });
        });

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        requires: [RenderPlugin.Plugin, RenderPlugins.Default],
        register: [SpinComponent.Definition, SpinSystem]);
}
