using System;
using System.Numerics;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;

/// <summary>Walks around the meadow by itself, until somebody takes over.</summary>
[IcicleComponent("gallery.Stroller")]
public partial struct Stroller
{
    /// <summary>The Entity below it with the Animation Player.</summary>
    public Entity Figure;
    public Entity Camera;

    /// <summary>A key was pressed, so that it goes where it is told.</summary>
    public bool Led;

    /// <summary>How far it has turned, and the camera behind it, in radians.</summary>
    public float Heading;
    public float View = 2.6f;

    /// <summary>How fast it goes now, smoothed: what the limbs follow.</summary>
    public float Stride;
}

/// <summary>
/// The Scene alone makes the meadow: a Terrain with Plants that were painted with the brush of the Viewport, a Wind, and a Water in
/// a hollow. What walks through it has a Plant Pusher at its feet, so the grass bends out of its way.
/// </summary>
public static class MeadowHall
{
    // The place of the parameter in Assets/Ragdoll/Animations/faller.animgraph.
    private const int SpeedParam = 0;

    public static IDefinedEntry[] Entries
    {
        get
        {
            var follow = new FollowCamera();
            return [Stroller.Definition, StrollSystem, ViewSystem(follow), follow.System("gallery.strollCamera")];
        }
    }

    /// <summary>
    /// The way around the meadow: the path that was left bare of plants, but for a turn through the high grass down to the pond.
    /// </summary>
    private static Vector2 Way(float angle)
    {
        var path = 22f + 5f * SimMath.Sin(2f * angle) + 2f * SimMath.Sin(3f * angle + 1f);
        var fromPond = MathF.IEEERemainder(angle - 0.75f, MathF.Tau);
        return new Vector2(SimMath.Cos(angle), SimMath.Sin(angle)) * path * (1f - 0.22f * SimMath.Exp(-5f * fromPond * fromPond));
    }

    private static readonly SystemDefinition StrollSystem = SystemDefinition.Define(
        "gallery.stroll",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        run: static (InputStateStore input, Query<Mut<Stroller>, Transform, Mut<CharacterMove>> strollers) =>
        {
            var (x, z) = input.Axis2d("walk");
            var told = new Vector3((float)x, 0f, (float)z);
            foreach (var (row, at, move) in strollers)
            {
                if (told != Vector3.Zero) row.Value = row.Value with { Led = true };
                var here = new Vector2(at.Translation.X, at.Translation.Z);
                var ahead = Way(SimMath.Atan2(here.Y, here.X) + 0.06f) - here;
                var walk = row.Value.Led
                    ? 3f * Vector3.Transform(told, SimMath.AxisAngle(Vector3.UnitY, row.Value.View))
                    : 1.5f * Vector3.Normalize(new(ahead.X, 0f, ahead.Y));
                move.Value = new CharacterMove { Velocity = walk };
            }
        });

    private static SystemDefinition ViewSystem(FollowCamera follow) => SystemDefinition.Define(
        "gallery.strollView",
        on: CoreSchedules.Update,
        run: (InputStateStore input, TimeData time, ScreenPrinter screen, Query<Mut<Stroller>, CharacterState> strollers, Query<Mut<Transform>, Mut<AnimationController>> figures) =>
        {
            foreach (var (entity, row, state) in strollers)
            {
                var stroller = row.Value;
                var velocity = state.Velocity with { Y = 0f };
                var soon = 1f - SimMath.Exp(-10f * time.Dt);
                stroller.Stride = SimMath.Lerp(stroller.Stride, velocity.Length(), soon);
                if (velocity.Length() > 0.1f)
                {
                    var turn = MathF.IEEERemainder(SimMath.Atan2(-velocity.X, -velocity.Z) - stroller.Heading, MathF.Tau);
                    stroller.Heading += turn * soon;
                    // From behind and a little to the side, unless the mouse turns the view.
                    if (!stroller.Led) stroller.View += MathF.IEEERemainder(stroller.Heading - 0.7f - stroller.View, MathF.Tau) * (1f - SimMath.Exp(-0.7f * time.Dt));
                }
                if (input.IsMouseDown(0)) stroller.View -= (float)input.MouseDelta.Dx * 0.005f;
                row.Value = stroller;
                follow.Follow(stroller.Camera, entity, new CameraOrbit(Distance: 5.2f, stroller.View, 0.22f, Pivot: new(0f, 0.6f, 0f), HalfLife: 0.08f));
                if (!figures.TryGet(stroller.Figure, out var at, out var graph)) continue;
                at.Value = at.Value with { Rotation = SimMath.AxisAngle(Vector3.UnitY, stroller.Heading) };
                graph.Value = graph.Value.WithParam(SpeedParam, stroller.Stride);
                screen.Print("W A S D: walk | drag: look around", key: "gallery.status", seconds: 0);
            }
        });
}
