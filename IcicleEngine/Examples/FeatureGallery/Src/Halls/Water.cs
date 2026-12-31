using System;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Nature;

/// <summary>A camera with a place over the water and one in it.</summary>
[IcicleComponent("gallery.Diver")]
public partial struct Diver
{
    public Vector3 Above;
    public Vector3 AboveAt;
    public Vector3 Below;
    public Vector3 BelowAt;
    public bool Down;

    /// <summary>How far it has come: 0 above and 1 below.</summary>
    public float Way;
}

/// <summary>
/// The Scene alone makes the harbor: a Water that reaches to the horizon, bodies with a density, and on the Entity of the Water
/// the fog and the settings of the picture for a camera under the waves. The code only moves the camera.
/// </summary>
public static class WaterHall
{
    private const float Seconds = 2.5f;

    public static IDefinedEntry[] Entries => [Diver.Definition, DiveSystem];

    private static readonly SystemDefinition DiveSystem = SystemDefinition.Define(
        "gallery.dive",
        on: CoreSchedules.Update,
        run: static (World world, TimeData time, InputStateStore input, ScreenPrinter screen, Query<Mut<Diver>, Mut<Transform>> divers) =>
        {
            foreach (var (row, at) in divers)
            {
                var diver = row.Value;
                if (input.JustPressed("push")) diver.Down = !diver.Down;
                diver.Way = Math.Clamp(diver.Way + (diver.Down ? time.Dt : -time.Dt) / Seconds, 0f, 1f);
                row.Value = diver;
                var way = diver.Way * diver.Way * (3f - 2f * diver.Way);
                var eye = SimMath.Lerp(diver.Above, diver.Below, way);
                at.Value = new Transform(eye, SimMath.LookAt(eye, SimMath.Lerp(diver.AboveAt, diver.BelowAt, way), Vector3.UnitY));
                screen.Print(
                    string.Create(CultureInfo.InvariantCulture, $"Space: {(diver.Down ? "come up" : "dive")} | {Water.DepthAt(world, eye):F1} m under water"),
                    key: "gallery.status", seconds: 0);
            }
        });
}
