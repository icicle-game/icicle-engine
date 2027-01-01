using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>
/// Lets a Camera follow an Entity from a distance and come closer when something is in the way, after physics has moved the Entity.
/// The Camera glides to where this says, so a Game only sets <see cref="Yaw"/> and <see cref="Pitch"/> as the player turns the view.
/// It must be a root Entity.
/// </summary>
[IcicleComponent("icicle.FollowCamera", Icon = "camera", Requires = [typeof(Transform), typeof(FollowCameraState)])]
public partial struct FollowCamera
{
    /// <summary>The Entity it follows. Without one the Camera stays where it is; for another one it glides over.</summary>
    public Entity Target = Entity.None;
    /// <summary>How far it is from the point it looks at.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Distance = 5f;
    /// <summary>How far its view is turned to the left; at 0 it looks along -Z.</summary>
    [IcicleField(Unit = "rad")]
    public float Yaw;
    /// <summary>How far above the target it is, as an angle.</summary>
    [IcicleField(Unit = "rad")]
    public float Pitch;
    /// <summary>The point it looks at, from the origin of the target.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Pivot;
    /// <summary>The room it needs around itself.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Radius = 0.2f;
    /// <summary>How much further than that it stays away from what is in the way.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Clearance = 0.05f;
    /// <summary>The time in which it halves the way that is left; 0 takes it there at once.</summary>
    [IcicleField(Min = 0, Unit = "s")]
    public float HalfLife = 0.12f;
    /// <summary>The physics layers that are in its way.</summary>
    public uint Layers = PhysicsConstants.AllLayers;
    /// <summary>Has it jump to its place instead of gliding there, for a target that was put somewhere else. It does so in this Step, and that switches this off.</summary>
    public bool Jumps;
}

/// <summary>How far a <see cref="FollowCamera"/> is on its way. The engine writes it, and a Game only reads it.</summary>
[IcicleComponent("icicle.FollowCameraState", Derived = true)]
public partial struct FollowCameraState
{
    /// <summary>The point it looks at now.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Pivot;
    /// <summary>Which way it is turned now, before it makes room for what is in the way.</summary>
    public Quaternion Rotation = Quaternion.Identity;
    /// <summary>How far from that point it is now.</summary>
    [IcicleField(Unit = "m")]
    public float Distance;
    /// <summary>Whether something was in its way in the last Step.</summary>
    public bool Obstructed;
    /// <summary>Whether there was a target in the last Step. Without one before, it jumps to its place.</summary>
    public bool HasTarget;
}

internal static class FollowCameras
{
    public static SystemDefinition System { get; } = SystemDefinition.Define(
        "icicle.followCamera",
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.TransformSetId],
        after: [PhysicsStep.InterpolateSystemId],
        edit: EditPolicy.Skip,
        pinned: true,
        run: static (World world, TimeData time, Query<FollowCamera> cameras, Query<Transform, Mut<GlobalTransform>> places) =>
        {
            if (!cameras.Any()) return;
            // A jump may add a Component, which a loop over the rows does not survive.
            var all = new List<(Entity, FollowCamera)>();
            foreach (var (camera, follow) in cameras) all.Add((camera, follow));
            foreach (var (camera, follow) in all) Move(world, places.Rows, camera, follow, time.Dt);
        });

    private static void Move(World world, Query places, Entity camera, FollowCamera follow, float seconds)
    {
        var state = world.Get<FollowCameraState>(camera);
        if (!world.TryGet(follow.Target, out GlobalTransform target))
        {
            if (state.HasTarget) world.Set(camera, state with { HasTarget = false, Obstructed = false });
            return;
        }
        if (WhyNot(world, camera, follow, target.Translation) is { } why) throw new InvalidOperationException($"{FollowCamera.Definition.Id} on {camera} {why}.");
        if (seconds <= 0f) return;

        var jumps = follow.Jumps || !state.HasTarget;
        var place = Next(camera, follow, ref state, target.Translation, jumps, seconds, world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries));
        world.Set(camera, place);
        world.Set(camera, state);
        if (follow.Jumps) world.Set(camera, follow with { Jumps = false });
        if (jumps) CameraShown.Jumped(world, camera);
        TransformMath.PlaceSubtree(camera, places, world);
    }

    private static string? WhyNot(World world, Entity camera, in FollowCamera follow, Vector3 target)
    {
        if (camera == follow.Target) return "follows itself";
        if (world.Has<ChildOf>(camera)) return "is below another Entity, and a Camera that follows must be a root Entity";
        if (!float.IsFinite(target.X + target.Y + target.Z)) return "follows something whose place is not finite";
        return follow is { Distance: > 0f, Radius: > 0f, Clearance: >= 0f, HalfLife: >= 0f } &&
            float.IsFinite(follow.Distance + follow.Radius + follow.Clearance + follow.HalfLife + follow.Yaw + follow.Pitch + follow.Pivot.X + follow.Pivot.Y + follow.Pivot.Z)
                ? null
                : "has a number that cannot be: Distance and Radius are above 0, Clearance and HalfLife not below, and all are finite";
    }

    /// <summary>Goes on towards the wanted place, and then makes room along the whole way from the point that it looks at.</summary>
    private static Transform Next(Entity camera, in FollowCamera follow, ref FollowCameraState state, Vector3 target, bool jumps, float seconds, PhysicsQueries? queries)
    {
        var pivot = target + follow.Pivot;
        var pitch = Math.Clamp(follow.Pitch, -1.56f, 1.56f);
        var rotation = SimMath.YawPitchRoll(follow.Yaw, -pitch, 0);
        var alpha = jumps || follow.HalfLife == 0 ? 1 : (float)(1 - SimMath.Pow(.5, (double)seconds / follow.HalfLife));
        state.HasTarget = true;
        state.Pivot = SimMath.Lerp(state.Pivot, pivot, alpha);
        state.Rotation = Quaternion.Normalize(SimMath.Slerp(state.Rotation, rotation, alpha));
        state.Distance += (follow.Distance - state.Distance) * alpha;
        var offset = state.Pivot - pivot + Vector3.Transform(Vector3.UnitZ, state.Rotation) * state.Distance;
        var distance = offset.Length();
        state.Obstructed = false;
        if (distance > 1e-6f)
        {
            var axis = offset / distance;
            var filter = new PhysicsQueryFilter(follow.Layers, [camera, follow.Target], IncludeSensors: false);
            if (queries?.ShapeCast(QueryShape.Sphere(follow.Radius), QueryPose.At(pivot), axis, distance, filter) is { } hit)
            {
                offset = axis * Math.Clamp(hit.Distance - follow.Clearance, 0, distance);
                state.Distance = Math.Min(state.Distance, offset.Length());
                state.Pivot = pivot;
                state.Obstructed = true;
            }
            rotation = SimMath.YawPitchRoll(SimMath.Atan2(axis.X, axis.Z), -SimMath.Asin(Math.Clamp(axis.Y, -1, 1)), 0);
        }
        return new Transform(pivot + offset, rotation);
    }
}
