using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>
/// Reads the body an Entity gets in the Physics World from its Components, with the Collider scaled by the Transform.
/// The NavMesh reads its geometry here too, so it can only be baked from what physics collides with.
/// </summary>
internal static class BodyRows
{
    public static readonly IReadOnlyList<QueryTerm> Terms =
    [
        QueryTerm.Read(PhysicsComponents.RigidBody),
        QueryTerm.Read(PhysicsComponents.Collider),
        QueryTerm.Read(CoreComponents.Transform),
        QueryTerm.Read(PhysicsComponents.Velocity),
        QueryTerm.Read(PhysicsComponents.PhysicsHandle),
        QueryTerm.Opt(CoreComponents.ChildOf),
        QueryTerm.Opt(PhysicsComponents.ConvexHull),
        QueryTerm.Opt(PhysicsComponents.HeightField),
        QueryTerm.Opt(PhysicsComponents.BlockingVolume),
        QueryTerm.Opt(VolumeComponents.Volume),
    ];

    public static readonly IReadOnlyList<QueryTerm> Terms2D =
    [
        QueryTerm.Read(PhysicsComponents.RigidBody2D),
        QueryTerm.Read(PhysicsComponents.Collider2D),
        QueryTerm.Read(CoreComponents.Transform),
        QueryTerm.Read(PhysicsComponents.Velocity2D),
        QueryTerm.Read(PhysicsComponents.PhysicsHandle),
        QueryTerm.Opt(CoreComponents.ChildOf),
    ];

    /// <summary>A body belongs to a root Entity.</summary>
    public static bool IsRoot(RowCursor row) => !row.Has(CoreComponents.ChildOf);

    /// <summary>True for a <c>BlockingVolume</c> whose <c>Volume</c> is disabled; it has no body until it is enabled again.</summary>
    public static bool IsDisabled(RowCursor row) =>
        row.Has(PhysicsComponents.BlockingVolume) && !row.Get(VolumeComponents.Volume).IsEnabled;

    /// <summary>The body of a row of <see cref="Terms"/> or <see cref="Terms2D"/>.</summary>
    public static RigidBodyDesc Read(RowCursor row) =>
        row.Has(PhysicsComponents.RigidBody) && row.Has(PhysicsComponents.Collider) ? Read3D(row) : Read2D(row);

    private static RigidBodyDesc Read3D(RowCursor row)
    {
        var rb = row.Get(PhysicsComponents.RigidBody);
        var col = row.Get(PhysicsComponents.Collider);
        var tf = row.Get(CoreComponents.Transform);
        var vel = row.Get(PhysicsComponents.Velocity);
        // A BlockingVolume is static and has the shape of its Volume, also before the System that writes both to its
        // RigidBody and Collider has run: a NavMesh is baked in Edit Mode, where it never does.
        Volume? volume = row.Has(PhysicsComponents.BlockingVolume) ? row.Get(VolumeComponents.Volume) : null;
        var shape = volume is { } v
            ? new QueryShape(ShapeOf(v.Shape), v.HalfExtents, v.Radius, v.HalfHeight, null)
            : new QueryShape(
                col.Shape,
                col.HalfExtents,
                col.Radius,
                col.HalfHeight,
                row.Has(PhysicsComponents.ConvexHull) ? row.GetObject<Vector3[]>(PhysicsComponents.ConvexHull) : null);
        return new RigidBodyDesc(
            volume is null ? rb.Kind : RigidBodyKind.Static,
            false,
            tf.Translation,
            PhysicsStep.NormalizeOrIdentity(tf.Rotation),
            vel.Linear,
            vel.Angular,
            rb.Mass,
            rb.Flags,
            new BodyDynamicProperties(rb.GravityScale, rb.LinearDamping, rb.AngularDamping),
            new SurfaceMaterial(col.Friction, col.Restitution, col.Density, new CollisionLayers(col.Layers, col.Mask), col.Flags),
            shape.Scaled(tf.Scale),
            Ground: shape.Kind == ColliderShapeKind.HeightField && row.Has(PhysicsComponents.HeightField) ? row.GetObject<HeightField>(PhysicsComponents.HeightField)!.Heights : null);
    }

    private static RigidBodyDesc Read2D(RowCursor row)
    {
        var rb = row.Get(PhysicsComponents.RigidBody2D);
        var col = row.Get(PhysicsComponents.Collider2D);
        var tf = row.Get(CoreComponents.Transform);
        var vel = row.Get(PhysicsComponents.Velocity2D);
        var shape = new QueryShape2D(
            col.Shape,
            col.HalfExtents,
            col.Radius,
            col.HalfHeight,
            col.Shape == ColliderShape2DKind.Polygon
                ? ((ReadOnlySpan<Vector2>)col.Vertices)[..(int)Math.Min(col.VertexCount, PhysicsConstants.MaxPolygon2DVertices)].ToArray()
                : null);
        return new RigidBodyDesc(
            rb.Kind,
            true,
            new Vector3(tf.Translation.X, tf.Translation.Y, 0f),
            PhysicsStep.AboutZ(TransformMath.Angle2D(tf.Rotation)),
            new Vector3(vel.Linear, 0f),
            new Vector3(0f, 0f, vel.Angular),
            rb.Mass,
            rb.Flags,
            new BodyDynamicProperties(rb.GravityScale, rb.LinearDamping, rb.AngularDamping),
            new SurfaceMaterial(col.Friction, col.Restitution, col.Density, new CollisionLayers(col.Layers, col.Mask), col.Flags),
            default,
            shape.Scaled(new Vector2(tf.Scale.X, tf.Scale.Y)));
    }

    public static ColliderShapeKind ShapeOf(VolumeShape shape) => shape switch
    {
        VolumeShape.Sphere => ColliderShapeKind.Sphere,
        VolumeShape.Capsule => ColliderShapeKind.Capsule,
        _ => ColliderShapeKind.Box,
    };
}
