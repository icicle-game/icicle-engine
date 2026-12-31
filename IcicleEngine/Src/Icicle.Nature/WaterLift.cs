using System.Numerics;
using Icicle.Core;
using Icicle.Physics;

namespace Icicle.Nature;

/// <summary>Lets rigid bodies and limp figures float in the <see cref="Water"/> they are in, and characters swim.</summary>
internal static class WaterLift
{
    /// <summary>Kilograms of a cubic meter of water.</summary>
    private const float Density = 1000f;

    /// <summary>How fast a slow body that weighs as much as the water in its place comes to rest, per second. A fast one is held back harder, and a small one harder than a big one.</summary>
    private const float Drag = 1.2f;

    /// <summary>How much of the box around its points a hull fills, where only its mass is known.</summary>
    private const float HullShare = 0.6f;

    /// <summary>How much of a character is under water when it neither stands nor sinks: all but the head.</summary>
    private const float Swims = 0.8f;

    /// <summary>How fast a character that is all under water stops falling or rising, and takes the speed of the current, per second.</summary>
    private const float Hold = 3f;

    /// <summary>A body as water sees it: a box around its middle, with half its sides as they lie in the world.</summary>
    private readonly record struct Hull(Vector3 At, Vector3 X, Vector3 Y, Vector3 Z, float Volume, float Mass);

    public static SystemDefinition System { get; } = SystemDefinition.Define(
        "icicle.water.float",
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        before: [PhysicsStep.PrepareSystemId],
        run: static (World world, PhysicsSyncState physics, TimeData time, FixedTimeData fixedTime, Query<RigidBody, Collider, Transform, Velocity> bodies, Query<CharacterController, Transform> characters) =>
        {
            physics.WaterForces.Clear();
            var waters = WaterBody.Collect(world, now: true);
            if (waters.Count == 0) return;

            // The moment that this step of the physics is at, however many of them one picture has.
            var now = time.Elapsed - fixedTime.Accumulator;
            var gravity = PhysicsStep.GravityOf(world);
            var highest = waters.Max(static w => w.Center.Y + w.Water.WaveHeight);
            foreach (var (entity, body, collider, place, velocity) in bodies)
            {
                if (body.Kind != RigidBodyKind.Dynamic || HullOf(world, entity, body, collider, place, highest) is not { } hull) continue;
                Push(entity, hull, velocity, physics.VolumeOverrides.TryGetValue(entity, out var over) ? over.CustomGravity : gravity * body.GravityScale);
            }
            foreach (var figure in world.FindObjectResource<LimpFigures>(LimpFigures.Definition)?.All.Values ?? Enumerable.Empty<LimpFigure>())
            {
                if (figure.IsReleased) continue;
                foreach (var part in figure.Parts)
                {
                    if (world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!.GetBody(part.Joint) is not { } limb || limb.Translation.Y - part.Shape.HalfHeight - part.Shape.Radius > highest) continue;
                    var (half, volume) = SizeOf(part.Shape);
                    Push(part.Joint, Lying(part.Shape.Kind, limb.Translation, limb.Rotation, half, volume, limb.Mass), new Velocity { Linear = limb.Linear, Angular = limb.Angular }, gravity);
                }
            }
            foreach (var (entity, character, place) in characters)
            {
                var (at, high) = (place.Translation, 2f * (character.HalfHeight + character.Radius));
                if (!WaterBody.TrySurface(waters, at, now, out var surface, out var flow)) continue;
                var under = Math.Clamp((surface - at.Y) / high + 0.5f, 0f, 1f);
                if (under == 0f) continue;
                var pushed = physics.CharacterVolumeForces.GetValueOrDefault(entity);
                // The current takes who swims, and nobody who is in the water up to the hips.
                var carried = Math.Clamp(2f * under / Swims - 1f, 0f, 1f);
                physics.CharacterVolumeForces[entity] = (
                    pushed.Acceleration - gravity * character.GravityScale * (under / Swims) + new Vector3(flow.X, 0f, flow.Y) * (Hold * under * carried),
                    pushed.Drag + Hold * under);
            }

            void Push(Entity body, in Hull hull, in Velocity velocity, Vector3 pull)
            {
                var (force, torque) = Lift(waters, hull, velocity, pull, now, fixedTime.Step);
                if (force != Vector3.Zero || torque != Vector3.Zero) physics.WaterForces.Add((body, force, torque));
            }
        });

    private static (Vector3 Force, Vector3 Torque) Lift(List<WaterBody> waters, in Hull hull, in Velocity velocity, Vector3 gravity, float now, float dt)
    {
        // Eight equal parts, two along each side. Above each other they lie half a side apart, as halves do. Next to each other
        // they lie a little further apart, where two points balance a tilted box like its whole surface does.
        var part = hull.Volume * Density / 8f;
        var (x, y, z) = (Apart(hull.X), Apart(hull.Y), Apart(hull.Z));
        static float Upright(Vector3 side) => side.Y * side.Y / side.LengthSquared();
        static Vector3 Apart(Vector3 side) => side * SimMath.Lerp(0.57735f, 0.5f, Upright(side));
        static Vector3 Up(Vector3 side) => side * Upright(side) * MathF.Sign(side.Y);
        // From the middle of a part to its top, as a height and along the sides that stand.
        var reach = 0.5f * new Vector3(hull.X.Y, hull.Y.Y, hull.Z.Y).Length();
        var top = 0.5f * (Up(hull.X) + Up(hull.Y) + Up(hull.Z));

        // Taken at the end of the step, as it would be without the water: a body that weighs next to nothing would be thrown back
        // and forth by a push that belongs to where it was. The water then yields by what it changes itself in the step.
        var size = SimMath.Pow(hull.Volume, 1f / 3f);
        var falling = velocity.Linear + gravity * dt;
        var stiffness = part * gravity.Length() / (2f * reach);
        var (force, torque, resistance) = (Vector3.Zero, Vector3.Zero, 0f);
        for (var i = 0; i < 8; i++)
        {
            var arm = ((i & 1) == 0 ? x : -x) + ((i & 2) == 0 ? y : -y) + ((i & 4) == 0 ? z : -z);
            var at = hull.At + arm;
            if (!WaterBody.TrySurface(waters, at, now, out var surface, out var flow)) continue;
            var share = Math.Clamp((surface - at.Y - (falling + Vector3.Cross(velocity.Angular, arm)).Y * dt) / (2f * reach) + 0.5f, 0f, 1f);
            if (share == 0f) continue;
            // The water pushes in the middle of what is under it.
            arm -= top * (1f - share);
            var pushedAside = share * part;
            var against = falling + Vector3.Cross(velocity.Angular, arm) - new Vector3(flow.X, 0f, flow.Y);
            var drag = Drag + against.Length() / (2f * size);
            var push = -pushedAside * (gravity + drag * against);
            (force, torque) = (force + push, torque + Vector3.Cross(arm, push));
            resistance += pushedAside * drag + (share < 1f ? stiffness * dt : 0f);
        }
        var yields = 1f / (1f + resistance * dt / hull.Mass);
        return (force * yields, torque * yields);
    }

    /// <summary>Null for a body that is all above <paramref name="highest"/>, and for a convex hull that the physics has not made yet.</summary>
    private static Hull? HullOf(World world, Entity entity, in RigidBody body, in Collider collider, in Transform place, float highest)
    {
        var shape = new QueryShape(collider.Shape, collider.HalfExtents, collider.Radius, collider.HalfHeight).Scaled(place.Scale);
        var middle = Vector3.Zero;
        var (half, volume) = SizeOf(shape);
        if (collider.Shape == ColliderShapeKind.ConvexHull)
        {
            if (world.GetObject<Vector3[]>(entity, PhysicsComponents.ConvexHull) is not { Length: > 0 } points) return null;
            var (low, high) = (points[0], points[0]);
            foreach (var point in points) (low, high) = (Vector3.Min(low, point), Vector3.Max(high, point));
            half = (high - low) / 2f * Vector3.Abs(place.Scale);
            middle = (high + low) / 2f * place.Scale;
        }
        var rotation = PhysicsStep.NormalizeOrIdentity(place.Rotation);
        var at = place.Translation + Vector3.Transform(middle, rotation);
        if (at.Y - half.Length() > highest) return null;

        var density = collider.Density > 0f ? collider.Density : Density;
        var mass = body.Mass > 0f ? body.Mass : density * volume;
        if (collider.Shape == ColliderShapeKind.ConvexHull)
        {
            if (world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)?.GetBody(entity) is not { } made) return null;
            mass = made.Mass;
            volume = body.Mass > 0f ? 8f * half.X * half.Y * half.Z * HullShare : mass / density;
        }
        return volume > 0f && mass > 0f ? Lying(collider.Shape, at, rotation, half, volume, mass) : null;
    }

    /// <summary>Half the sides of the box around a shape, and its volume; 0 for a hull, which only the physics knows.</summary>
    private static (Vector3 Half, float Volume) SizeOf(in QueryShape shape)
    {
        var (r, h) = (shape.Radius, shape.HalfHeight);
        return shape.Kind switch
        {
            ColliderShapeKind.Box => (shape.HalfExtents, 8f * shape.HalfExtents.X * shape.HalfExtents.Y * shape.HalfExtents.Z),
            ColliderShapeKind.Sphere => (new Vector3(r), 4f / 3f * MathF.PI * r * r * r),
            ColliderShapeKind.Capsule => (new Vector3(r, h + r, r), MathF.PI * r * r * (2f * h + 4f / 3f * r)),
            ColliderShapeKind.Cylinder => (new Vector3(r, h, r), MathF.PI * r * r * 2f * h),
            _ => (Vector3.Zero, 0f),
        };
    }

    private static Hull Lying(ColliderShapeKind kind, Vector3 at, Quaternion rotation, Vector3 half, float volume, float mass)
    {
        var (x, y, z) = (Vector3.Transform(Vector3.UnitX, rotation), Vector3.Transform(Vector3.UnitY, rotation), Vector3.Transform(Vector3.UnitZ, rotation));
        // A round body has no corners that turn with it.
        if (kind == ColliderShapeKind.Sphere) (x, y, z) = (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        if (kind is ColliderShapeKind.Capsule or ColliderShapeKind.Cylinder && Vector3.Cross(y, Vector3.UnitY) is var level && level.LengthSquared() > 1e-6f)
        {
            x = Vector3.Normalize(level);
            z = Vector3.Cross(x, y);
        }
        return new Hull(at, x * half.X, y * half.Y, z * half.Z, volume, mass);
    }
}
