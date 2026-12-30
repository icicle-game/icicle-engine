using System.Runtime.InteropServices;

namespace Icicle.Physics.Jolt;

/// <summary>ABI version and sentinel constants matching <c>IcicleJolt.h</c>.</summary>
public static class JoltAbi
{
    public const uint AbiVersion = 5u;
    public const uint InvalidHandle = 0xFFFF_FFFFu;
    public const uint AllLayers = 0xFFFF_FFFFu;
    /// <summary>The kind after those of <see cref="PhysicsJointKind"/>, for <see cref="PhysicsWorld.CreateSwingTwistJoint"/>.</summary>
    public const uint SwingTwistJoint = 5u;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjDynamicProps
{
    public float GravityScale;
    public float LinearDamping;
    public float AngularDamping;
    public uint OverrideGravity;
    public float CustomGravityX;
    public float CustomGravityY;
    public float CustomGravityZ;
    public float ExtraAccelX;
    public float ExtraAccelY;
    public float ExtraAccelZ;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjBodyDesc
{
    public ulong EntityRaw;
    public uint Kind;
    public uint IsPlanar;
    public uint BodyFlags;
    public uint ColliderFlags;
    public uint LayerMembership;
    public uint LayerFilter;
    public uint ShapeKind;
    public float Mass;
    public float Friction;
    public float Restitution;
    public float Density;
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float RotationX;
    public float RotationY;
    public float RotationZ;
    public float RotationW;
    public float LinearVelocityX;
    public float LinearVelocityY;
    public float LinearVelocityZ;
    public float AngularVelocityX;
    public float AngularVelocityY;
    public float AngularVelocityZ;
    public float HalfExtentsX;
    public float HalfExtentsY;
    public float HalfExtentsZ;
    public float Radius;
    public float HalfHeight;
    public uint Pad0;
    public IjDynamicProps Dynamic;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjBodyState
{
    public ulong EntityRaw;
    public uint Handle;
    public uint IsPlanar;
    public uint Kind;
    public uint Sleeping;
    public float Mass;
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float RotationX;
    public float RotationY;
    public float RotationZ;
    public float RotationW;
    public float LinearVelocityX;
    public float LinearVelocityY;
    public float LinearVelocityZ;
    public float AngularVelocityX;
    public float AngularVelocityY;
    public float AngularVelocityZ;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjJointDesc
{
    public uint Kind;
    public uint Flags;
    public uint BodyAHandle;
    public uint BodyBHandle;
    public float AnchorAX;
    public float AnchorAY;
    public float AnchorAZ;
    public float AnchorBX;
    public float AnchorBY;
    public float AnchorBZ;
    public float AxisAX;
    public float AxisAY;
    public float AxisAZ;
    public float AxisBX;
    public float AxisBY;
    public float AxisBZ;
    public float MinLimit;
    public float MaxLimit;
    public float MotorTarget;
    public float MotorMaxForce;
    public float SpringFrequency;
    public float SpringDamping;
    // The rest only for a swing-twist joint.
    public float NormalAX;
    public float NormalAY;
    public float NormalAZ;
    public float NormalBX;
    public float NormalBY;
    public float NormalBZ;
    public float SwingBend;
    public float SwingSide;
    public float Friction;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjCharacterDesc
{
    public ulong EntityRaw;
    public uint IsPlanar;
    public uint LayerMembership;
    public uint LayerFilter;
    public float Radius;
    public float HalfHeight;
    public float MaxSlopeAngle;
    public float StepUpHeight;
    public float StickToFloorDistance;
    public float Mass;
    public float MaxStrength;
    public float GravityScale;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjCharacterInput
{
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float DesiredVelX;
    public float DesiredVelY;
    public float DesiredVelZ;
    public uint Flags;
    public float StepUpHeight;
    public float StickToFloorDistance;
    public float GravityScale;
    public float ExtraAccelX;
    public float ExtraAccelY;
    public float ExtraAccelZ;
    public float Drag;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjCharacterResult
{
    public ulong EntityRaw;
    public uint IsPlanar;
    public uint GroundState;
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float VelocityX;
    public float VelocityY;
    public float VelocityZ;
    public float GroundNormalX;
    public float GroundNormalY;
    public float GroundNormalZ;
    public float GroundVelocityX;
    public float GroundVelocityY;
    public float GroundVelocityZ;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjContactEvent
{
    public ulong ARaw;
    public ulong BRaw;
    public ulong SensorRaw;
    public ulong OtherRaw;
    public float PointX;
    public float PointY;
    public float PointZ;
    public float NormalX;
    public float NormalY;
    public float NormalZ;
    public uint Flags;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjContactEndEvent
{
    public ulong ARaw;
    public ulong BRaw;
    public ulong SensorRaw;
    public ulong OtherRaw;
    public uint Flags;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjWorldStats
{
    public ulong HeapBytes;
    public uint Bodies;
    public uint ActiveBodies;
    public uint Contacts;
    public uint DroppedEvents;
    public uint IsMultithread;
    public uint WorkerThreads;
    public uint Characters;
    public uint Joints;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjRayQuery
{
    public float OriginX;
    public float OriginY;
    public float OriginZ;
    public float DirectionX;
    public float DirectionY;
    public float DirectionZ;
    public float MaxDistance;
    public uint IsPlanar;
    public uint Mask;
    public uint NearestOnly;
    public uint ExcludeSensors;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjShapeCastQuery
{
    public uint ShapeKind;
    public uint IsPlanar;
    public uint Mask;
    public float HalfExtentsX;
    public float HalfExtentsY;
    public float HalfExtentsZ;
    public float Radius;
    public float HalfHeight;
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float RotationX;
    public float RotationY;
    public float RotationZ;
    public float RotationW;
    public float DirectionX;
    public float DirectionY;
    public float DirectionZ;
    public float MaxDistance;
    public uint ExcludeSensors;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjOverlapShapeQuery
{
    public uint ShapeKind;
    public uint IsPlanar;
    public uint Mask;
    public float HalfExtentsX;
    public float HalfExtentsY;
    public float HalfExtentsZ;
    public float Radius;
    public float HalfHeight;
    public float PositionX;
    public float PositionY;
    public float PositionZ;
    public float RotationX;
    public float RotationY;
    public float RotationZ;
    public float RotationW;
    public uint ExcludeSensors;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjQueryHit
{
    public ulong EntityRaw;
    public float Distance;
    public float PointX;
    public float PointY;
    public float PointZ;
    public float NormalX;
    public float NormalY;
    public float NormalZ;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjShapeDesc
{
    public uint Kind;
    public float HalfExtentsX;
    public float HalfExtentsY;
    public float HalfExtentsZ;
    public float Radius;
    public float HalfHeight;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjRaycastRequest
{
    public float OriginX;
    public float OriginY;
    public float OriginZ;
    public float DirX;
    public float DirY;
    public float DirZ;
    public float MaxDistance;
    public uint LayerMask;
    public byte IncludeSensors;
    public byte IsPlanar;
    public byte Pad0;
    public byte Pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjShapeCastRequest
{
    public IjShapeDesc Shape;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public float DirX;
    public float DirY;
    public float DirZ;
    public float MaxDistance;
    public uint LayerMask;
    public byte IncludeSensors;
    public byte IsPlanar;
    public byte Pad0;
    public byte Pad1;
}

[StructLayout(LayoutKind.Sequential)]
public struct IjOverlapShapeRequest
{
    public IjShapeDesc Shape;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
    public uint LayerMask;
    public byte IncludeSensors;
    public byte IsPlanar;
    public byte Pad0;
    public byte Pad1;
}
