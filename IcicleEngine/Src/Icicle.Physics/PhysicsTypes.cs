using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Stable contract identifiers shared between <c>Icicle.Physics</c> and physics backends.</summary>
public static class PhysicsContracts
{
    /// <summary>Backend capability id that concrete physics plugins provide and <see cref="PhysicsPlugin"/> requires.</summary>
    public const string BackendContractId = "icicle.physics.backend";
}

/// <summary>Shared physics sentinel values and planar defaults.</summary>
public static class PhysicsConstants
{
    public const uint AllLayers = 0xFFFF_FFFFu;
    public const uint NoBodyHandle = 0xFFFF_FFFFu;
    /// <summary>Half-thickness along Z when extruding 2D shapes into a 3D solver.</summary>
    public const float PlanarHalfDepth = 0.5f;
    public const float MinShapeDimension = 1e-4f;
    public const int MaxPolygon2DVertices = 8;
}

/// <summary>Motion category of a rigid body.</summary>
public enum RigidBodyKind : uint
{
    /// <summary>Never moved by physics; writing the Transform puts it elsewhere at once.</summary>
    Static = 0,
    /// <summary>Moved by gravity, forces and collisions; writing the Transform puts it elsewhere at once.</summary>
    Dynamic = 1,
    /// <summary>Moves to where the Game writes the Transform and pushes dynamic bodies on the way, but nothing pushes it.</summary>
    Kinematic = 2,
}

/// <summary>Bit flags stored on <c>icicle.RigidBody.flags</c> and <c>icicle.RigidBody2D.flags</c>.</summary>
[Flags]
public enum RigidBodyFlags : uint
{
    None = 0,
    /// <summary>Lets the body sleep once it rests, which costs no time until something moves it.</summary>
    CanSleep = 1,
    /// <summary>Sweeps a fast dynamic body along its way, so that it does not pass through thin Colliders.</summary>
    Ccd = 2,
}

/// <summary>Bit flags stored on <c>icicle.Collider.flags</c> and <c>icicle.Collider2D.flags</c>.</summary>
[Flags]
public enum ColliderFlags : uint
{
    None = 0,
    /// <summary>Stops nothing and reports what comes in and leaves.</summary>
    Sensor = 1,
    /// <summary>Reports when it begins and stops touching another Collider.</summary>
    Events = 2,
}

/// <summary>The shapes of 3D Colliders, all convex but the last.</summary>
public enum ColliderShapeKind : uint
{
    Box = 0,
    Sphere = 1,
    /// <summary>A cylinder along Y with round ends beyond its height.</summary>
    Capsule = 2,
    /// <summary>Along Y.</summary>
    Cylinder = 3,
    /// <summary>The smallest convex shape around the points of the <c>icicle.ConvexHull</c> Component, at least 4 that are not in one plane.</summary>
    ConvexHull = 4,
    /// <summary>The ground of the <c>icicle.Terrain</c> on the same Entity, whose <see cref="RigidBody"/> is static. What comes from below passes through.</summary>
    HeightField = 5,
}

/// <summary>2D convex collider shape families in the XY plane.</summary>
public enum ColliderShape2DKind : uint
{
    Circle = 0,
    Box = 1,
    /// <summary>A box along Y with round ends beyond its height.</summary>
    Capsule = 2,
    /// <summary>The convex outline around 3 to 8 corners.</summary>
    Polygon = 3,
}

/// <summary>
/// Bidirectional 32-bit collision layer pair: two colliders interact only when
/// each collider's <see cref="Membership"/> intersects the other's <see cref="Filter"/>.
/// </summary>
public readonly record struct CollisionLayers(uint Membership = 1u, uint Filter = PhysicsConstants.AllLayers)
{
    public static CollisionLayers Default => new(1u, PhysicsConstants.AllLayers);

    public bool InteractsWith(in CollisionLayers other) =>
        (Membership & other.Filter) != 0u && (other.Membership & Filter) != 0u;

    public bool MatchesMask(uint mask) => (Membership & mask) != 0u;
}

/// <summary>Surface friction, restitution, density, collision layers, and sensor/event flags.</summary>
public readonly record struct SurfaceMaterial(
    float Friction = 0.2f,
    float Restitution = 0f,
    float Density = 1000f,
    CollisionLayers Layers = default,
    ColliderFlags Flags = ColliderFlags.None)
{
    public bool IsSensor => (Flags & ColliderFlags.Sensor) != 0;
    public bool ReportsEvents => (Flags & ColliderFlags.Events) != 0;

    public static SurfaceMaterial Default => new(0.2f, 0f, 1000f, CollisionLayers.Default, ColliderFlags.None);
}

/// <summary>Per-body dynamic integration parameters updatable in-place without rebuilding body handles.</summary>
public readonly record struct BodyDynamicProperties(
    float GravityScale = 1f,
    float LinearDamping = 0.05f,
    float AngularDamping = 0.05f,
    bool OverrideGravity = false,
    Vector3 CustomGravity = default,
    Vector3 ExtraAcceleration = default)
{
    public static BodyDynamicProperties Default => new(1f, 0.05f, 0.05f);
}

/// <summary>A 3D shape to ask physics with: a box, ball, capsule, cylinder or convex hull.</summary>
public readonly record struct QueryShape(
    ColliderShapeKind Kind,
    Vector3 HalfExtents = default,
    float Radius = 0.5f,
    float HalfHeight = 0.5f,
    Vector3[]? Vertices = null)
{
    /// <summary>A box, given by half its width, height and depth in meters.</summary>
    public static QueryShape Box(Vector3 halfExtents) =>
        new(ColliderShapeKind.Box, HalfExtents: halfExtents);

    /// <inheritdoc cref="Box(Vector3)"/>
    public static QueryShape Box(float hx, float hy, float hz) =>
        Box(new Vector3(hx, hy, hz));

    /// <summary>A ball of this radius in meters.</summary>
    public static QueryShape Sphere(float radius) =>
        new(ColliderShapeKind.Sphere, Radius: radius);

    public static QueryShape Capsule(float radius, float halfHeight) =>
        new(ColliderShapeKind.Capsule, Radius: radius, HalfHeight: halfHeight);

    public static QueryShape Cylinder(float radius, float halfHeight) =>
        new(ColliderShapeKind.Cylinder, Radius: radius, HalfHeight: halfHeight);

    public static QueryShape ConvexHull(Vector3[] vertices) =>
        new(ColliderShapeKind.ConvexHull, Vertices: vertices);

    /// <summary>
    /// The shape under a Transform scale. Round shapes stay round: a sphere takes the largest axis, a capsule and a cylinder
    /// the larger of X and Z for their radius. A negative scale mirrors a hull and has no effect on the other, symmetric shapes.
    /// </summary>
    internal QueryShape Scaled(Vector3 scale)
    {
        if (scale == Vector3.One) return this;
        var size = Vector3.Abs(scale);
        var across = MathF.Max(size.X, size.Z);
        return this with
        {
            HalfExtents = HalfExtents * size,
            Radius = Radius * (Kind == ColliderShapeKind.Sphere ? MathF.Max(across, size.Y) : across),
            HalfHeight = HalfHeight * size.Y,
            Vertices = Vertices is null ? null : Array.ConvertAll(Vertices, v => v * scale),
        };
    }

    /// <summary>True when <paramref name="points"/> do not all lie in one plane.</summary>
    public static bool SpansVolume(ReadOnlySpan<Vector3> points) => ConvexHullFaces.SpansVolume(points);
}

/// <summary>2D convex shape descriptor in the XY plane used for 2D bodies and queries.</summary>
public readonly record struct QueryShape2D(
    ColliderShape2DKind Kind,
    Vector2 HalfExtents = default,
    float Radius = 0.5f,
    float HalfHeight = 0.5f,
    Vector2[]? Vertices = null)
{
    public static QueryShape2D Circle(float radius) =>
        new(ColliderShape2DKind.Circle, Radius: radius);

    public static QueryShape2D Box(Vector2 halfExtents) =>
        new(ColliderShape2DKind.Box, HalfExtents: halfExtents);

    public static QueryShape2D Box(float hx, float hy) =>
        Box(new Vector2(hx, hy));

    public static QueryShape2D Capsule(float radius, float halfHeight) =>
        new(ColliderShape2DKind.Capsule, Radius: radius, HalfHeight: halfHeight);

    public static QueryShape2D Polygon(Vector2[] vertices) =>
        new(ColliderShape2DKind.Polygon, Vertices: vertices);

    /// <summary>The shape under the X and Y of a Transform scale, by the rules of <see cref="QueryShape.Scaled"/>.</summary>
    internal QueryShape2D Scaled(Vector2 scale)
    {
        if (scale == Vector2.One) return this;
        var size = Vector2.Abs(scale);
        return this with
        {
            HalfExtents = HalfExtents * size,
            Radius = Radius * (Kind == ColliderShape2DKind.Circle ? MathF.Max(size.X, size.Y) : size.X),
            HalfHeight = HalfHeight * size.Y,
            Vertices = Vertices is null ? null : Array.ConvertAll(Vertices, v => v * scale),
        };
    }

    /// <summary>True when <paramref name="points"/> do not all lie on one line; linear in the point count.</summary>
    public static bool SpansArea(ReadOnlySpan<Vector2> points)
    {
        if (points.Length < 3) return false;
        var p0 = points[0];
        var axis = Vector2.Zero;
        foreach (var p in points)
        {
            if ((p - p0).LengthSquared() > axis.LengthSquared()) axis = p - p0;
        }
        foreach (var p in points)
        {
            var d = p - p0;
            if (MathF.Abs(axis.X * d.Y - axis.Y * d.X) > 1e-6f) return true;
        }
        return false;
    }
}

/// <summary>Full descriptor passed to <see cref="PhysicsWorld.CreateBody"/>.</summary>
/// <param name="Ground">The heights of a <see cref="ColliderShapeKind.HeightField"/>.</param>
public readonly record struct RigidBodyDesc(
    RigidBodyKind Kind,
    bool IsPlanar,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    float Mass,
    RigidBodyFlags Flags,
    BodyDynamicProperties Dynamic,
    SurfaceMaterial Surface,
    QueryShape Shape3D,
    QueryShape2D Shape2D = default,
    TerrainField? Ground = null)
{
    public bool AllowSleeping => (Flags & RigidBodyFlags.CanSleep) != 0;
    public bool ContinuousCollisionDetection => (Flags & RigidBodyFlags.Ccd) != 0;
}

/// <summary>Post-step snapshot of a rigid body returned by <see cref="PhysicsWorld.CopyActiveBodyStates"/>.</summary>
public readonly record struct BodyStateSnapshot(
    Entity Entity,
    uint Handle,
    bool IsPlanar,
    RigidBodyKind Kind,
    bool Sleeping,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity);

/// <summary>Canonical pair contact/sensor start event (<c>A.Raw &lt; B.Raw</c>, <c>Normal</c> points from <c>A</c> to <c>B</c>).</summary>
public readonly record struct ContactEvent(
    Entity A,
    Entity B,
    Entity Sensor,
    Entity Other,
    Vector3 Point,
    Vector3 Normal,
    ColliderFlags Flags)
{
    public bool IsSensor => (Flags & ColliderFlags.Sensor) != 0;
}

/// <summary>Canonical pair contact/sensor end event (<c>A.Raw &lt; B.Raw</c>).</summary>
public readonly record struct ContactEndEvent(
    Entity A,
    Entity B,
    Entity Sensor,
    Entity Other,
    ColliderFlags Flags)
{
    public bool IsSensor => (Flags & ColliderFlags.Sensor) != 0;
}

/// <summary>Constraint kinds supported by <c>icicle.PhysicsJoint</c>.</summary>
public enum PhysicsJointKind : uint
{
    /// <summary>Holds the anchors together and keeps the rotation the bodies start with relative to each other.</summary>
    Fixed = 0,
    /// <summary>Holds the anchors together and lets the bodies turn freely.</summary>
    Point = 1,
    /// <summary>Keeps the anchors as far apart as the limits allow.</summary>
    Distance = 2,
    /// <summary>Holds the anchors together and lets the bodies turn around the axis only, like a door.</summary>
    Hinge = 3,
    /// <summary>Lets the bodies move along the axis only, without turning.</summary>
    Slider = 4,
}

/// <summary>Bit flags stored on <c>icicle.PhysicsJoint.flags</c>.</summary>
[Flags]
public enum PhysicsJointFlags : uint
{
    None = 0,
    /// <summary>Drive motor toward a target angle/position instead of velocity.</summary>
    MotorPosition = 1,
    /// <summary>Attach <c>BodyB</c> to the fixed world (ignoring <c>BodyA</c>; <c>AnchorA</c> is in world space).</summary>
    FixedToWorld = 2,
    /// <summary>Lets the two bodies collide with each other, which joined bodies otherwise do not.</summary>
    BodiesCollide = 4,
}

/// <summary>Descriptor passed to <see cref="PhysicsWorld.UpsertJoint"/>.</summary>
public readonly record struct JointDesc(
    PhysicsJointKind Kind,
    Entity BodyA,
    Entity BodyB,
    Vector3 AnchorA,
    Vector3 AnchorB,
    Vector3 AxisA,
    Vector3 AxisB,
    float MinLimit,
    float MaxLimit,
    float MotorTarget,
    float MotorMaxForce,
    float SpringFrequency,
    float SpringDamping,
    PhysicsJointFlags Flags)
{
    public bool HasLimits => MinLimit <= MaxLimit;
    public bool MotorPositionMode => (Flags & PhysicsJointFlags.MotorPosition) != 0;
    public bool FixedToWorld => (Flags & PhysicsJointFlags.FixedToWorld) != 0;
    public bool BodiesCollide => (Flags & PhysicsJointFlags.BodiesCollide) != 0;
}

/// <summary>
/// A joint like a shoulder or a knee: body B hangs with its twist axis along that of body A, may bend and swing to the sides
/// by half an angle each way and turn around the axis. All in the space of the two bodies, angles in radians, friction in newton meters.
/// </summary>
public readonly record struct SwingTwistJointDesc(
    Entity BodyA,
    Entity BodyB,
    Vector3 AnchorA,
    Vector3 AnchorB,
    Vector3 TwistAxisA,
    Vector3 TwistAxisB,
    Vector3 BendAxisA,
    Vector3 BendAxisB,
    float BendHalfAngle,
    float SideHalfAngle,
    float TwistHalfAngle,
    float Friction);

/// <summary>Ground contact classification reported by <c>CharacterController</c> and <c>CharacterController2D</c>.</summary>
public enum CharacterGroundState : uint
{
    /// <summary>Touches nothing.</summary>
    InAir = 0,
    /// <summary>Stands on ground it can walk on.</summary>
    OnGround = 1,
    /// <summary>Touches ground that is too steep to walk on.</summary>
    OnSteepGround = 2,
    /// <summary>Touches something that does not carry it, such as a wall, and falls.</summary>
    NotSupported = 3,
}

public static class CharacterGroundStateExtensions
{
    public static string ToWireName(this CharacterGroundState state) => state switch
    {
        CharacterGroundState.InAir => "inAir",
        CharacterGroundState.OnGround => "onGround",
        CharacterGroundState.OnSteepGround => "onSteepGround",
        CharacterGroundState.NotSupported => "notSupported",
        _ => "inAir",
    };
}

/// <summary>Bit flags stored on <c>icicle.CharacterMove.flags</c> and <c>icicle.CharacterMove2D.flags</c>.</summary>
[Flags]
public enum CharacterMoveFlags : uint
{
    None = 0,
    /// <summary>Takes the Y of the wanted velocity as the speed upwards, also in the air.</summary>
    Jump = 1,
    /// <summary>Puts the character where its Transform is and stops its fall.</summary>
    Teleport = 2,
}

/// <summary>Structural configuration for a virtual capsule character controller.</summary>
public readonly record struct CharacterDesc(
    bool IsPlanar,
    float Radius = 0.35f,
    float HalfHeight = 0.55f,
    float MaxSlopeAngle = 0.7853982f,
    float StepUpHeight = 0.4f,
    float StickToFloorDistance = 0.5f,
    float Mass = 70f,
    float MaxStrength = 100f,
    float GravityScale = 1f,
    CollisionLayers Layers = default)
{
    public static CharacterDesc Default(bool planar = false) =>
        new(planar, 0.35f, 0.55f, 0.7853982f, 0.4f, 0.5f, 70f, 100f, 1f, CollisionLayers.Default);
}

/// <summary>Per-step input latched for a virtual capsule character controller.</summary>
public readonly record struct CharacterStepInput(
    Vector3 Position,
    Vector3 DesiredVelocity,
    CharacterMoveFlags Flags,
    float StepUpHeight,
    float StickToFloorDistance,
    float GravityScale,
    Vector3 ExtraAcceleration = default,
    float Drag = 0f);

/// <summary>Post-step output written back to ECS for a character controller.</summary>
public readonly record struct CharacterStepResult(
    Entity Entity,
    bool IsPlanar,
    Vector3 Position,
    Vector3 Velocity,
    CharacterGroundState GroundState,
    Vector3 GroundNormal,
    Vector3 GroundVelocity);

/// <summary>Where a <see cref="QueryShape"/> is in the world, and how it is turned.</summary>
public readonly record struct QueryPose(Vector3 Translation, Quaternion Rotation)
{
    public static QueryPose Identity => new(Vector3.Zero, Quaternion.Identity);
    /// <summary>At this place in the world, not turned.</summary>
    public static QueryPose At(Vector3 translation) => new(translation, Quaternion.Identity);
}

/// <summary>2D pose in the XY plane for narrow-phase queries.</summary>
public readonly record struct QueryPose2D(Vector2 Translation, float Angle = 0f)
{
    public static QueryPose2D Identity => new(Vector2.Zero, 0f);
    public static QueryPose2D At(float x, float y, float angle = 0f) => new(new Vector2(x, y), angle);
}

/// <summary>Layer mask, optional entity exclusion list, and sensor inclusion toggle for narrow-phase queries.</summary>
public readonly record struct PhysicsQueryFilter(
    uint Mask = PhysicsConstants.AllLayers,
    IReadOnlyList<Entity>? Exclude = null,
    bool IncludeSensors = true)
{
    public static PhysicsQueryFilter All => new(PhysicsConstants.AllLayers, null, true);

    public bool IsExcluded(Entity entity)
    {
        if (Exclude is null) return false;
        for (var i = 0; i < Exclude.Count; i++)
        {
            if (Exclude[i] == entity) return true;
        }
        return false;
    }
}

/// <summary>What a ray or a shape that moves through the 3D world hits.</summary>
/// <param name="Entity">The Entity with the Collider.</param>
/// <param name="Distance">How far it went before it hit.</param>
/// <param name="Point">Where it touches the Collider, in the world.</param>
/// <param name="Normal">The direction straight out of the surface there.</param>
public readonly record struct QueryHit(
    Entity Entity,
    float Distance,
    Vector3 Point,
    Vector3 Normal);

/// <summary>Deterministic 2D raycast or shape-cast hit in the XY plane.</summary>
public readonly record struct QueryHit2D(
    Entity Entity,
    float Distance,
    Vector2 Point,
    Vector2 Normal);

/// <summary>Single 3D raycast entry passed to <see cref="PhysicsQueries.RaycastBatch"/>.</summary>
public readonly record struct RaycastRequest(
    Vector3 Origin,
    Vector3 Direction,
    float MaxDistance,
    uint LayerMask = PhysicsConstants.AllLayers,
    bool IncludeSensors = true);

/// <summary>Single 3D shape-cast entry passed to <see cref="PhysicsQueries.ShapeCastBatch"/>.</summary>
public readonly record struct ShapeCastRequest(
    QueryShape Shape,
    QueryPose Pose,
    Vector3 Direction,
    float MaxDistance,
    uint LayerMask = PhysicsConstants.AllLayers,
    bool IncludeSensors = true);

/// <summary>Single 3D shape-overlap entry passed to <see cref="PhysicsQueries.OverlapShapeBatch"/>.</summary>
public readonly record struct OverlapShapeRequest(
    QueryShape Shape,
    QueryPose Pose,
    uint LayerMask = PhysicsConstants.AllLayers,
    bool IncludeSensors = true);

/// <summary>Diagnostic description of a rigid body inside the physics world.</summary>
public readonly record struct PhysicsBodyInfo(
    Entity Entity,
    uint Handle,
    bool Sleeping,
    float Mass,
    Vector3 Translation,
    Quaternion Rotation,
    Vector3 Linear,
    Vector3 Angular,
    bool IsPlanar = false,
    RigidBodyKind Kind = RigidBodyKind.Static);

/// <summary>Runtime counters and build metadata reported by a physics world.</summary>
public readonly record struct PhysicsStats(
    int Bodies,
    int ActiveBodies,
    int Contacts,
    int DroppedEvents,
    long HeapBytes,
    string Build,
    int WorkerThreads,
    int Characters,
    int Joints);

/// <summary>Bit flags stored on <c>icicle.PhysicsVolume.flags</c>.</summary>
[Flags]
public enum PhysicsVolumeFlags : uint
{
    None = 0,
    /// <summary>Replaces gravity by that of the Volume instead of scaling it.</summary>
    OverrideGravity = 1,
    /// <summary>Turns on the buoyancy of the Volume.</summary>
    Fluid = 2,
    /// <summary>Acts on character controllers as well as on bodies.</summary>
    AffectCharacters = 4,
}
