using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>A moving body's poses after the latest two physics steps; zero rotation means none recorded yet. Physics writes them to draw the body smoothly between steps, and a Game only reads them.</summary>
[IcicleComponent("icicle.StepPoses", Derived = true)]
public partial struct StepPoses
{
    /// <summary>Position after the physics step before the latest one.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 PreviousTranslation;
    /// <summary>Rotation after the physics step before the latest one.</summary>
    public Quaternion PreviousRotation;
    /// <summary>Position after the latest physics step.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Translation;
    /// <summary>Rotation after the latest physics step.</summary>
    public Quaternion Rotation;
}

/// <summary>Stable handle assigned by the physics backend; <see cref="PhysicsConstants.NoBodyHandle"/> until built.</summary>
[IcicleComponent("icicle.PhysicsHandle", Derived = true)]
public partial struct PhysicsHandle
{
    /// <summary>Number of the body in the physics backend, which physics writes and a Game only reads; 4294967295 while the Entity has no body.</summary>
    public uint Handle = PhysicsConstants.NoBodyHandle;
}

/// <summary>How fast a body moves and turns. Physics writes it after every physics step; what a Game writes changes the speed of a dynamic body, but not of a static or kinematic one.</summary>
[IcicleComponent("icicle.Velocity", Icon = "translate")]
public partial struct Velocity
{
    /// <summary>Speed along the axes of the world.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector3 Linear;
    /// <summary>How fast it turns around the axes of the world.</summary>
    [IcicleField(Unit = "rad/s")]
    public Vector3 Angular;
}

/// <summary>Makes an Entity with a <see cref="Collider"/> take part in 3D physics. Only a root Entity gets a body: a child is left out with a warning.</summary>
[IcicleComponent("icicle.RigidBody", Icon = "rigid-body", Requires = [typeof(Velocity), typeof(PhysicsHandle), typeof(StepPoses)], Track = true)]
public partial struct RigidBody
{
    /// <summary>What moves the body: <see cref="RigidBodyKind.Static"/> nothing, <see cref="RigidBodyKind.Dynamic"/> physics, <see cref="RigidBodyKind.Kinematic"/> the Game by writing its Transform, which pushes dynamic bodies aside.</summary>
    public RigidBodyKind Kind;

    /// <summary>Kilograms of a dynamic body. 0 takes them from the size and the <see cref="Collider.Density"/> of its Collider.</summary>
    [IcicleField(Min = 0)]
    public float Mass;

    /// <summary>How quickly a dynamic body slows down by itself, per second: 0 not at all, 1 to about a third of its speed in a second.</summary>
    [IcicleField(Min = 0)]
    public float LinearDamping = 0.05f;

    /// <summary>How quickly a dynamic body stops turning by itself, per second: 0 not at all, 1 to about a third of its spin in a second.</summary>
    [IcicleField(Min = 0)]
    public float AngularDamping = 0.05f;

    /// <summary>How strongly <see cref="Gravity"/> pulls a dynamic body: 0 lets it float, a negative value makes it rise.</summary>
    public float GravityScale = 1f;
    /// <summary><see cref="RigidBodyFlags.CanSleep"/> lets the body sleep once it rests, which saves time; <see cref="RigidBodyFlags.Ccd"/> sweeps a fast dynamic body along its way so that it does not pass through thin Colliders.</summary>
    public RigidBodyFlags Flags = RigidBodyFlags.CanSleep;
}

/// <summary>Shape and surface of a <see cref="RigidBody"/>, without which it does nothing. Its size follows the scale of the Transform.</summary>
[IcicleComponent("icicle.Collider", Icon = "collider", Track = true)]
public partial struct Collider
{
    /// <summary>The shape around the Entity, with capsules and cylinders along Y. <see cref="ColliderShapeKind.ConvexHull"/> wraps the points of an <c>icicle.ConvexHull</c> Component, <see cref="ColliderShapeKind.HeightField"/> is the ground of a Terrain.</summary>
    public ColliderShapeKind Shape;

    /// <summary>Half the size of a box along each of its axes.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public Vector3 HalfExtents = new(0.5f, 0.5f, 0.5f);

    /// <summary>Radius of a sphere, capsule or cylinder.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Radius = 0.5f;

    /// <summary>Half the height of a cylinder, or of the straight part of a capsule without its round ends.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float HalfHeight = 0.5f;

    /// <summary>Grip of the surface: 0 slides, 1 holds well. A contact takes the square root of the product of the values of both Colliders.</summary>
    [IcicleField(Min = 0, Slider = [0, 1])]
    public float Friction = 0.2f;

    /// <summary>Share of its speed that a hit gives back: 0 does not bounce, 1 bounces back in full. A contact takes the larger value of both Colliders.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Restitution;

    /// <summary>Kilograms per cubic meter, used when the <see cref="RigidBody.Mass"/> is 0. 0 counts as 1000, the density of water.</summary>
    [IcicleField(Min = 0)]
    public float Density = 1000f;

    /// <summary>Bits of the groups this Collider belongs to, which the masks of other Colliders, of queries and of a <see cref="PhysicsVolume"/> are compared with.</summary>
    public uint Layers = 1u;
    /// <summary>Bits of the groups it collides with. Two Colliders meet only when the mask of each shares a bit with the <see cref="Layers"/> of the other.</summary>
    public uint Mask = PhysicsConstants.AllLayers;
    /// <summary><see cref="ColliderFlags.Sensor"/> makes it stop nothing and send <see cref="SensorEntered"/>; <see cref="ColliderFlags.Events"/> makes it send <see cref="CollisionStarted"/> when it touches something. Character controllers set off neither.</summary>
    public ColliderFlags Flags;
}

/// <summary>Pushes a dynamic body in every physics step for as long as the values stay.</summary>
[IcicleComponent("icicle.ExternalForce", Icon = "force-field")]
public partial struct ExternalForce
{
    /// <summary>Newtons along the axes of the world, at the center of mass.</summary>
    public Vector3 Force;
    /// <summary>Newton meters around the axes of the world.</summary>
    public Vector3 Torque;
}

/// <summary>Pushes a dynamic body once: the next physics step applies the values and sets them to 0.</summary>
[IcicleComponent("icicle.ExternalImpulse", Icon = "force-field")]
public partial struct ExternalImpulse
{
    /// <summary>Newton seconds along the axes of the world, at the center of mass; the velocity changes by this divided by the mass.</summary>
    public Vector3 Linear;
    /// <summary>Newton meter seconds around the axes of the world, which change how fast the body turns.</summary>
    public Vector3 Angular;
}

/// <summary>How fast a 2D body moves and turns. Physics writes it after every physics step; what a Game writes changes the speed of a dynamic body, but not of a static or kinematic one.</summary>
[IcicleComponent("icicle.Velocity2D", Icon = "translate")]
public partial struct Velocity2D
{
    /// <summary>Speed along the X and Y of the world.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 Linear;
    /// <summary>How fast it turns, counterclockwise when positive.</summary>
    [IcicleField(Unit = "rad/s")]
    public float Angular;
}

/// <summary>Makes an Entity with a <see cref="Collider2D"/> take part in 2D physics, in the XY plane and apart from all 3D bodies. Only a root Entity gets a body: a child is left out with a warning.</summary>
[IcicleComponent("icicle.RigidBody2D", Icon = "rigid-body", Requires = [typeof(Velocity2D), typeof(PhysicsHandle), typeof(StepPoses)], Track = true)]
public partial struct RigidBody2D
{
    /// <summary>What moves the body: <see cref="RigidBodyKind.Static"/> nothing, <see cref="RigidBodyKind.Dynamic"/> physics, <see cref="RigidBodyKind.Kinematic"/> the Game by writing its Transform, which pushes dynamic bodies aside.</summary>
    public RigidBodyKind Kind;

    /// <summary>Kilograms of a dynamic body. 0 takes them from the size and the <see cref="Collider2D.Density"/> of its Collider2D.</summary>
    [IcicleField(Min = 0)]
    public float Mass;

    /// <summary>How quickly a dynamic body slows down by itself, per second: 0 not at all, 1 to about a third of its speed in a second.</summary>
    [IcicleField(Min = 0)]
    public float LinearDamping = 0.05f;

    /// <summary>How quickly a dynamic body stops turning by itself, per second: 0 not at all, 1 to about a third of its spin in a second.</summary>
    [IcicleField(Min = 0)]
    public float AngularDamping = 0.05f;

    /// <summary>How strongly <see cref="Gravity"/> pulls a dynamic body: 0 lets it float, a negative value makes it rise.</summary>
    public float GravityScale = 1f;
    /// <summary><see cref="RigidBodyFlags.CanSleep"/> lets the body sleep once it rests, which saves time; <see cref="RigidBodyFlags.Ccd"/> sweeps a fast dynamic body along its way so that it does not pass through thin Colliders.</summary>
    public RigidBodyFlags Flags = RigidBodyFlags.CanSleep;
}

/// <summary>The corners of a polygon <see cref="Collider2D"/>, of which <see cref="Collider2D.VertexCount"/> are used.</summary>
[InlineArray(PhysicsConstants.MaxPolygon2DVertices)]
public struct PolygonVertices
{
    private Vector2 _first;
}

/// <summary>Shape and surface of a <see cref="RigidBody2D"/>, without which it does nothing. Its size follows the X and Y of the scale of the Transform.</summary>
[IcicleComponent("icicle.Collider2D", Icon = "collider", Track = true)]
public partial struct Collider2D
{
    /// <summary>The shape around the Entity, with a capsule along Y. <see cref="ColliderShape2DKind.Polygon"/> takes its corners from <see cref="Vertices"/>.</summary>
    public ColliderShape2DKind Shape;

    /// <summary>Half the width and half the height of a box.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public Vector2 HalfExtents = new(0.5f, 0.5f);

    /// <summary>Radius of a circle or capsule.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Radius = 0.5f;

    /// <summary>Half the height of the straight part of a capsule without its round ends.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float HalfHeight = 0.5f;

    /// <summary>Corners of a polygon as seen from the Entity, in any order. Dents are filled: the shape is the convex outline around them.</summary>
    [IcicleField(Unit = "m")]
    public PolygonVertices Vertices;
    /// <summary>How many of the <see cref="Vertices"/> count, from 3 to 8; with fewer than 3 a polygon gets no body.</summary>
    public uint VertexCount;

    /// <summary>Grip of the surface: 0 slides, 1 holds well. A contact takes the square root of the product of the values of both Colliders.</summary>
    [IcicleField(Min = 0, Slider = [0, 1])]
    public float Friction = 0.2f;

    /// <summary>Share of its speed that a hit gives back: 0 does not bounce, 1 bounces back in full. A contact takes the larger value of both Colliders.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Restitution;

    /// <summary>Kilograms per cubic meter of a shape that counts as 1 m deep, used when the <see cref="RigidBody2D.Mass"/> is 0. 0 counts as 1000.</summary>
    [IcicleField(Min = 0)]
    public float Density = 1000f;

    /// <summary>Bits of the groups this Collider belongs to, which the masks of other Colliders, of queries and of a <see cref="PhysicsVolume"/> are compared with.</summary>
    public uint Layers = 1u;
    /// <summary>Bits of the groups it collides with. Two Colliders meet only when the mask of each shares a bit with the <see cref="Layers"/> of the other.</summary>
    public uint Mask = PhysicsConstants.AllLayers;
    /// <summary><see cref="ColliderFlags.Sensor"/> makes it stop nothing and send <see cref="SensorEntered"/>; <see cref="ColliderFlags.Events"/> makes it send <see cref="CollisionStarted"/> when it touches something. Character controllers set off neither.</summary>
    public ColliderFlags Flags;
}

/// <summary>Pushes a dynamic 2D body in every physics step for as long as the values stay.</summary>
[IcicleComponent("icicle.ExternalForce2D", Icon = "force-field")]
public partial struct ExternalForce2D
{
    /// <summary>Newtons along the X and Y of the world, at the center of mass.</summary>
    public Vector2 Force;
    /// <summary>Newton meters, counterclockwise when positive.</summary>
    public float Torque;
}

/// <summary>Pushes a dynamic 2D body once: the next physics step applies the values and sets them to 0.</summary>
[IcicleComponent("icicle.ExternalImpulse2D", Icon = "force-field")]
public partial struct ExternalImpulse2D
{
    /// <summary>Newton seconds along the X and Y of the world, at the center of mass; the velocity changes by this divided by the mass.</summary>
    public Vector2 Linear;
    /// <summary>Newton meter seconds that change how fast the body turns, counterclockwise when positive.</summary>
    public float Angular;
}

/// <summary>What the Game wants a <see cref="CharacterController"/> to do in the next physics step.</summary>
[IcicleComponent("icicle.CharacterMove", Icon = "translate")]
public partial struct CharacterMove
{
    /// <summary>Wanted velocity, which stays until the Game changes it. X and Z add to the velocity of the ground it stands on; Y counts only together with the jump flag.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector3 Velocity;
    /// <summary><see cref="CharacterMoveFlags.Jump"/> goes up with the Y of <see cref="Velocity"/>, also in the air; <see cref="CharacterMoveFlags.Teleport"/> puts the character where its Transform is and stops its fall. The next physics step switches both off.</summary>
    public CharacterMoveFlags Flags;
}

/// <summary>What became of a <see cref="CharacterController"/> in the latest physics step. Physics writes it, and a Game only reads it.</summary>
[IcicleComponent("icicle.CharacterState", Derived = true)]
public partial struct CharacterState
{
    /// <summary>What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it.</summary>
    public CharacterGroundState GroundState;
    /// <summary>Direction away from the ground it touches, of length 1; zero in the air.</summary>
    public Vector3 GroundNormal;
    /// <summary>Velocity of the ground under it, such as that of a moving platform; zero in the air.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector3 GroundVelocity;
    /// <summary>Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector3 Velocity;
}

/// <summary>A capsule that walks, climbs steps and pushes bodies as <see cref="CharacterMove"/> says, without a <see cref="RigidBody"/>. Only a root Entity gets a character: a child is left out with a warning.</summary>
[IcicleComponent("icicle.CharacterController", Icon = "avatar", Requires = [typeof(CharacterMove), typeof(CharacterState), typeof(StepPoses)], Track = true)]
public partial struct CharacterController
{
    /// <summary>Radius of the capsule. The scale of the Transform does not change it.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Radius = 0.35f;

    /// <summary>Half the height of the straight part of the capsule: the whole is twice HalfHeight plus Radius high, with the Entity at its center.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float HalfHeight = 0.55f;

    /// <summary>Steepest ground it can walk on; level ground is 0.</summary>
    [IcicleField(Min = 0, Max = 1.56, Unit = "rad")]
    public float MaxSlopeAngle = 0.7853982f;

    /// <summary>Highest step that it climbs without a jump; 0 climbs none.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float StepUpHeight = 0.4f;

    /// <summary>How far the ground may drop away under a walking character, as on stairs, before it falls instead of following; 0 follows no drop.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float StickToFloorDistance = 0.5f;

    /// <summary>Kilograms with which it presses on the dynamic body it stands on. 0 counts as 70.</summary>
    [IcicleField(Min = 0)]
    public float Mass = 70f;

    /// <summary>Largest force in newtons with which it pushes dynamic bodies out of its way; 0 pushes none.</summary>
    [IcicleField(Min = 0)]
    public float MaxStrength = 100f;

    /// <summary>How strongly <see cref="Gravity"/> pulls it while it is in the air; 0 lets it float.</summary>
    public float GravityScale = 1f;
    /// <summary>Bits of the groups it belongs to; a Collider stops it only when the Mask of that Collider shares one of them.</summary>
    public uint Layers = 1u;
    /// <summary>Bits of the groups of Colliders that stop it. Sensors and other characters never do.</summary>
    public uint Mask = PhysicsConstants.AllLayers;
}

/// <summary>What the Game wants a <see cref="CharacterController2D"/> to do in the next physics step.</summary>
[IcicleComponent("icicle.CharacterMove2D", Icon = "translate")]
public partial struct CharacterMove2D
{
    /// <summary>Wanted velocity, which stays until the Game changes it. X adds to the velocity of the ground it stands on; Y counts only together with the jump flag.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 Velocity;
    /// <summary><see cref="CharacterMoveFlags.Jump"/> goes up with the Y of <see cref="Velocity"/>, also in the air; <see cref="CharacterMoveFlags.Teleport"/> puts the character where its Transform is and stops its fall. The next physics step switches both off.</summary>
    public CharacterMoveFlags Flags;
}

/// <summary>What became of a <see cref="CharacterController2D"/> in the latest physics step. Physics writes it, and a Game only reads it.</summary>
[IcicleComponent("icicle.CharacterState2D", Derived = true)]
public partial struct CharacterState2D
{
    /// <summary>What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it.</summary>
    public CharacterGroundState GroundState;
    /// <summary>Direction away from the ground it touches, of length 1; zero in the air.</summary>
    public Vector2 GroundNormal;
    /// <summary>Velocity of the ground under it, such as that of a moving platform; zero in the air.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 GroundVelocity;
    /// <summary>Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 Velocity;
}

/// <summary>A capsule that walks, climbs steps and pushes 2D bodies as <see cref="CharacterMove2D"/> says, without a <see cref="RigidBody2D"/>. Only a root Entity gets a character: a child is left out with a warning.</summary>
[IcicleComponent("icicle.CharacterController2D", Icon = "avatar", Requires = [typeof(CharacterMove2D), typeof(CharacterState2D), typeof(StepPoses)], Track = true)]
public partial struct CharacterController2D
{
    /// <summary>Radius of the capsule. The scale of the Transform does not change it.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Radius = 0.35f;

    /// <summary>Half the height of the straight part of the capsule: the whole is twice HalfHeight plus Radius high, with the Entity at its center.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float HalfHeight = 0.55f;

    /// <summary>Steepest ground it can walk on; level ground is 0.</summary>
    [IcicleField(Min = 0, Max = 1.56, Unit = "rad")]
    public float MaxSlopeAngle = 0.7853982f;

    /// <summary>Highest step that it climbs without a jump; 0 climbs none.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float StepUpHeight = 0.4f;

    /// <summary>How far the ground may drop away under a walking character, as on stairs, before it falls instead of following; 0 follows no drop.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float StickToFloorDistance = 0.5f;

    /// <summary>Kilograms with which it presses on the dynamic body it stands on. 0 counts as 70.</summary>
    [IcicleField(Min = 0)]
    public float Mass = 70f;

    /// <summary>Largest force in newtons with which it pushes dynamic bodies out of its way; 0 pushes none.</summary>
    [IcicleField(Min = 0)]
    public float MaxStrength = 100f;

    /// <summary>How strongly <see cref="Gravity"/> pulls it while it is in the air; 0 lets it float.</summary>
    public float GravityScale = 1f;
    /// <summary>Bits of the groups it belongs to; a Collider stops it only when the Mask of that Collider shares one of them.</summary>
    public uint Layers = 1u;
    /// <summary>Bits of the groups of Colliders that stop it. Sensors and other characters never do.</summary>
    public uint Mask = PhysicsConstants.AllLayers;
}

/// <summary>Ties two bodies together, or one body to a place in the world. Bodies that are joined do not collide with each other unless <see cref="Flags"/> lets them.</summary>
[IcicleComponent("icicle.PhysicsJoint", Icon = "joint", Track = true)]
public partial struct PhysicsJoint
{
    /// <summary>What the bodies may still do: <see cref="PhysicsJointKind.Fixed"/> nothing, <see cref="PhysicsJointKind.Point"/> turn freely, <see cref="PhysicsJointKind.Distance"/> all but change the distance of the anchors, <see cref="PhysicsJointKind.Hinge"/> turn around the axis, <see cref="PhysicsJointKind.Slider"/> move along the axis.</summary>
    public PhysicsJointKind Kind;
    /// <summary>The first body, which must be given unless <see cref="Flags"/> ties the joint to the world.</summary>
    public Entity BodyA;
    /// <summary>The second body, which must always be given.</summary>
    public Entity BodyB;
    /// <summary>Where the joint holds <see cref="BodyA"/>, in the space of that Entity, or a place in the world in meters when <see cref="Flags"/> ties the joint to it.</summary>
    public Vector3 AnchorA;
    /// <summary>Where the joint holds <see cref="BodyB"/>, in the space of that Entity.</summary>
    public Vector3 AnchorB;
    /// <summary>Axis of a hinge or slider as seen from <see cref="BodyA"/>, or from the world when <see cref="Flags"/> ties the joint to it.</summary>
    public Vector3 AxisA = new(0f, 1f, 0f);
    /// <summary>Axis of a hinge or slider as seen from <see cref="BodyB"/>; the joint turns the bodies until both axes point the same way.</summary>
    public Vector3 AxisB = new(0f, 1f, 0f);
    /// <summary>Lower limit, in meters for distance and slider and in radians for a hinge. Above <see cref="MaxLimit"/> there are no limits, and a distance joint keeps the distance it starts with.</summary>
    public float MinLimit = 1f;
    /// <summary>Upper limit, in the same unit. A slider is at 0 where its anchors meet, a hinge with equal axes where both bodies have the same rotation.</summary>
    public float MaxLimit = -1f;
    /// <summary>Speed that the motor of a hinge or slider aims for, in radians or meters per second. With the motor position flag it is an angle in radians or a position in meters.</summary>
    public float MotorTarget;

    /// <summary>Largest torque in newton meters of the motor of a hinge, or largest force in newtons of that of a slider; 0 turns the motor off.</summary>
    [IcicleField(Min = 0)]
    public float MotorMaxForce;

    /// <summary>Swings per second of the spring that softens the limits of a distance, hinge or slider joint; 0 makes them hard. It also drives a motor that aims for a position, for which 0 counts as 8.</summary>
    [IcicleField(Min = 0)]
    public float SpringFrequency;

    /// <summary>How soon the spring of <see cref="SpringFrequency"/> and a motor that aims for a position come to rest: 0 swings on, 1 stops without swinging back.</summary>
    [IcicleField(Min = 0)]
    public float SpringDamping = 1f;

    /// <summary><see cref="PhysicsJointFlags.MotorPosition"/> makes <see cref="MotorTarget"/> a position instead of a speed, <see cref="PhysicsJointFlags.FixedToWorld"/> ties <see cref="BodyB"/> to the world instead of to <see cref="BodyA"/>, and <see cref="PhysicsJointFlags.BodiesCollide"/> lets the two bodies collide with each other, which joined bodies otherwise do not.</summary>
    public PhysicsJointFlags Flags;
}

/// <summary>Spatial region modifying gravity, drag, buoyancy, and acceleration without rebuilding bodies.</summary>
[IcicleComponent("icicle.PhysicsVolume", Icon = "force-field", IconRank = 40, Requires = [typeof(Volume)])]
public partial struct PhysicsVolume
{
    /// <summary>What replaces gravity and the GravityScale of a dynamic body inside, when <see cref="Flags"/> has the bit 1. Characters do not feel it.</summary>
    [IcicleField(Unit = "m/s²")]
    public Vector3 Gravity = new(0f, -9.81f, 0f);
    /// <summary>Factor on the gravity of dynamic bodies inside, when <see cref="Flags"/> does not have the bit 1. Characters do not feel it.</summary>
    public float GravityScale = 1f;

    /// <summary>Added to the LinearDamping of dynamic bodies inside. On a character it slows the fall and what <see cref="Acceleration"/> adds, but not the walk.</summary>
    [IcicleField(Min = 0)]
    public float LinearDrag;

    /// <summary>Added to the AngularDamping of dynamic bodies inside.</summary>
    [IcicleField(Min = 0)]
    public float AngularDrag;

    /// <summary>Wind or current along the axes of the world. It speeds up a light and a heavy body alike.</summary>
    [IcicleField(Unit = "m/s²")]
    public Vector3 Acceleration;

    /// <summary>Lift in multiples of the gravity of the World, when <see cref="Flags"/> has the bit 2: 1 lets a body float in place, more makes it rise, whatever its density.</summary>
    [IcicleField(Min = 0)]
    public float Buoyancy;

    /// <summary><see cref="PhysicsVolumeFlags.OverrideGravity"/> replaces gravity by <see cref="Gravity"/>, <see cref="PhysicsVolumeFlags.Fluid"/> turns on <see cref="Buoyancy"/>, and <see cref="PhysicsVolumeFlags.AffectCharacters"/> acts on characters as well.</summary>
    public PhysicsVolumeFlags Flags = PhysicsVolumeFlags.AffectCharacters;
    /// <summary>Acts only on bodies and characters whose Layers share a bit with this. They count as inside by their position, not by their shape.</summary>
    public uint FilterMask = PhysicsConstants.AllLayers;
}

/// <summary>Invisible static barrier whose <c>RigidBody</c> and <c>Collider</c> track its <c>Volume</c>.</summary>
[IcicleComponent("icicle.BlockingVolume", Icon = "collider", IconRank = 40, Requires = [typeof(Volume), typeof(RigidBody), typeof(Collider)])]
public partial struct BlockingVolume;

/// <summary>Restricts NavMesh triangle collection to static geometry inside enabled bounds volumes.</summary>
[IcicleComponent("icicle.NavBoundsVolume", Icon = "grid", IconRank = 40, Requires = [typeof(Volume)])]
public partial struct NavBoundsVolume;

public enum NavModifierMode
{
    /// <summary>Takes the triangles whose center is inside out of the NavMesh.</summary>
    Exclude,
    /// <summary>Keeps the triangles whose center is inside, also when a Volume of lower priority excludes them.</summary>
    Include,
}

/// <summary>Excludes (or re-includes at higher priority) static triangles during NavMesh baking.</summary>
[IcicleComponent("icicle.NavModifierVolume", Icon = "grid", IconRank = 40, Requires = [typeof(Volume)])]
public partial struct NavModifierVolume
{
    /// <summary><see cref="NavModifierMode.Exclude"/> takes ground out of the NavMesh, <see cref="NavModifierMode.Include"/> puts back what a Volume of lower priority took out. Each triangle counts as a whole, by its center, so a small Volume can miss a large floor.</summary>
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

    /// <summary>The ground of a Collider of the shape <c>heightField</c>, from the System that has it.</summary>
    public static ComponentDefinition HeightField { get; } = ComponentDefinition.DefineObject<HeightField>("icicle.HeightField", derived: true, track: true);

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

/// <summary>The acceleration that pulls dynamic bodies and characters everywhere.</summary>
[IcicleResource("icicle.Gravity")]
public partial struct Gravity
{
    /// <summary>Acceleration along the axes of the world. Characters feel only the Y of it.</summary>
    [IcicleField(Unit = "m/s²")]
    public Vector3 Value = new(0f, -9.81f, 0f);
}

/// <summary>How exactly the physics is worked out.</summary>
[IcicleResource("icicle.PhysicsSettings")]
public partial struct PhysicsSettings
{
    /// <summary>In how many parts each FixedUpdate moves the bodies, at least 1. More of them keep fast bodies, piles and joints steadier and cost as much more time.</summary>
    public uint CollisionSteps = 1;
}

/// <summary>ECS Resource definitions registered by <see cref="PhysicsPlugin"/>.</summary>
public static class PhysicsResources
{
    public static ResourceDefinition<Gravity> Gravity => global::Icicle.Physics.Gravity.Definition;

    internal static ConsoleOverrides ConsoleGravity { get; } = new(Gravity, static _ => "physics.gravity");

    public static ResourceDefinition<PhysicsSettings> PhysicsSettings => global::Icicle.Physics.PhysicsSettings.Definition;

    public static ResourceDefinition Backend { get; } =
        ResourceDefinition.DefineObject<IPhysicsBackend>("icicle.PhysicsBackend", state: false);

    public static ResourceDefinition World { get; } =
        ResourceDefinition.DefineObject<PhysicsWorld>("icicle.PhysicsWorld", state: false);

    public static ResourceDefinition<PhysicsQueries> Queries { get; } =
        ResourceDefinition.DefineObject<PhysicsQueries>(
            "icicle.PhysicsQueries",
            state: false,
            threadSafe: !OperatingSystem.IsBrowser());

    internal static ResourceDefinition<PhysicsSyncState> SyncState { get; } =
        ResourceDefinition.DefineObject<PhysicsSyncState>("icicle.physics.SyncState", state: false);
}

/// <summary>Sent when two Colliders begin to touch, one of which is a sensor or has the events flag. Character controllers send none.</summary>
[IcicleMessage("icicle.CollisionStarted")]
public partial struct CollisionStarted
{
    /// <summary>The Entity with the lower id of the two.</summary>
    public Entity A;
    /// <summary>The other Entity.</summary>
    public Entity B;
    /// <summary>Where they touch, in the world.</summary>
    public Vector3 Point;
    /// <summary>Direction from A to B at that point, of length 1.</summary>
    public Vector3 Normal;
    /// <summary>The flags of both Colliders together: 1 when one is a sensor, 2 when one reports events, 3 for both.</summary>
    public uint Flags;
}

/// <summary>Sent when two Colliders that sent <see cref="CollisionStarted"/> stop touching, or when one of their bodies goes away.</summary>
[IcicleMessage("icicle.CollisionEnded")]
public partial struct CollisionEnded
{
    /// <summary>The Entity with the lower id of the two; it may no longer exist.</summary>
    public Entity A;
    /// <summary>The other Entity; it may no longer exist.</summary>
    public Entity B;
    /// <summary>The flags of both Colliders together: 1 when one is a sensor, 2 when one reports events, 3 for both.</summary>
    public uint Flags;
}

/// <summary>Sent when a body comes into a sensor, a <see cref="Collider"/> or <see cref="Collider2D"/> with the sensor flag. Character controllers set off none.</summary>
[IcicleMessage("icicle.SensorEntered")]
public partial struct SensorEntered
{
    /// <summary>The Entity with the lower id of the two.</summary>
    public Entity A;
    /// <summary>The Entity of the two that is not A.</summary>
    public Entity B;
    /// <summary>The Entity with the sensor; A when both are sensors.</summary>
    public Entity Sensor;
    /// <summary>The Entity that came into it.</summary>
    public Entity Other;
    /// <summary>Where they touch, in the world.</summary>
    public Vector3 Point;
    /// <summary>Direction from A to B at that point, of length 1.</summary>
    public Vector3 Normal;
    /// <summary>The flags of both Colliders together: 1 for the sensor, and 2 more when one also reports events.</summary>
    public uint Flags;
}

/// <summary>Sent when a body leaves a sensor, or when one of the two goes away.</summary>
[IcicleMessage("icicle.SensorExited")]
public partial struct SensorExited
{
    /// <summary>The Entity with the lower id of the two; it may no longer exist.</summary>
    public Entity A;
    /// <summary>The Entity of the two that is not A; it may no longer exist.</summary>
    public Entity B;
    /// <summary>The Entity with the sensor; A when both are sensors.</summary>
    public Entity Sensor;
    /// <summary>The Entity that left it.</summary>
    public Entity Other;
    /// <summary>The flags of both Colliders together: 1 for the sensor, and 2 more when one also reports events.</summary>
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
