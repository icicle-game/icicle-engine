using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>A moving body's poses after the latest two physics steps; zero rotation means none recorded yet.</summary>
[IcicleComponent("icicle.StepPoses", Derived = true)]
public partial struct StepPoses
{
    public Vector3 PreviousTranslation;
    public Quaternion PreviousRotation;
    public Vector3 Translation;
    public Quaternion Rotation;
}

/// <summary>Stable handle assigned by the physics backend; <see cref="PhysicsConstants.NoBodyHandle"/> until built.</summary>
[IcicleComponent("icicle.PhysicsHandle", Derived = true)]
public partial struct PhysicsHandle
{
    public uint Handle = PhysicsConstants.NoBodyHandle;
}

[IcicleComponent("icicle.Velocity")]
public partial struct Velocity
{
    public Vector3 Linear;
    public Vector3 Angular;
}

[IcicleComponent("icicle.RigidBody", Requires = [typeof(Velocity), typeof(PhysicsHandle), typeof(StepPoses)], Track = true)]
public partial struct RigidBody
{
    public RigidBodyKind Kind;

    [IcicleField(Min = 0)]
    public float Mass;

    [IcicleField(Min = 0)]
    public float LinearDamping = 0.05f;

    [IcicleField(Min = 0)]
    public float AngularDamping = 0.05f;

    public float GravityScale = 1f;
    public RigidBodyFlags Flags = RigidBodyFlags.CanSleep;
}

[IcicleComponent("icicle.Collider", Track = true)]
public partial struct Collider
{
    public ColliderShapeKind Shape;

    [IcicleField(Min = 0)]
    public Vector3 HalfExtents = new(0.5f, 0.5f, 0.5f);

    [IcicleField(Min = 0)]
    public float Radius = 0.5f;

    [IcicleField(Min = 0)]
    public float HalfHeight = 0.5f;

    [IcicleField(Min = 0, Slider = [0, 1])]
    public float Friction = 0.2f;

    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Restitution;

    [IcicleField(Min = 0)]
    public float Density = 1000f;

    public uint Layers = 1u;
    public uint Mask = PhysicsConstants.AllLayers;
    public ColliderFlags Flags;
}

[IcicleComponent("icicle.ExternalForce")]
public partial struct ExternalForce
{
    public Vector3 Force;
    public Vector3 Torque;
}

[IcicleComponent("icicle.ExternalImpulse")]
public partial struct ExternalImpulse
{
    public Vector3 Linear;
    public Vector3 Angular;
}

[IcicleComponent("icicle.Velocity2D")]
public partial struct Velocity2D
{
    public Vector2 Linear;
    public float Angular;
}

[IcicleComponent("icicle.RigidBody2D", Requires = [typeof(Velocity2D), typeof(PhysicsHandle), typeof(StepPoses)], Track = true)]
public partial struct RigidBody2D
{
    public RigidBodyKind Kind;

    [IcicleField(Min = 0)]
    public float Mass;

    [IcicleField(Min = 0)]
    public float LinearDamping = 0.05f;

    [IcicleField(Min = 0)]
    public float AngularDamping = 0.05f;

    public float GravityScale = 1f;
    public RigidBodyFlags Flags = RigidBodyFlags.CanSleep;
}

/// <summary>The corners of a polygon <see cref="Collider2D"/>, of which <see cref="Collider2D.VertexCount"/> are used.</summary>
[InlineArray(PhysicsConstants.MaxPolygon2DVertices)]
public struct PolygonVertices
{
    private Vector2 _first;
}

[IcicleComponent("icicle.Collider2D", Track = true)]
public partial struct Collider2D
{
    public ColliderShape2DKind Shape;

    [IcicleField(Min = 0)]
    public Vector2 HalfExtents = new(0.5f, 0.5f);

    [IcicleField(Min = 0)]
    public float Radius = 0.5f;

    [IcicleField(Min = 0)]
    public float HalfHeight = 0.5f;

    public PolygonVertices Vertices;
    public uint VertexCount;

    [IcicleField(Min = 0, Slider = [0, 1])]
    public float Friction = 0.2f;

    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Restitution;

    [IcicleField(Min = 0)]
    public float Density = 1000f;

    public uint Layers = 1u;
    public uint Mask = PhysicsConstants.AllLayers;
    public ColliderFlags Flags;
}

[IcicleComponent("icicle.ExternalForce2D")]
public partial struct ExternalForce2D
{
    public Vector2 Force;
    public float Torque;
}

[IcicleComponent("icicle.ExternalImpulse2D")]
public partial struct ExternalImpulse2D
{
    public Vector2 Linear;
    public float Angular;
}

[IcicleComponent("icicle.CharacterMove")]
public partial struct CharacterMove
{
    public Vector3 Velocity;
    public CharacterMoveFlags Flags;
}

[IcicleComponent("icicle.CharacterState", Derived = true)]
public partial struct CharacterState
{
    public CharacterGroundState GroundState;
    public Vector3 GroundNormal;
    public Vector3 GroundVelocity;
    public Vector3 Velocity;
}

[IcicleComponent("icicle.CharacterController", Requires = [typeof(CharacterMove), typeof(CharacterState), typeof(StepPoses)], Track = true)]
public partial struct CharacterController
{
    [IcicleField(Min = 0.01)]
    public float Radius = 0.35f;

    [IcicleField(Min = 0.01)]
    public float HalfHeight = 0.55f;

    [IcicleField(Min = 0, Max = 1.56)]
    public float MaxSlopeAngle = 0.7853982f;

    [IcicleField(Min = 0)]
    public float StepUpHeight = 0.4f;

    [IcicleField(Min = 0)]
    public float StickToFloorDistance = 0.5f;

    [IcicleField(Min = 0)]
    public float Mass = 70f;

    [IcicleField(Min = 0)]
    public float MaxStrength = 100f;

    public float GravityScale = 1f;
    public uint Layers = 1u;
    public uint Mask = PhysicsConstants.AllLayers;
}

[IcicleComponent("icicle.CharacterMove2D")]
public partial struct CharacterMove2D
{
    public Vector2 Velocity;
    public CharacterMoveFlags Flags;
}

[IcicleComponent("icicle.CharacterState2D", Derived = true)]
public partial struct CharacterState2D
{
    public CharacterGroundState GroundState;
    public Vector2 GroundNormal;
    public Vector2 GroundVelocity;
    public Vector2 Velocity;
}

[IcicleComponent("icicle.CharacterController2D", Requires = [typeof(CharacterMove2D), typeof(CharacterState2D), typeof(StepPoses)], Track = true)]
public partial struct CharacterController2D
{
    [IcicleField(Min = 0.01)]
    public float Radius = 0.35f;

    [IcicleField(Min = 0.01)]
    public float HalfHeight = 0.55f;

    [IcicleField(Min = 0, Max = 1.56)]
    public float MaxSlopeAngle = 0.7853982f;

    [IcicleField(Min = 0)]
    public float StepUpHeight = 0.4f;

    [IcicleField(Min = 0)]
    public float StickToFloorDistance = 0.5f;

    [IcicleField(Min = 0)]
    public float Mass = 70f;

    [IcicleField(Min = 0)]
    public float MaxStrength = 100f;

    public float GravityScale = 1f;
    public uint Layers = 1u;
    public uint Mask = PhysicsConstants.AllLayers;
}

[IcicleComponent("icicle.PhysicsJoint", Track = true)]
public partial struct PhysicsJoint
{
    public PhysicsJointKind Kind;
    public Entity BodyA;
    public Entity BodyB;
    public Vector3 AnchorA;
    public Vector3 AnchorB;
    public Vector3 AxisA = new(0f, 1f, 0f);
    public Vector3 AxisB = new(0f, 1f, 0f);
    public float MinLimit = 1f;
    public float MaxLimit = -1f;
    public float MotorTarget;

    [IcicleField(Min = 0)]
    public float MotorMaxForce;

    [IcicleField(Min = 0)]
    public float SpringFrequency;

    [IcicleField(Min = 0)]
    public float SpringDamping;

    public PhysicsJointFlags Flags;
}

/// <summary>Spatial region modifying gravity, drag, buoyancy, and acceleration without rebuilding bodies.</summary>
[IcicleComponent("icicle.PhysicsVolume", Requires = [typeof(Volume)])]
public partial struct PhysicsVolume
{
    public Vector3 Gravity = new(0f, -9.81f, 0f);
    public float GravityScale = 1f;

    [IcicleField(Min = 0)]
    public float LinearDrag;

    [IcicleField(Min = 0)]
    public float AngularDrag;

    public Vector3 Force;

    [IcicleField(Min = 0)]
    public float Buoyancy;

    public PhysicsVolumeFlags Flags = PhysicsVolumeFlags.AffectCharacters;
    public uint FilterMask = PhysicsConstants.AllLayers;
}

/// <summary>Invisible static barrier whose <c>RigidBody</c> and <c>Collider</c> track its <c>Volume</c>.</summary>
[IcicleComponent("icicle.BlockingVolume", Requires = [typeof(Volume), typeof(RigidBody), typeof(Collider)])]
public partial struct BlockingVolume;

/// <summary>Restricts NavMesh triangle collection to static geometry inside enabled bounds volumes.</summary>
[IcicleComponent("icicle.NavBoundsVolume", Requires = [typeof(Volume)])]
public partial struct NavBoundsVolume;

public enum NavModifierMode
{
    Exclude,
    Include,
}

/// <summary>Excludes (or re-includes at higher priority) static triangles during NavMesh baking.</summary>
[IcicleComponent("icicle.NavModifierVolume", Requires = [typeof(Volume)])]
public partial struct NavModifierVolume
{
    public NavModifierMode Mode;
}

/// <summary>ECS Component definitions registered by <see cref="PhysicsPlugin"/> and <see cref="Nav.NavPlugin"/>.</summary>
public static class PhysicsComponents
{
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

    // The points are the whole value, so failures name them by the empty path.
    private static Vector3[] LoadVector3Array(JsonNode? node) =>
        node is null ? [] : Array.ConvertAll(new JsonFields(new JsonObject { [""] = node.DeepClone() }).FloatRows("", 3), static point => new Vector3(point));

    public static ComponentDefinition<StepPoses> StepPoses => global::Icicle.Physics.StepPoses.Definition;

    public static ComponentDefinition<PhysicsHandle> PhysicsHandle => global::Icicle.Physics.PhysicsHandle.Definition;

    public static ComponentDefinition<Velocity> Velocity => global::Icicle.Physics.Velocity.Definition;

    public static ComponentDefinition<RigidBody> RigidBody => global::Icicle.Physics.RigidBody.Definition;

    public static ComponentDefinition<Collider> Collider => global::Icicle.Physics.Collider.Definition;

    /// <summary>Vertex cloud attached alongside <c>icicle.Collider</c> when <c>shape == "convexHull"</c>.</summary>
    public static ComponentDefinition ConvexHull { get; } = ComponentDefinition.DefineObject<Vector3[]>(
        "icicle.ConvexHull",
        track: true,
        serializer: new ValueSerializer<Vector3[]>(SaveVector3Array, LoadVector3Array));

    public static ComponentDefinition<ExternalForce> ExternalForce => global::Icicle.Physics.ExternalForce.Definition;

    public static ComponentDefinition<ExternalImpulse> ExternalImpulse => global::Icicle.Physics.ExternalImpulse.Definition;

    public static ComponentDefinition<Velocity2D> Velocity2D => global::Icicle.Physics.Velocity2D.Definition;

    public static ComponentDefinition<RigidBody2D> RigidBody2D => global::Icicle.Physics.RigidBody2D.Definition;

    public static ComponentDefinition<Collider2D> Collider2D => global::Icicle.Physics.Collider2D.Definition;

    public static ComponentDefinition<ExternalForce2D> ExternalForce2D => global::Icicle.Physics.ExternalForce2D.Definition;

    public static ComponentDefinition<ExternalImpulse2D> ExternalImpulse2D => global::Icicle.Physics.ExternalImpulse2D.Definition;

    public static ComponentDefinition<CharacterMove> CharacterMove => global::Icicle.Physics.CharacterMove.Definition;

    public static ComponentDefinition<CharacterState> CharacterState => global::Icicle.Physics.CharacterState.Definition;

    public static ComponentDefinition<CharacterController> CharacterController => global::Icicle.Physics.CharacterController.Definition;

    public static ComponentDefinition<CharacterMove2D> CharacterMove2D => global::Icicle.Physics.CharacterMove2D.Definition;

    public static ComponentDefinition<CharacterState2D> CharacterState2D => global::Icicle.Physics.CharacterState2D.Definition;

    public static ComponentDefinition<CharacterController2D> CharacterController2D => global::Icicle.Physics.CharacterController2D.Definition;

    public static ComponentDefinition<PhysicsJoint> PhysicsJoint => global::Icicle.Physics.PhysicsJoint.Definition;

    public static ComponentDefinition<PhysicsVolume> PhysicsVolume => global::Icicle.Physics.PhysicsVolume.Definition;

    public static ComponentDefinition<BlockingVolume> BlockingVolume => global::Icicle.Physics.BlockingVolume.Definition;

    public static ComponentDefinition<NavBoundsVolume> NavBoundsVolume => global::Icicle.Physics.NavBoundsVolume.Definition;

    public static ComponentDefinition<NavModifierVolume> NavModifierVolume => global::Icicle.Physics.NavModifierVolume.Definition;

    /// <summary>Raycast-driven ground-planting IK driver writing <see cref="AnimationComponents.TwoBoneIk"/>.</summary>
    public static ComponentDefinition<FootIk> FootIk => global::Icicle.Physics.FootIk.Definition;
}

[IcicleResource("icicle.Gravity")]
public partial struct Gravity
{
    public Vector3 Value = new(0f, -9.81f, 0f);
}

/// <summary>ECS Resource definitions registered by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsResources
{
    public static ResourceDefinition<Gravity> Gravity => global::Icicle.Physics.Gravity.Definition;

    internal static ConsoleOverrides ConsoleGravity { get; } = new(Gravity, static _ => "physics.gravity");

    /// <summary>How many collision steps each FixedUpdate takes.</summary>
    public static ResourceDefinition<uint> PhysicsSettings { get; } = ResourceDefinition.Define<uint>(
        "icicle.PhysicsSettings",
        ComponentSchema.Create(("collisionSteps", FieldSchema.U32.Default(1u))));

    public static ResourceDefinition Backend { get; } =
        ResourceDefinition.DefineObject<IPhysicsBackend>("icicle.PhysicsBackend", state: false);

    public static ResourceDefinition World { get; } =
        ResourceDefinition.DefineObject<PhysicsWorld>("icicle.PhysicsWorld", state: false);

    public static ResourceDefinition<PhysicsQueries> Queries { get; } =
        ResourceDefinition.DefineObject<PhysicsQueries>(
            "icicle.PhysicsQueries",
            state: false,
            threadSafe: !OperatingSystem.IsBrowser());

    internal static ResourceDefinition SyncState { get; } =
        ResourceDefinition.DefineObject<PhysicsSyncState>("icicle.physics.SyncState", state: false);
}

[IcicleMessage("icicle.CollisionStarted")]
public partial struct CollisionStarted
{
    public Entity A;
    public Entity B;
    public Vector3 Point;
    public Vector3 Normal;
    public uint Flags;
}

[IcicleMessage("icicle.CollisionEnded")]
public partial struct CollisionEnded
{
    public Entity A;
    public Entity B;
    public uint Flags;
}

[IcicleMessage("icicle.SensorEntered")]
public partial struct SensorEntered
{
    public Entity A;
    public Entity B;
    public Entity Sensor;
    public Entity Other;
    public Vector3 Point;
    public Vector3 Normal;
    public uint Flags;
}

[IcicleMessage("icicle.SensorExited")]
public partial struct SensorExited
{
    public Entity A;
    public Entity B;
    public Entity Sensor;
    public Entity Other;
    public uint Flags;
}

/// <summary>Deterministic buffered contact and sensor transition Messages emitted by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsMessages
{
    public static MessageDefinition<CollisionStarted> CollisionStarted => global::Icicle.Physics.CollisionStarted.Definition;

    public static MessageDefinition<CollisionEnded> CollisionEnded => global::Icicle.Physics.CollisionEnded.Definition;

    public static MessageDefinition<SensorEntered> SensorEntered => global::Icicle.Physics.SensorEntered.Definition;

    public static MessageDefinition<SensorExited> SensorExited => global::Icicle.Physics.SensorExited.Definition;
}
