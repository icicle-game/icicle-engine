using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>ECS Component definitions registered by <see cref="PhysicsPlugin"/> and <see cref="Nav.NavPlugin"/>.</summary>
public static class PhysicsComponents
{
    // The 3D and the 2D Component of a pair hold one schema, so a column of either reads both.
    private static readonly ComponentSchema RigidBodySchema = ComponentSchema.Create(
        ("kind", FieldSchema.EnumOf("static", "dynamic", "kinematic")),
        ("mass", FieldSchema.F32.Bounds(min: 0)),
        ("linearDamping", FieldSchema.F32.Default(0.05f).Bounds(min: 0)),
        ("angularDamping", FieldSchema.F32.Default(0.05f).Bounds(min: 0)),
        ("gravityScale", FieldSchema.F32.Default(1f)),
        ("flags", FieldSchema.U32.Default((uint)RigidBodyFlags.CanSleep)));

    private static (string Name, FieldSchema Field)[] SurfaceFields() =>
    [
        ("friction", FieldSchema.F32.Default(0.2f).Bounds(min: 0).Slider(0, 1)),
        ("restitution", FieldSchema.F32.Bounds(min: 0, max: 1).Slider(0, 1)),
        ("density", FieldSchema.F32.Default(1000f).Bounds(min: 0)),
        ("layers", FieldSchema.U32.Default(1u)),
        ("mask", FieldSchema.U32.Default(PhysicsConstants.AllLayers)),
        ("flags", FieldSchema.U32),
    ];

    private static readonly ComponentSchema CharacterSchema = ComponentSchema.Create(
        ("radius", FieldSchema.F32.Default(0.35f).Bounds(min: 0.01)),
        ("halfHeight", FieldSchema.F32.Default(0.55f).Bounds(min: 0.01)),
        ("maxSlopeAngle", FieldSchema.F32.Default(0.7853982f).Bounds(min: 0, max: 1.56)),
        ("stepUpHeight", FieldSchema.F32.Default(0.4f).Bounds(min: 0)),
        ("stickToFloorDistance", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
        ("mass", FieldSchema.F32.Default(70f).Bounds(min: 0)),
        ("maxStrength", FieldSchema.F32.Default(100f).Bounds(min: 0)),
        ("gravityScale", FieldSchema.F32.Default(1f)),
        ("layers", FieldSchema.U32.Default(1u)),
        ("mask", FieldSchema.U32.Default(PhysicsConstants.AllLayers)));

    private static JsonNode SaveVector3Array(Vector3[]? vertices)
    {
        var arr = new JsonArray();
        if (vertices is not null)
        {
            foreach (var v in vertices)
            {
                var pt = new JsonArray
                {
                    (JsonNode?)JsonValue.Create((double)v.X),
                    (JsonNode?)JsonValue.Create((double)v.Y),
                    (JsonNode?)JsonValue.Create((double)v.Z),
                };
                arr.Add((JsonNode?)pt);
            }
        }
        return arr;
    }

    private static Vector3[] LoadVector3Array(JsonNode? node)
    {
        if (node is not JsonArray arr) return [];
        var result = new Vector3[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonArray pt && pt.Count >= 3)
            {
                result[i] = new Vector3(
                    (float)pt[0]!.GetValue<double>(),
                    (float)pt[1]!.GetValue<double>(),
                    (float)pt[2]!.GetValue<double>());
            }
        }
        return result;
    }

    /// <summary>A moving body's poses after the latest two physics steps; zero rotation means none recorded yet.</summary>
    public static ComponentDefinition StepPoses { get; } = ComponentDefinition.Define(
        "icicle.StepPoses",
        ComponentSchema.Create(
            ("previousTranslation", FieldSchema.Vec3f),
            ("previousRotation", FieldSchema.Vec4f),
            ("translation", FieldSchema.Vec3f),
            ("rotation", FieldSchema.Vec4f)),
        derived: true);

    /// <summary>Stable handle assigned by the physics backend; <see cref="PhysicsConstants.NoBodyHandle"/> until built.</summary>
    public static ComponentDefinition PhysicsHandle { get; } = ComponentDefinition.Define(
        "icicle.PhysicsHandle",
        ComponentSchema.Create(("handle", FieldSchema.U32.Default(PhysicsConstants.NoBodyHandle))),
        derived: true);

    public static ComponentDefinition Velocity { get; } = ComponentDefinition.Define(
        "icicle.Velocity",
        ComponentSchema.Create(
            ("linear", FieldSchema.Vec3f),
            ("angular", FieldSchema.Vec3f)));

    public static ComponentDefinition RigidBody { get; } = ComponentDefinition.Define(
        "icicle.RigidBody",
        RigidBodySchema,
        requires: [Velocity, PhysicsHandle, StepPoses],
        track: true);

    public static ComponentDefinition Collider { get; } = ComponentDefinition.Define(
        "icicle.Collider",
        ComponentSchema.Create(
            [
                ("shape", FieldSchema.EnumOf("box", "sphere", "capsule", "cylinder", "convexHull")),
                ("halfExtents", FieldSchema.Vec3f.Default(new[] { 0.5f, 0.5f, 0.5f }).Bounds(min: 0)),
                ("radius", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
                ("halfHeight", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
                .. SurfaceFields(),
            ]),
        track: true);

    /// <summary>Vertex cloud attached alongside <c>icicle.Collider</c> when <c>shape == "convexHull"</c>.</summary>
    public static ComponentDefinition ConvexHull { get; } = ComponentDefinition.DefineObject<Vector3[]>(
        "icicle.ConvexHull",
        track: true,
        serializer: new ValueSerializer<Vector3[]>(SaveVector3Array, LoadVector3Array));

    public static ComponentDefinition ExternalForce { get; } = ComponentDefinition.Define(
        "icicle.ExternalForce",
        ComponentSchema.Create(
            ("force", FieldSchema.Vec3f),
            ("torque", FieldSchema.Vec3f)));

    public static ComponentDefinition ExternalImpulse { get; } = ComponentDefinition.Define(
        "icicle.ExternalImpulse",
        ComponentSchema.Create(
            ("linear", FieldSchema.Vec3f),
            ("angular", FieldSchema.Vec3f)));

    public static ComponentDefinition Velocity2D { get; } = ComponentDefinition.Define(
        "icicle.Velocity2D",
        ComponentSchema.Create(
            ("linear", FieldSchema.Vec2f),
            ("angular", FieldSchema.F32)));

    public static ComponentDefinition RigidBody2D { get; } = ComponentDefinition.Define(
        "icicle.RigidBody2D",
        RigidBodySchema,
        requires: [Velocity2D, PhysicsHandle, StepPoses],
        track: true);

    public static ComponentDefinition Collider2D { get; } = ComponentDefinition.Define(
        "icicle.Collider2D",
        ComponentSchema.Create(
            [
                ("shape", FieldSchema.EnumOf("circle", "box", "capsule", "polygon")),
                ("halfExtents", FieldSchema.Vec2f.Default(new[] { 0.5f, 0.5f }).Bounds(min: 0)),
                ("radius", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
                ("halfHeight", FieldSchema.F32.Default(0.5f).Bounds(min: 0)),
                ("vertices", FieldSchema.Array(FieldSchema.Vec2f, PhysicsConstants.MaxPolygon2DVertices)),
                ("vertexCount", FieldSchema.U32),
                .. SurfaceFields(),
            ]),
        track: true);

    public static ComponentDefinition ExternalForce2D { get; } = ComponentDefinition.Define(
        "icicle.ExternalForce2D",
        ComponentSchema.Create(
            ("force", FieldSchema.Vec2f),
            ("torque", FieldSchema.F32)));

    public static ComponentDefinition ExternalImpulse2D { get; } = ComponentDefinition.Define(
        "icicle.ExternalImpulse2D",
        ComponentSchema.Create(
            ("linear", FieldSchema.Vec2f),
            ("angular", FieldSchema.F32)));

    public static ComponentDefinition CharacterMove { get; } = ComponentDefinition.Define(
        "icicle.CharacterMove",
        ComponentSchema.Create(
            ("velocity", FieldSchema.Vec3f),
            ("flags", FieldSchema.U32)));

    public static ComponentDefinition CharacterState { get; } = ComponentDefinition.Define(
        "icicle.CharacterState",
        ComponentSchema.Create(
            ("groundState", FieldSchema.EnumOf("inAir", "onGround", "onSteepGround", "notSupported")),
            ("groundNormal", FieldSchema.Vec3f),
            ("groundVelocity", FieldSchema.Vec3f),
            ("velocity", FieldSchema.Vec3f)),
        derived: true);

    public static ComponentDefinition CharacterController { get; } = ComponentDefinition.Define(
        "icicle.CharacterController",
        CharacterSchema,
        requires: [CharacterMove, CharacterState, StepPoses],
        track: true);

    public static ComponentDefinition CharacterMove2D { get; } = ComponentDefinition.Define(
        "icicle.CharacterMove2D",
        ComponentSchema.Create(
            ("velocity", FieldSchema.Vec2f),
            ("flags", FieldSchema.U32)));

    public static ComponentDefinition CharacterState2D { get; } = ComponentDefinition.Define(
        "icicle.CharacterState2D",
        ComponentSchema.Create(
            ("groundState", FieldSchema.EnumOf("inAir", "onGround", "onSteepGround", "notSupported")),
            ("groundNormal", FieldSchema.Vec2f),
            ("groundVelocity", FieldSchema.Vec2f),
            ("velocity", FieldSchema.Vec2f)),
        derived: true);

    public static ComponentDefinition CharacterController2D { get; } = ComponentDefinition.Define(
        "icicle.CharacterController2D",
        CharacterSchema,
        requires: [CharacterMove2D, CharacterState2D, StepPoses],
        track: true);

    public static ComponentDefinition PhysicsJoint { get; } = ComponentDefinition.Define(
        "icicle.PhysicsJoint",
        ComponentSchema.Create(
            ("kind", FieldSchema.EnumOf("fixed", "point", "distance", "hinge", "slider")),
            ("bodyA", FieldSchema.EntityRef),
            ("bodyB", FieldSchema.EntityRef),
            ("anchorA", FieldSchema.Vec3f),
            ("anchorB", FieldSchema.Vec3f),
            ("axisA", FieldSchema.Vec3f.Default(new[] { 0f, 1f, 0f })),
            ("axisB", FieldSchema.Vec3f.Default(new[] { 0f, 1f, 0f })),
            ("minLimit", FieldSchema.F32.Default(1f)),
            ("maxLimit", FieldSchema.F32.Default(-1f)),
            ("motorTarget", FieldSchema.F32),
            ("motorMaxForce", FieldSchema.F32.Bounds(min: 0)),
            ("springFrequency", FieldSchema.F32.Bounds(min: 0)),
            ("springDamping", FieldSchema.F32.Bounds(min: 0)),
            ("flags", FieldSchema.U32)),
        track: true);

    /// <summary>Spatial region modifying gravity, drag, buoyancy, and acceleration without rebuilding bodies.</summary>
    public static ComponentDefinition PhysicsVolume { get; } = ComponentDefinition.Define(
        "icicle.PhysicsVolume",
        ComponentSchema.Create(
            ("gravity", FieldSchema.Vec3f.Default(new[] { 0f, -9.81f, 0f })),
            ("gravityScale", FieldSchema.F32.Default(1f)),
            ("linearDrag", FieldSchema.F32.Default(0f).Bounds(min: 0)),
            ("angularDrag", FieldSchema.F32.Default(0f).Bounds(min: 0)),
            ("force", FieldSchema.Vec3f.Default(new[] { 0f, 0f, 0f })),
            ("buoyancy", FieldSchema.F32.Default(0f).Bounds(min: 0)),
            ("flags", FieldSchema.U32.Default((uint)PhysicsVolumeFlags.AffectCharacters)),
            ("filterMask", FieldSchema.U32.Default(PhysicsConstants.AllLayers))),
        requires: [VolumeComponents.Volume]);

    /// <summary>Invisible static barrier whose <c>RigidBody</c> and <c>Collider</c> track its <c>Volume</c>.</summary>
    public static ComponentDefinition BlockingVolume { get; } = ComponentDefinition.DefineTag(
        "icicle.BlockingVolume",
        requires: [VolumeComponents.Volume, RigidBody, Collider]);

    /// <summary>Restricts NavMesh triangle collection to static geometry inside enabled bounds volumes.</summary>
    public static ComponentDefinition NavBoundsVolume { get; } = ComponentDefinition.DefineTag(
        "icicle.NavBoundsVolume",
        requires: [VolumeComponents.Volume]);

    /// <summary>Excludes (or re-includes at higher priority) static triangles during NavMesh baking.</summary>
    public static ComponentDefinition NavModifierVolume { get; } = ComponentDefinition.Define(
        "icicle.NavModifierVolume",
        ComponentSchema.Create(("mode", FieldSchema.EnumOf("exclude", "include"))),
        requires: [VolumeComponents.Volume]);

    /// <summary>Raycast-driven ground-planting IK driver writing <see cref="AnimationComponents.TwoBoneIk"/>.</summary>
    public static ComponentDefinition<FootIkData> FootIk => global::Icicle.Physics.FootIk.Component;
}

/// <summary>Typed helper builders for the five joint kinds stored in <see cref="PhysicsComponents.PhysicsJoint"/>.</summary>
public static class PhysicsJoints
{
    private static float[] ToArr(Vector3 v) => [v.X, v.Y, v.Z];

    public static ComponentInit FixedJoint(
        Entity bodyA,
        Entity bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        bool fixedToWorld = false) =>
        PhysicsComponents.PhysicsJoint.Init(
            ("kind", "fixed"),
            ("bodyA", bodyA),
            ("bodyB", bodyB),
            ("anchorA", ToArr(anchorA)),
            ("anchorB", ToArr(anchorB)),
            ("flags", fixedToWorld ? (uint)PhysicsJointFlags.FixedToWorld : 0u));

    public static ComponentInit PointJoint(
        Entity bodyA,
        Entity bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        bool fixedToWorld = false) =>
        PhysicsComponents.PhysicsJoint.Init(
            ("kind", "point"),
            ("bodyA", bodyA),
            ("bodyB", bodyB),
            ("anchorA", ToArr(anchorA)),
            ("anchorB", ToArr(anchorB)),
            ("flags", fixedToWorld ? (uint)PhysicsJointFlags.FixedToWorld : 0u));

    public static ComponentInit DistanceJoint(
        Entity bodyA,
        Entity bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        float minDistance = 1f,
        float maxDistance = -1f,
        float springFrequency = 0f,
        float springDamping = 0f,
        bool fixedToWorld = false) =>
        PhysicsComponents.PhysicsJoint.Init(
            ("kind", "distance"),
            ("bodyA", bodyA),
            ("bodyB", bodyB),
            ("anchorA", ToArr(anchorA)),
            ("anchorB", ToArr(anchorB)),
            ("minLimit", minDistance),
            ("maxLimit", maxDistance),
            ("springFrequency", springFrequency),
            ("springDamping", springDamping),
            ("flags", fixedToWorld ? (uint)PhysicsJointFlags.FixedToWorld : 0u));

    public static ComponentInit HingeJoint(
        Entity bodyA,
        Entity bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        Vector3? axisA = null,
        Vector3? axisB = null,
        float minAngle = 1f,
        float maxAngle = -1f,
        float motorTarget = 0f,
        float motorMaxForce = 0f,
        bool motorPosition = false,
        float springFrequency = 0f,
        float springDamping = 0f,
        bool fixedToWorld = false)
    {
        var axA = axisA ?? Vector3.UnitY;
        var axB = axisB ?? axA;
        var flags = (motorPosition ? PhysicsJointFlags.MotorPosition : PhysicsJointFlags.None) |
                    (fixedToWorld ? PhysicsJointFlags.FixedToWorld : PhysicsJointFlags.None);
        return PhysicsComponents.PhysicsJoint.Init(
            ("kind", "hinge"),
            ("bodyA", bodyA),
            ("bodyB", bodyB),
            ("anchorA", ToArr(anchorA)),
            ("anchorB", ToArr(anchorB)),
            ("axisA", ToArr(axA)),
            ("axisB", ToArr(axB)),
            ("minLimit", minAngle),
            ("maxLimit", maxAngle),
            ("motorTarget", motorTarget),
            ("motorMaxForce", motorMaxForce),
            ("springFrequency", springFrequency),
            ("springDamping", springDamping),
            ("flags", (uint)flags));
    }

    public static ComponentInit SliderJoint(
        Entity bodyA,
        Entity bodyB,
        Vector3 anchorA = default,
        Vector3 anchorB = default,
        Vector3? axisA = null,
        Vector3? axisB = null,
        float minOffset = 1f,
        float maxOffset = -1f,
        float motorTarget = 0f,
        float motorMaxForce = 0f,
        bool motorPosition = false,
        float springFrequency = 0f,
        float springDamping = 0f,
        bool fixedToWorld = false)
    {
        var axA = axisA ?? Vector3.UnitY;
        var axB = axisB ?? axA;
        var flags = (motorPosition ? PhysicsJointFlags.MotorPosition : PhysicsJointFlags.None) |
                    (fixedToWorld ? PhysicsJointFlags.FixedToWorld : PhysicsJointFlags.None);
        return PhysicsComponents.PhysicsJoint.Init(
            ("kind", "slider"),
            ("bodyA", bodyA),
            ("bodyB", bodyB),
            ("anchorA", ToArr(anchorA)),
            ("anchorB", ToArr(anchorB)),
            ("axisA", ToArr(axA)),
            ("axisB", ToArr(axB)),
            ("minLimit", minOffset),
            ("maxLimit", maxOffset),
            ("motorTarget", motorTarget),
            ("motorMaxForce", motorMaxForce),
            ("springFrequency", springFrequency),
            ("springDamping", springDamping),
            ("flags", (uint)flags));
    }
}

/// <summary>ECS Resource definitions registered by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsResources
{
    public static ResourceDefinition Gravity { get; } = ResourceDefinition.Define(
        "icicle.Gravity",
        ComponentSchema.Create(("value", FieldSchema.Vec3f.Default(new[] { 0f, -9.81f, 0f }))));

    /// <summary>How many collision steps each FixedUpdate takes.</summary>
    public static ResourceDefinition<uint> PhysicsSettings { get; } = ResourceDefinition.Define<uint>(
        "icicle.PhysicsSettings",
        ComponentSchema.Create(("collisionSteps", FieldSchema.U32.Default(1u))));

    public static ResourceDefinition Backend { get; } =
        ResourceDefinition.DefineObject<IPhysicsBackend>("icicle.PhysicsBackend", state: false);

    public static ResourceDefinition World { get; } =
        ResourceDefinition.DefineObject<IPhysicsWorld>("icicle.PhysicsWorld", state: false);

    public static ResourceDefinition Queries { get; } =
        ResourceDefinition.DefineObject<IPhysicsQueries>(
            "icicle.PhysicsQueries",
            state: false,
            threadSafe: !OperatingSystem.IsBrowser());

    internal static ResourceDefinition SyncState { get; } =
        ResourceDefinition.DefineObject<PhysicsSyncState>("icicle.physics.SyncState", state: false);
}

/// <summary>Deterministic buffered contact and sensor transition Messages emitted by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsMessages
{
    public static MessageDefinition CollisionStarted { get; } = MessageDefinition.Define(
        "icicle.CollisionStarted",
        ComponentSchema.Create(
            ("a", FieldSchema.EntityRef),
            ("b", FieldSchema.EntityRef),
            ("point", FieldSchema.Vec3f),
            ("normal", FieldSchema.Vec3f),
            ("flags", FieldSchema.U32)));

    public static MessageDefinition CollisionEnded { get; } = MessageDefinition.Define(
        "icicle.CollisionEnded",
        ComponentSchema.Create(
            ("a", FieldSchema.EntityRef),
            ("b", FieldSchema.EntityRef),
            ("flags", FieldSchema.U32)));

    public static MessageDefinition SensorEntered { get; } = MessageDefinition.Define(
        "icicle.SensorEntered",
        ComponentSchema.Create(
            ("a", FieldSchema.EntityRef),
            ("b", FieldSchema.EntityRef),
            ("sensor", FieldSchema.EntityRef),
            ("other", FieldSchema.EntityRef),
            ("point", FieldSchema.Vec3f),
            ("normal", FieldSchema.Vec3f),
            ("flags", FieldSchema.U32)));

    public static MessageDefinition SensorExited { get; } = MessageDefinition.Define(
        "icicle.SensorExited",
        ComponentSchema.Create(
            ("a", FieldSchema.EntityRef),
            ("b", FieldSchema.EntityRef),
            ("sensor", FieldSchema.EntityRef),
            ("other", FieldSchema.EntityRef),
            ("flags", FieldSchema.U32)));
}
