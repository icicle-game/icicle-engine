using System.Numerics;
using Icicle.Core;

/// <summary>Turns its Entity about the Z axis, in radians per second.</summary>
[IcicleComponent("game.Spin")]
public partial struct Spin
{
    public float Speed;
}

public static class Game
{
    private static readonly SystemDefinition SpinSystem = SystemDefinition.Define(
        "game.spin",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Spin, Mut<Transform>> spinning) =>
        {
            foreach (var (spin, at) in spinning)
            {
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, spin.Speed * time.Dt);
                at.Value = at.Value with { Rotation = Quaternion.Normalize(turn * at.Value.Rotation) };
            }
        });

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        register:
        [
            Spin.Definition, SpinSystem,
        ]);
}
