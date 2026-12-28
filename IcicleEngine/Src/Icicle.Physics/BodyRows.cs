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
        row.Has(PhysicsComponents.BlockingVolume) && !VolumeData.FromRecord(row.Read(VolumeComponents.Volume)!).IsEnabled;

    /// <summary>The body of a row of <see cref="Terms"/> or <see cref="Terms2D"/>.</summary>
    public static RigidBodyDesc Read(RowCursor row) =>
        row.Has(PhysicsComponents.RigidBody) && row.Has(PhysicsComponents.Collider) ? Read3D(row) : Read2D(row);

    private static RigidBodyDesc Read3D(RowCursor row)
    {
        var rb = row.Read(PhysicsComponents.RigidBody)!;
        var col = row.Read(PhysicsComponents.Collider)!;
        var tf = row.Read(CoreComponents.Transform)!;
        var vel = row.Read(PhysicsComponents.Velocity)!;
        // A BlockingVolume is static and has the shape of its Volume, also before the System that writes both to its
        // RigidBody and Collider has run: a NavMesh is baked in Edit Mode, where it never does.
        VolumeData? volume = row.Has(PhysicsComponents.BlockingVolume) ? VolumeData.FromRecord(row.Read(VolumeComponents.Volume)!) : null;
        var shape = volume is { } v
            ? new QueryShape(ParseShape(v.Shape), v.HalfExtents, v.Radius, v.HalfHeight, null)
            : new QueryShape(
                ParseShape((string)col["shape"]!),
                ToVec3(col["halfExtents"]),
                (float)col["radius"]!,
                (float)col["halfHeight"]!,
                row.Has(PhysicsComponents.ConvexHull) ? row.GetObject<Vector3[]>(PhysicsComponents.ConvexHull) : null);
        return new RigidBodyDesc(
            volume is null ? RigidBodyKindExtensions.Parse((string)rb["kind"]!) : RigidBodyKind.Static,
            false,
            ToVec3(tf["translation"]),
            PhysicsStep.NormalizeOrIdentity(ToVec4(tf["rotation"]).AsQuaternion()),
            ToVec3(vel["linear"]),
            ToVec3(vel["angular"]),
            (float)rb["mass"]!,
            (RigidBodyFlags)(uint)rb["flags"]!,
            ReadDynamic(rb),
            ReadSurface(col),
            shape.Scaled(ToVec3(tf["scale"])));
    }

    private static RigidBodyDesc Read2D(RowCursor row)
    {
        var rb = row.Read(PhysicsComponents.RigidBody2D)!;
        var col = row.Read(PhysicsComponents.Collider2D)!;
        var tf = row.Read(CoreComponents.Transform)!;
        var vel = row.Read(PhysicsComponents.Velocity2D)!;
        var kind = ParseShape2D((string)col["shape"]!);
        var shape = new QueryShape2D(
            kind,
            ToVec2(col["halfExtents"]),
            (float)col["radius"]!,
            (float)col["halfHeight"]!,
            kind == ColliderShape2DKind.Polygon ? ReadPolygon((object[])col["vertices"]!, (uint)col["vertexCount"]!) : null);
        return new RigidBodyDesc(
            RigidBodyKindExtensions.Parse((string)rb["kind"]!),
            true,
            new Vector3(ToVec2(tf["translation"]), 0f),
            PhysicsStep.AboutZ(TransformMath.Angle2D(ToVec4(tf["rotation"]))),
            new Vector3(ToVec2(vel["linear"]), 0f),
            new Vector3(0f, 0f, (float)vel["angular"]!),
            (float)rb["mass"]!,
            (RigidBodyFlags)(uint)rb["flags"]!,
            ReadDynamic(rb),
            ReadSurface(col),
            default,
            shape.Scaled(ToVec2(tf["scale"])));
    }

    private static BodyDynamicProperties ReadDynamic(Dictionary<string, object?> rb) =>
        new((float)rb["gravityScale"]!, (float)rb["linearDamping"]!, (float)rb["angularDamping"]!);

    private static SurfaceMaterial ReadSurface(Dictionary<string, object?> col) =>
        new(
            (float)col["friction"]!,
            (float)col["restitution"]!,
            (float)col["density"]!,
            new CollisionLayers((uint)col["layers"]!, (uint)col["mask"]!),
            (ColliderFlags)(uint)col["flags"]!);

    private static Vector2 ToVec2(object? value) => new((float[])value!);
    private static Vector3 ToVec3(object? value) => new((float[])value!);
    private static Vector4 ToVec4(object? value) => new((float[])value!);

    private static ColliderShapeKind ParseShape(string name) => name switch
    {
        "sphere" => ColliderShapeKind.Sphere,
        "capsule" => ColliderShapeKind.Capsule,
        "cylinder" => ColliderShapeKind.Cylinder,
        "convexHull" => ColliderShapeKind.ConvexHull,
        _ => ColliderShapeKind.Box,
    };

    private static ColliderShape2DKind ParseShape2D(string name) => name switch
    {
        "box" => ColliderShape2DKind.Box,
        "capsule" => ColliderShape2DKind.Capsule,
        "polygon" => ColliderShape2DKind.Polygon,
        _ => ColliderShape2DKind.Circle,
    };

    private static Vector2[] ReadPolygon(object[] vertices, uint count) =>
        [.. vertices.Take((int)Math.Min(count, (uint)vertices.Length)).Select(ToVec2)];
}
