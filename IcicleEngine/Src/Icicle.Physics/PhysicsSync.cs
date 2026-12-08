using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;

namespace Icicle.Physics;

internal readonly record struct BodyFingerprint(
    bool IsPlanar,
    RigidBodyKind Kind,
    float Mass,
    RigidBodyFlags BodyFlags,
    uint ShapeKind,
    float P0,
    float P1,
    float P2,
    float Friction,
    float Restitution,
    float Density,
    uint Layers,
    uint Mask,
    ColliderFlags ColliderFlags,
    ulong ExtraHash);

internal sealed class TrackedBody
{
    public uint Handle;
    public bool IsPlanar;
    public RigidBodyKind Kind;
    public BodyFingerprint Fingerprint;
    public BodyDynamicProperties LastDynamic;
    // Last [tx, ty, tz, qx, qy, qz, qw, vx, vy, vz, wx, wy, wz] synchronized with the backend.
    public readonly float[] Last = new float[13];
}

internal sealed class PhysicsSyncState
{
    public HashSet<Entity> TouchedBodies { get; } = [];
    public HashSet<Entity> TouchedJoints { get; } = [];
    public HashSet<Entity> TouchedCharacters { get; } = [];
    public Dictionary<Entity, TrackedBody> Bodies { get; } = [];
    public HashSet<Entity> Kinematics { get; } = [];
    public Dictionary<Entity, string> RefusedBodies { get; } = [];
    public Dictionary<Entity, string> RefusedCharacters { get; } = [];
    public HashSet<Entity> PendingJoints { get; } = [];
    public HashSet<Entity> Teleported { get; } = [];
    // Teleports the current step applied; Record restarts interpolation for them.
    public HashSet<Entity> StepTeleported { get; } = [];
    public Dictionary<Entity, BodyDynamicProperties> VolumeOverrides { get; } = [];
    public bool HadVolumeOverrides { get; set; }
    public Dictionary<Entity, (Vector3 Acceleration, float Drag)> CharacterVolumeForces { get; } = [];
    public List<PhysicsVolumes.ActivePhysicsVolume> ActiveVolumes { get; } = [];
    public List<Entity> OrderedKinematics { get; } = [];
    public bool OwnsWorld { get; set; }

    public List<BodyStateSnapshot> ActiveSnapshots { get; } = [];
    public List<CharacterStepResult> CharacterResults { get; } = [];
    public List<ContactEvent> StartedEvents { get; } = [];
    public List<ContactEndEvent> EndedEvents { get; } = [];
}

/// <summary>
/// ECS synchronization systems driving <see cref="IPhysicsWorld"/> during <c>FixedUpdate</c>
/// and non-destructive <c>GlobalTransform</c> interpolation during <c>PostUpdate</c>.
/// </summary>
public static class PhysicsStep
{
    public const string CollectSystemId = "icicle.physics.collect";
    public const string PrepareSystemId = "icicle.physics.prepare";
    public const string StepSystemId = "icicle.physics.step";
    public const string WritebackSystemId = "icicle.physics.writeback";
    public const string RecordSystemId = "icicle.physics.record";
    public const string InterpolateSystemId = "icicle.physics.interpolate";

    private static readonly int TfTransOff = CoreComponents.Transform.Schema.GetField("translation").WordOffset;
    private static readonly int TfRotOff = CoreComponents.Transform.Schema.GetField("rotation").WordOffset;
    private static readonly uint TfRotWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];
    private static readonly int TfScaleOff = CoreComponents.Transform.Schema.GetField("scale").WordOffset;
    private static readonly uint TfScaleXMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![0];
    private static readonly uint TfScaleYMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![1];
    private static readonly uint TfScaleZMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![2];
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;

    private static readonly int VelLinOff = PhysicsComponents.Velocity.Schema.GetField("linear").WordOffset;
    private static readonly int VelAngOff = PhysicsComponents.Velocity.Schema.GetField("angular").WordOffset;
    private static readonly int Vel2LinOff = PhysicsComponents.Velocity2D.Schema.GetField("linear").WordOffset;
    private static readonly int Vel2AngOff = PhysicsComponents.Velocity2D.Schema.GetField("angular").WordOffset;

    private static readonly int ForceOff = PhysicsComponents.ExternalForce.Schema.GetField("force").WordOffset;
    private static readonly int TorqueOff = PhysicsComponents.ExternalForce.Schema.GetField("torque").WordOffset;
    private static readonly int Force2Off = PhysicsComponents.ExternalForce2D.Schema.GetField("force").WordOffset;
    private static readonly int Torque2Off = PhysicsComponents.ExternalForce2D.Schema.GetField("torque").WordOffset;

    private static readonly int ImpLinOff = PhysicsComponents.ExternalImpulse.Schema.GetField("linear").WordOffset;
    private static readonly int ImpAngOff = PhysicsComponents.ExternalImpulse.Schema.GetField("angular").WordOffset;
    private static readonly int Imp2LinOff = PhysicsComponents.ExternalImpulse2D.Schema.GetField("linear").WordOffset;
    private static readonly int Imp2AngOff = PhysicsComponents.ExternalImpulse2D.Schema.GetField("angular").WordOffset;

    private static readonly int RbKindOff = PhysicsComponents.RigidBody.Schema.GetField("kind").WordOffset;
    private static readonly int RbLinDampOff = PhysicsComponents.RigidBody.Schema.GetField("linearDamping").WordOffset;
    private static readonly uint RbLinDampMask = PhysicsComponents.RigidBody.Schema.GetField("linearDamping").Field.Mask![0];
    private static readonly int RbAngDampOff = PhysicsComponents.RigidBody.Schema.GetField("angularDamping").WordOffset;
    private static readonly uint RbAngDampMask = PhysicsComponents.RigidBody.Schema.GetField("angularDamping").Field.Mask![0];
    private static readonly int RbGravScaleOff = PhysicsComponents.RigidBody.Schema.GetField("gravityScale").WordOffset;
    private static readonly uint RbGravScaleMask = PhysicsComponents.RigidBody.Schema.GetField("gravityScale").Field.Mask![0];

    private static readonly int HandleOff = PhysicsComponents.PhysicsHandle.Schema.GetField("handle").WordOffset;
    private static readonly uint HandleMask = PhysicsComponents.PhysicsHandle.Schema.GetField("handle").Field.Mask![0];

    private static readonly int SpPrevTrOff = PhysicsComponents.StepPoses.Schema.GetField("previousTranslation").WordOffset;
    private static readonly int SpPrevRotOff = PhysicsComponents.StepPoses.Schema.GetField("previousRotation").WordOffset;
    private static readonly int SpTrOff = PhysicsComponents.StepPoses.Schema.GetField("translation").WordOffset;
    private static readonly int SpRotOff = PhysicsComponents.StepPoses.Schema.GetField("rotation").WordOffset;

    private static readonly int CsStateOff = PhysicsComponents.CharacterState.Schema.GetField("groundState").WordOffset;
    private static readonly int CsNormalOff = PhysicsComponents.CharacterState.Schema.GetField("groundNormal").WordOffset;
    private static readonly int CsGroundVelOff = PhysicsComponents.CharacterState.Schema.GetField("groundVelocity").WordOffset;
    private static readonly int CsVelOff = PhysicsComponents.CharacterState.Schema.GetField("velocity").WordOffset;
    private static readonly int CmFlagsOff = PhysicsComponents.CharacterMove.Schema.GetField("flags").WordOffset;
    private static readonly int CmVelOff = PhysicsComponents.CharacterMove.Schema.GetField("velocity").WordOffset;
    private static readonly int Cm2VelOff = PhysicsComponents.CharacterMove2D.Schema.GetField("velocity").WordOffset;

    private static readonly int Cs2StateOff = PhysicsComponents.CharacterState2D.Schema.GetField("groundState").WordOffset;
    private static readonly int Cs2NormalOff = PhysicsComponents.CharacterState2D.Schema.GetField("groundNormal").WordOffset;
    private static readonly int Cs2GroundVelOff = PhysicsComponents.CharacterState2D.Schema.GetField("groundVelocity").WordOffset;
    private static readonly int Cs2VelOff = PhysicsComponents.CharacterState2D.Schema.GetField("velocity").WordOffset;
    private static readonly int Cm2FlagsOff = PhysicsComponents.CharacterMove2D.Schema.GetField("flags").WordOffset;

    private static readonly uint[] GravityMask = PhysicsResources.Gravity.Schema.GetField("value").Field.Mask!;
    private static readonly uint CollisionStepsMask = PhysicsResources.PhysicsSettings.Schema.GetField("collisionSteps").Field.Mask![0];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadTransformPose(ReadOnlySpan<uint> words, ReadOnlySpan<float> floats, int baseW, out Vector3 tr, out Vector4 rot)
    {
        tr = new Vector3(floats[baseW + TfTransOff], floats[baseW + TfTransOff + 1], floats[baseW + TfTransOff + 2]);
        rot = new Vector4(
            floats[baseW + TfRotOff],
            floats[baseW + TfRotOff + 1],
            floats[baseW + TfRotOff + 2],
            BitConverter.UInt32BitsToSingle(words[baseW + TfRotOff + 3] ^ TfRotWMask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 ReadTransformScale(ReadOnlySpan<uint> words, int baseW) => new(
        BitConverter.UInt32BitsToSingle(words[baseW + TfScaleOff] ^ TfScaleXMask),
        BitConverter.UInt32BitsToSingle(words[baseW + TfScaleOff + 1] ^ TfScaleYMask),
        BitConverter.UInt32BitsToSingle(words[baseW + TfScaleOff + 2] ^ TfScaleZMask));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTransformTranslation(Span<uint> words, int baseW, float x, float y, float z)
    {
        words[baseW + TfTransOff] = FieldSchema.FloatToCanonicalBits(x);
        words[baseW + TfTransOff + 1] = FieldSchema.FloatToCanonicalBits(y);
        words[baseW + TfTransOff + 2] = FieldSchema.FloatToCanonicalBits(z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTransformRotation(Span<uint> words, int baseW, float x, float y, float z, float w)
    {
        words[baseW + TfRotOff] = FieldSchema.FloatToCanonicalBits(x);
        words[baseW + TfRotOff + 1] = FieldSchema.FloatToCanonicalBits(y);
        words[baseW + TfRotOff + 2] = FieldSchema.FloatToCanonicalBits(z);
        words[baseW + TfRotOff + 3] = FieldSchema.FloatToCanonicalBits(w) ^ TfRotWMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteVec3(Span<uint> words, int at, Vector3 v)
    {
        words[at] = FieldSchema.FloatToCanonicalBits(v.X);
        words[at + 1] = FieldSchema.FloatToCanonicalBits(v.Y);
        words[at + 2] = FieldSchema.FloatToCanonicalBits(v.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteVec2(Span<uint> words, int at, float x, float y)
    {
        words[at] = FieldSchema.FloatToCanonicalBits(x);
        words[at + 1] = FieldSchema.FloatToCanonicalBits(y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteVec4(Span<uint> words, int at, Vector4 v)
    {
        words[at] = FieldSchema.FloatToCanonicalBits(v.X);
        words[at + 1] = FieldSchema.FloatToCanonicalBits(v.Y);
        words[at + 2] = FieldSchema.FloatToCanonicalBits(v.Z);
        words[at + 3] = FieldSchema.FloatToCanonicalBits(v.W);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVec3(Vector3 a, float[] last, int off) =>
        SameBits(a.X, last[off]) && SameBits(a.Y, last[off + 1]) && SameBits(a.Z, last[off + 2]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVec4(Vector4 a, float[] last, int off) =>
        SameBits(a.X, last[off]) && SameBits(a.Y, last[off + 1]) && SameBits(a.Z, last[off + 2]) && SameBits(a.W, last[off + 3]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVec3(Vector3 a, Vector3 b) =>
        SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVec4(Vector4 a, Vector4 b) =>
        SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z) && SameBits(a.W, b.W);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHandle(Query handles, Entity entity, uint handle, ref RowLocation loc)
    {
        if (handles.Locate(entity, ref loc) && loc.Chunk is not null &&
            loc.Chunk.TryGetColumn(PhysicsComponents.PhysicsHandle, out var col))
        {
            col.Words[loc.Row * col.StrideWords + HandleOff] = handle ^ HandleMask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint GroundStateWord(CharacterGroundState s) => s switch
    {
        CharacterGroundState.InAir => 0u,
        CharacterGroundState.OnGround => 1u,
        CharacterGroundState.OnSteepGround => 2u,
        CharacterGroundState.NotSupported => 3u,
        _ => 0u,
    };

    /// <summary>
    /// Teleports a rigid body or character entity by writing its <c>icicle.Transform</c> directly;
    /// the new pose takes effect verbatim at the start of the next physics step without simulation.
    /// </summary>
    public static void Teleport(World world, Entity entity, Vector3 translation, Quaternion? rotation = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (rotation.HasValue)
        {
            var q = NormalizeOrIdentity(rotation.Value);
            world.Insert(entity, CoreComponents.Transform.Init(
                ("translation", new[] { translation.X, translation.Y, translation.Z }),
                ("rotation", new[] { q.X, q.Y, q.Z, q.W })));
        }
        else
        {
            world.Insert(entity, CoreComponents.Transform.Init(
                ("translation", new[] { translation.X, translation.Y, translation.Z })));
        }
        world.GetObjectResource<PhysicsSyncState>(PhysicsResources.SyncState)?.Teleported.Add(entity);
    }

    internal static IPhysicsWorld? EnsureWorld(World world, PhysicsSyncState state)
    {
        var pw = world.GetObjectResource<IPhysicsWorld>(PhysicsResources.World);
        if (pw is not null) return pw;
        var backend = world.GetObjectResource<IPhysicsBackend>(PhysicsResources.Backend);
        if (backend is null) return null;
        pw = backend.CreateWorld();
        state.OwnsWorld = true;
        world.InsertObjectResource(PhysicsResources.World, pw);
        world.InsertObjectResource<IPhysicsQueries>(PhysicsResources.Queries, pw);
        return pw;
    }

    internal static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        var lenSq = q.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq < 1e-12f) return Quaternion.Identity;
        return q * (1f / MathF.Sqrt(lenSq));
    }

    internal static Quaternion AboutZ(float angle)
    {
        var half = angle * 0.5f;
        return new Quaternion(0f, 0f, MathF.Sin(half), MathF.Cos(half));
    }

    private static bool SameBits(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private static void StoreLast(float[] last, float[] tr, float[] rot, Vector3 lin, Vector3 ang)
    {
        last[0] = tr[0]; last[1] = tr[1]; last[2] = tr[2];
        last[3] = rot[0]; last[4] = rot[1]; last[5] = rot[2]; last[6] = rot[3];
        last[7] = lin.X; last[8] = lin.Y; last[9] = lin.Z;
        last[10] = ang.X; last[11] = ang.Y; last[12] = ang.Z;
    }

    private static Vector3 ToVec3(float[] a) => new(a[0], a[1], a[2]);
    private static Vector2 ToVec2(float[] a) => new(a[0], a[1]);
    private static Quaternion ToQuat(float[] a) => NormalizeOrIdentity(new Quaternion(a[0], a[1], a[2], a[3]));

    private static ulong HashVertices(Vector3[]? verts)
    {
        if (verts is null || verts.Length == 0) return 0UL;
        var h = 14695981039346656037UL;
        Mix(ref h, (uint)verts.Length);
        for (var i = 0; i < verts.Length; i++)
        {
            Mix(ref h, BitConverter.SingleToUInt32Bits(verts[i].X));
            Mix(ref h, BitConverter.SingleToUInt32Bits(verts[i].Y));
            Mix(ref h, BitConverter.SingleToUInt32Bits(verts[i].Z));
        }
        return h;
    }

    private static ulong HashVertices2D(Vector2[]? verts)
    {
        if (verts is null || verts.Length == 0) return 0UL;
        var h = 14695981039346656037UL;
        Mix(ref h, (uint)verts.Length);
        for (var i = 0; i < verts.Length; i++)
        {
            Mix(ref h, BitConverter.SingleToUInt32Bits(verts[i].X));
            Mix(ref h, BitConverter.SingleToUInt32Bits(verts[i].Y));
        }
        return h;
    }

    private static void Mix(ref ulong h, uint word)
    {
        unchecked
        {
            h ^= word;
            h *= 1099511628211UL;
        }
    }

    private static ColliderShapeKind ParseShape3D(string? name) => name switch
    {
        "sphere" => ColliderShapeKind.Sphere,
        "capsule" => ColliderShapeKind.Capsule,
        "cylinder" => ColliderShapeKind.Cylinder,
        "convexHull" => ColliderShapeKind.ConvexHull,
        _ => ColliderShapeKind.Box,
    };

    private static ColliderShape2DKind ParseShape2D(string? name) => name switch
    {
        "box" => ColliderShape2DKind.Box,
        "capsule" => ColliderShape2DKind.Capsule,
        "polygon" => ColliderShape2DKind.Polygon,
        _ => ColliderShape2DKind.Circle,
    };

    private static Vector2[] ReadPolygon2D(object[] rawVerts, uint vertexCount)
    {
        var count = (int)Math.Min(vertexCount, (uint)rawVerts.Length);
        var result = new Vector2[count];
        for (var i = 0; i < count; i++)
        {
            var pt = (float[])rawVerts[i];
            result[i] = new Vector2(pt[0], pt[1]);
        }
        return result;
    }

    private readonly record struct WantedBody(
        bool IsPlanar,
        bool HasParent,
        uint CurrentHandle,
        float[] RawTranslation,
        float[] RawRotation,
        RigidBodyDesc Desc,
        BodyFingerprint Fingerprint);

    private static bool TryReadWanted(
        Entity entity,
        Query bodies3d,
        Query bodies2d,
        out WantedBody wanted)
    {
        var row = bodies3d.Get(entity);
        if (row is not null)
        {
            var rb = row.Read(PhysicsComponents.RigidBody)!;
            var col = row.Read(PhysicsComponents.Collider)!;
            var tf = row.Read(CoreComponents.Transform)!;
            var vel = row.Read(PhysicsComponents.Velocity)!;
            var handle = row.GetField<uint>(PhysicsComponents.PhysicsHandle, "handle");
            var hasParent = row.Has(CoreComponents.ChildOf);
            var hullVerts = row.Has(PhysicsComponents.ConvexHull)
                ? row.GetObject<Vector3[]>(PhysicsComponents.ConvexHull)
                : null;

            var kind = RigidBodyKindExtensions.Parse((string)rb["kind"]!);
            var mass = (float)rb["mass"]!;
            var linDamp = (float)rb["linearDamping"]!;
            var angDamp = (float)rb["angularDamping"]!;
            var gravScale = (float)rb["gravityScale"]!;
            var rbFlags = (RigidBodyFlags)(uint)rb["flags"]!;

            var shapeKind = ParseShape3D((string)col["shape"]!);
            var he = (float[])col["halfExtents"]!;
            var radius = (float)col["radius"]!;
            var halfHeight = (float)col["halfHeight"]!;
            var friction = (float)col["friction"]!;
            var restitution = (float)col["restitution"]!;
            var density = (float)col["density"]!;
            var layers = (uint)col["layers"]!;
            var mask = (uint)col["mask"]!;
            var colFlags = (ColliderFlags)(uint)col["flags"]!;

            var tr = (float[])tf["translation"]!;
            var rot = (float[])tf["rotation"]!;
            var lin = ToVec3((float[])vel["linear"]!);
            var ang = ToVec3((float[])vel["angular"]!);

            var shape3d = new QueryShape(shapeKind, ToVec3(he), radius, halfHeight, hullVerts);
            var surface = new SurfaceMaterial(friction, restitution, density, new CollisionLayers(layers, mask), colFlags);
            var dyn = new BodyDynamicProperties(gravScale, linDamp, angDamp);
            var desc = new RigidBodyDesc(kind, false, ToVec3(tr), ToQuat(rot), lin, ang, mass, rbFlags, dyn, surface, shape3d);
            // Exclude gravityScale, linearDamping, angularDamping so runtime updates never trigger body rebuilds.
            var (p0, p1, p2) = shapeKind == ColliderShapeKind.Box ? (he[0], he[1], he[2]) : (radius, halfHeight, 0f);
            var fp = new BodyFingerprint(
                false, kind, mass, rbFlags, (uint)shapeKind, p0, p1, p2,
                friction, restitution, density, layers, mask, colFlags,
                shapeKind == ColliderShapeKind.ConvexHull ? HashVertices(hullVerts) : 0UL);
            wanted = new WantedBody(false, hasParent, handle, tr, rot, desc, fp);
            return true;
        }

        var row2d = bodies2d.Get(entity);
        if (row2d is not null)
        {
            var rb = row2d.Read(PhysicsComponents.RigidBody2D)!;
            var col = row2d.Read(PhysicsComponents.Collider2D)!;
            var tf = row2d.Read(CoreComponents.Transform)!;
            var vel = row2d.Read(PhysicsComponents.Velocity2D)!;
            var handle = row2d.GetField<uint>(PhysicsComponents.PhysicsHandle, "handle");
            var hasParent = row2d.Has(CoreComponents.ChildOf);

            var kind = RigidBodyKindExtensions.Parse((string)rb["kind"]!);
            var mass = (float)rb["mass"]!;
            var linDamp = (float)rb["linearDamping"]!;
            var angDamp = (float)rb["angularDamping"]!;
            var gravScale = (float)rb["gravityScale"]!;
            var rbFlags = (RigidBodyFlags)(uint)rb["flags"]!;

            var shapeKind = ParseShape2D((string)col["shape"]!);
            var he = (float[])col["halfExtents"]!;
            var radius = (float)col["radius"]!;
            var halfHeight = (float)col["halfHeight"]!;
            var vertexCount = (uint)col["vertexCount"]!;
            var polyVerts = shapeKind == ColliderShape2DKind.Polygon
                ? ReadPolygon2D((object[])col["vertices"]!, vertexCount)
                : null;
            var friction = (float)col["friction"]!;
            var restitution = (float)col["restitution"]!;
            var density = (float)col["density"]!;
            var layers = (uint)col["layers"]!;
            var mask = (uint)col["mask"]!;
            var colFlags = (ColliderFlags)(uint)col["flags"]!;

            var tr = (float[])tf["translation"]!;
            var rot = (float[])tf["rotation"]!;
            var angle = TransformMath.Angle2D(new Vector4(rot[0], rot[1], rot[2], rot[3]));
            var lin2 = (float[])vel["linear"]!;
            var ang2 = (float)vel["angular"]!;
            var lin = new Vector3(lin2[0], lin2[1], 0f);
            var ang = new Vector3(0f, 0f, ang2);

            var shape2d = new QueryShape2D(shapeKind, ToVec2(he), radius, halfHeight, polyVerts);
            var surface = new SurfaceMaterial(friction, restitution, density, new CollisionLayers(layers, mask), colFlags);
            var dyn = new BodyDynamicProperties(gravScale, linDamp, angDamp);
            var desc = new RigidBodyDesc(
                kind, true, new Vector3(tr[0], tr[1], 0f), AboutZ(angle),
                lin, ang, mass, rbFlags, dyn, surface, default, shape2d);
            var (p0, p1, p2) = shapeKind == ColliderShape2DKind.Box ? (he[0], he[1], 0f) : (radius, halfHeight, 0f);
            var fp = new BodyFingerprint(
                true, kind, mass, rbFlags, (uint)shapeKind, p0, p1, p2,
                friction, restitution, density, layers, mask, colFlags,
                shapeKind == ColliderShape2DKind.Polygon ? HashVertices2D(polyVerts) : 0UL);
            wanted = new WantedBody(true, hasParent, handle, tr, rot, desc, fp);
            return true;
        }

        wanted = default;
        return false;
    }

    private static JointDesc ReadJoint(Entity joint, RowCursor row)
    {
        var j = row.Read(PhysicsComponents.PhysicsJoint)!;
        var desc = new JointDesc(
            PhysicsJointKindExtensions.Parse((string)j["kind"]!),
            (Entity)j["bodyA"]!,
            (Entity)j["bodyB"]!,
            ToVec3((float[])j["anchorA"]!),
            ToVec3((float[])j["anchorB"]!),
            ToVec3((float[])j["axisA"]!),
            ToVec3((float[])j["axisB"]!),
            (float)j["minLimit"]!,
            (float)j["maxLimit"]!,
            (float)j["motorTarget"]!,
            (float)j["motorMaxForce"]!,
            (float)j["springFrequency"]!,
            (float)j["springDamping"]!,
            (PhysicsJointFlags)(uint)j["flags"]!);
        if (desc.BodyB.IsNone)
            throw new InvalidOperationException($"Physics Joint {joint} has no bodyB Entity.");
        if (desc.BodyA.IsNone && !desc.FixedToWorld)
            throw new InvalidOperationException($"Physics Joint {joint} has no bodyA Entity and is not fixed to the world.");
        return desc;
    }

    private static (int Off, uint Mask) CcField(string name)
    {
        var f = PhysicsComponents.CharacterController.Schema.GetField(name);
        return (f.WordOffset, f.Field.Mask?[0] ?? 0u);
    }

    // CharacterController and CharacterController2D share one field layout.
    private static readonly (int Off, uint Mask) CcRadius = CcField("radius");
    private static readonly (int Off, uint Mask) CcHalfHeight = CcField("halfHeight");
    private static readonly (int Off, uint Mask) CcMaxSlope = CcField("maxSlopeAngle");
    private static readonly (int Off, uint Mask) CcStepUp = CcField("stepUpHeight");
    private static readonly (int Off, uint Mask) CcStick = CcField("stickToFloorDistance");
    private static readonly (int Off, uint Mask) CcMass = CcField("mass");
    private static readonly (int Off, uint Mask) CcMaxStrength = CcField("maxStrength");
    private static readonly (int Off, uint Mask) CcGravScale = CcField("gravityScale");
    private static readonly (int Off, uint Mask) CcLayers = CcField("layers");
    private static readonly (int Off, uint Mask) CcMask = CcField("mask");

    private static float CcF32(Span<uint> w, int b, (int Off, uint Mask) f) => BitConverter.UInt32BitsToSingle(w[b + f.Off] ^ f.Mask);

    private static CharacterDesc ReadCharacterDesc(bool planar, Span<uint> w, int b) =>
        new(
            planar,
            CcF32(w, b, CcRadius),
            CcF32(w, b, CcHalfHeight),
            CcF32(w, b, CcMaxSlope),
            CcF32(w, b, CcStepUp),
            CcF32(w, b, CcStick),
            CcF32(w, b, CcMass),
            CcF32(w, b, CcMaxStrength),
            CcF32(w, b, CcGravScale),
            new CollisionLayers(w[b + CcLayers.Off] ^ CcLayers.Mask, w[b + CcMask.Off] ^ CcMask.Mask));

    /// <summary>Captures lifecycle add/remove messages every Step so they never expire between FixedUpdates.</summary>
    public static SystemDefinition CollectSystem { get; } = SystemDefinition.Define(
        CollectSystemId,
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId, AnimationPlugin.EndInvalidPreviewSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
            ["added3d"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.RigidBody)),
            ["added2d"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.RigidBody2D)),
            ["removed3d"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.RigidBody)),
            ["removed2d"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.RigidBody2D)),
            ["addedCol3d"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.Collider)),
            ["removedCol3d"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.Collider)),
            ["addedCol2d"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.Collider2D)),
            ["removedCol2d"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.Collider2D)),
            ["addedHull"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.ConvexHull)),
            ["removedHull"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.ConvexHull)),
            ["addedJoints"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.PhysicsJoint)),
            ["removedJoints"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.PhysicsJoint)),
            ["addedChars"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.CharacterController)),
            ["removedChars"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.CharacterController)),
            ["addedChars2d"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.CharacterController2D)),
            ["removedChars2d"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.CharacterController2D)),
        },
        run: static ctx =>
        {
            var s = ctx.Resource<PhysicsSyncState>("state");
            static void DrainTo(MessageReader r, HashSet<Entity> dst)
            {
                foreach (var e in r.ReadEntities()) dst.Add(e);
            }
            DrainTo(ctx.MessagesReader("added3d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("added2d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removed3d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removed2d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("addedCol3d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removedCol3d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("addedCol2d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removedCol2d"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("addedHull"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removedHull"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("addedJoints"), s.TouchedJoints);
            DrainTo(ctx.MessagesReader("removedJoints"), s.TouchedJoints);
            DrainTo(ctx.MessagesReader("addedChars"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("removedChars"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("addedChars2d"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("removedChars2d"), s.TouchedCharacters);
        });

    /// <summary>Synchronizes ECS rigid bodies, dynamic properties, teleports, forces, impulses, joints, and characters into <see cref="IPhysicsWorld"/>.</summary>
    public static SystemDefinition PrepareSystem { get; } = SystemDefinition.Define(
        PrepareSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["physicsWorld"] = SystemParam.ResMut(PhysicsResources.World),
            ["queries"] = SystemParam.ResMut(PhysicsResources.Queries),
            ["log"] = SystemParam.Log(),
            ["gravity"] = SystemParam.Res(PhysicsResources.Gravity),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["bodies"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody),
                QueryTerm.Read(PhysicsComponents.Collider),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.Velocity),
                QueryTerm.Read(PhysicsComponents.PhysicsHandle),
                QueryTerm.Opt(CoreComponents.ChildOf),
                QueryTerm.Opt(PhysicsComponents.ConvexHull),
            ]),
            ["bodies2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody2D),
                QueryTerm.Read(PhysicsComponents.Collider2D),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.Velocity2D),
                QueryTerm.Read(PhysicsComponents.PhysicsHandle),
                QueryTerm.Opt(CoreComponents.ChildOf),
            ]),
            ["handles"] = SystemParam.Query([QueryTerm.Write(PhysicsComponents.PhysicsHandle)]),
            ["changedBodies"] = SystemParam.Query([], new QueryFilter(Changed: [PhysicsComponents.RigidBody])),
            ["changedColliders"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody], Changed: [PhysicsComponents.Collider])),
            ["changedHulls"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody], Changed: [PhysicsComponents.ConvexHull])),
            ["changedBodies2d"] = SystemParam.Query([], new QueryFilter(Changed: [PhysicsComponents.RigidBody2D])),
            ["changedColliders2d"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody2D], Changed: [PhysicsComponents.Collider2D])),
            ["moved"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(CoreComponents.Transform)], new QueryFilter(Changed: [CoreComponents.Transform])),
            ["moved2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(CoreComponents.Transform)], new QueryFilter(Changed: [CoreComponents.Transform])),
            ["pushed"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(PhysicsComponents.Velocity)], new QueryFilter(Changed: [PhysicsComponents.Velocity])),
            ["pushed2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(PhysicsComponents.Velocity2D)], new QueryFilter(Changed: [PhysicsComponents.Velocity2D])),
            ["poses"] = SystemParam.Query([QueryTerm.Read(CoreComponents.Transform)]),
            ["forces"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(PhysicsComponents.ExternalForce)]),
            ["forces2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(PhysicsComponents.ExternalForce2D)]),
            ["impulses"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Write(PhysicsComponents.ExternalImpulse)], new QueryFilter(Changed: [PhysicsComponents.ExternalImpulse])),
            ["impulses2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Write(PhysicsComponents.ExternalImpulse2D)], new QueryFilter(Changed: [PhysicsComponents.ExternalImpulse2D])),
            ["jointRows"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.PhysicsJoint)]),
            ["changedJoints"] = SystemParam.Query([], new QueryFilter(Changed: [PhysicsComponents.PhysicsJoint])),
            ["chars"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController),
                QueryTerm.Read(PhysicsComponents.CharacterMove),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Opt(CoreComponents.ChildOf),
            ]),
            ["chars2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController2D),
                QueryTerm.Read(PhysicsComponents.CharacterMove2D),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Opt(CoreComponents.ChildOf),
            ]),
        },
        run: static ctx =>
        {
            var s = ctx.Resource<PhysicsSyncState>("state");
            if (!ctx.TryResource<IPhysicsWorld>("physicsWorld", out var pw)) return;

            var gravWords = ctx.ReadResourceWords("gravity");
            pw.SetGravity(new Vector3(
                BitConverter.UInt32BitsToSingle(gravWords[0] ^ GravityMask[0]),
                BitConverter.UInt32BitsToSingle(gravWords[1] ^ GravityMask[1]),
                BitConverter.UInt32BitsToSingle(gravWords[2] ^ GravityMask[2])));
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("fixed")[0]);

            var bodies3d = ctx.Query("bodies");
            var bodies2d = ctx.Query("bodies2d");
            var handles = ctx.Query("handles");
            var loc = new RowLocation();

            ctx.Query("changedBodies").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedColliders").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedHulls").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedBodies2d").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedColliders2d").ForEach((e, _) => s.TouchedBodies.Add(e));

            var bodiesChanged = false;
            if (s.TouchedBodies.Count > 0)
            {
                var ordered = s.TouchedBodies.ToArray();
                Array.Sort(ordered, static (a, b) => a.Raw.CompareTo(b.Raw));

                // Pass 1: remove missing/structurally-changed bodies, or update dynamic properties in-place.
                foreach (var entity in ordered)
                {
                    if (!s.Bodies.TryGetValue(entity, out var tracked)) continue;
                    if (TryReadWanted(entity, bodies3d, bodies2d, out var now) &&
                        !now.HasParent &&
                        tracked.Fingerprint == now.Fingerprint)
                    {
                        if (now.CurrentHandle != tracked.Handle)
                        {
                            WriteHandle(handles, entity, tracked.Handle, ref loc);
                        }
                        if (tracked.Kind == RigidBodyKind.Dynamic)
                        {
                            var eff = s.VolumeOverrides.TryGetValue(entity, out var ov) ? ov : now.Desc.Dynamic;
                            if (eff != tracked.LastDynamic)
                            {
                                pw.SetBodyDynamicProperties(entity, in eff);
                                tracked.LastDynamic = eff;
                            }
                        }
                        continue;
                    }

                    pw.DestroyBody(entity);
                    s.Bodies.Remove(entity);
                    s.Kinematics.Remove(entity);
                    WriteHandle(handles, entity, PhysicsConstants.NoBodyHandle, ref loc);
                    bodiesChanged = true;
                }

                // Pass 2: create new/rebuilt bodies in ascending Entity order.
                foreach (var entity in ordered)
                {
                    if (s.Bodies.ContainsKey(entity)) continue;
                    if (!TryReadWanted(entity, bodies3d, bodies2d, out var now))
                    {
                        s.RefusedBodies.Remove(entity);
                        continue;
                    }
                    if (now.HasParent)
                    {
                        WarnOnce(ctx.Logger, s.RefusedBodies, entity, "A RigidBody must be a root Entity; it gets no body in the Physics World.");
                        continue;
                    }

                    var desc = now.Desc;
                    if (desc.Kind == RigidBodyKind.Dynamic && s.VolumeOverrides.TryGetValue(entity, out var ov))
                    {
                        desc = desc with { Dynamic = ov };
                    }

                    var handle = pw.CreateBody(entity, in desc);
                    if (handle == PhysicsConstants.NoBodyHandle)
                    {
                        WarnOnce(ctx.Logger, s.RefusedBodies, entity, "Collider shape is degenerate or Physics World capacity was reached.");
                        continue;
                    }

                    s.RefusedBodies.Remove(entity);
                    var tracked = new TrackedBody
                    {
                        Handle = handle,
                        IsPlanar = now.IsPlanar,
                        Kind = desc.Kind,
                        Fingerprint = now.Fingerprint,
                        LastDynamic = desc.Dynamic,
                    };
                    StoreLast(tracked.Last, now.RawTranslation, now.RawRotation, desc.LinearVelocity, desc.AngularVelocity);
                    s.Bodies[entity] = tracked;
                    if (desc.Kind == RigidBodyKind.Kinematic) s.Kinematics.Add(entity);
                    WriteHandle(handles, entity, handle, ref loc);
                    bodiesChanged = true;
                }

                s.TouchedBodies.Clear();
            }

            // Apply PhysicsVolume dynamic property overrides in-place without rebuilding any body handle.
            if (s.VolumeOverrides.Count > 0 || s.HadVolumeOverrides)
            {
                foreach (var (entity, tracked) in s.Bodies)
                {
                    if (tracked.Kind != RigidBodyKind.Dynamic) continue;
                    BodyDynamicProperties target;
                    if (s.VolumeOverrides.TryGetValue(entity, out var ov))
                    {
                        target = ov;
                    }
                    else
                    {
                        var rbQ = tracked.IsPlanar ? bodies2d : bodies3d;
                        var rbDef = tracked.IsPlanar ? PhysicsComponents.RigidBody2D : PhysicsComponents.RigidBody;
                        if (!rbQ.Locate(entity, ref loc) || loc.Chunk is null || !loc.Chunk.TryGetColumn(rbDef, out var rbCol))
                            continue;
                        var rbBase = loc.Row * rbCol.StrideWords;
                        var rbWords = rbCol.Words;
                        target = new BodyDynamicProperties(
                            BitConverter.UInt32BitsToSingle(rbWords[rbBase + RbGravScaleOff] ^ RbGravScaleMask),
                            BitConverter.UInt32BitsToSingle(rbWords[rbBase + RbLinDampOff] ^ RbLinDampMask),
                            BitConverter.UInt32BitsToSingle(rbWords[rbBase + RbAngDampOff] ^ RbAngDampMask));
                    }
                    if (target != tracked.LastDynamic)
                    {
                        pw.SetBodyDynamicProperties(entity, in target);
                        tracked.LastDynamic = target;
                    }
                }
                s.HadVolumeOverrides = s.VolumeOverrides.Count > 0;
                s.VolumeOverrides.Clear();
            }

            // Detect direct Transform writes (Teleport) for dynamic and static bodies.
            void SyncMovedQuery(Query q)
            {
                q.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) return;
                    var words = tfCol.Words;
                    var floats = tfCol.Floats;
                    var stride = tfCol.StrideWords;
                    var entities = chunk.Entities;
                    for (var row = from; row < to; row++)
                    {
                        var entity = entities[row];
                        if (!s.Bodies.TryGetValue(entity, out var tracked) || tracked.Kind == RigidBodyKind.Kinematic) continue;
                        ReadTransformPose(words, floats, row * stride, out var tr, out var rot);
                        if (SameVec3(tr, tracked.Last, 0) && SameVec4(rot, tracked.Last, 3)) continue;
                        tracked.Last[0] = tr.X; tracked.Last[1] = tr.Y; tracked.Last[2] = tr.Z;
                        tracked.Last[3] = rot.X; tracked.Last[4] = rot.Y; tracked.Last[5] = rot.Z; tracked.Last[6] = rot.W;
                        var pos = tracked.IsPlanar ? new Vector3(tr.X, tr.Y, 0f) : tr;
                        var quat = tracked.IsPlanar
                            ? AboutZ(TransformMath.Angle2D(in rot))
                            : NormalizeOrIdentity(new Quaternion(rot.X, rot.Y, rot.Z, rot.W));
                        pw.SetBodyPose(entity, pos, quat, activate: tracked.Kind == RigidBodyKind.Dynamic);
                        s.Teleported.Add(entity);
                        if (tracked.Kind == RigidBodyKind.Static) bodiesChanged = true;
                    }
                });
            }
            SyncMovedQuery(ctx.Query("moved"));
            SyncMovedQuery(ctx.Query("moved2d"));

            // Detect direct Velocity writes for dynamic bodies.
            ctx.Query("pushed").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.Velocity, out var vCol)) return;
                var floats = vCol.Floats;
                var stride = vCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var lin = new Vector3(floats[b + VelLinOff], floats[b + VelLinOff + 1], floats[b + VelLinOff + 2]);
                    var ang = new Vector3(floats[b + VelAngOff], floats[b + VelAngOff + 1], floats[b + VelAngOff + 2]);
                    if (SameVec3(lin, tracked.Last, 7) && SameVec3(ang, tracked.Last, 10)) continue;
                    tracked.Last[7] = lin.X; tracked.Last[8] = lin.Y; tracked.Last[9] = lin.Z;
                    tracked.Last[10] = ang.X; tracked.Last[11] = ang.Y; tracked.Last[12] = ang.Z;
                    pw.SetBodyVelocity(e, lin, ang);
                }
            });
            ctx.Query("pushed2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.Velocity2D, out var vCol)) return;
                var floats = vCol.Floats;
                var stride = vCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var lin = new Vector3(floats[b + Vel2LinOff], floats[b + Vel2LinOff + 1], 0f);
                    var ang = new Vector3(0f, 0f, floats[b + Vel2AngOff]);
                    if (SameVec3(lin, tracked.Last, 7) && SameVec3(ang, tracked.Last, 10)) continue;
                    tracked.Last[7] = lin.X; tracked.Last[8] = lin.Y; tracked.Last[9] = 0f;
                    tracked.Last[10] = 0f; tracked.Last[11] = 0f; tracked.Last[12] = ang.Z;
                    pw.SetBodyVelocity(e, lin, ang);
                }
            });

            // Continuous external forces.
            ctx.Query("forces").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalForce, out var fCol)) return;
                var floats = fCol.Floats;
                var stride = fCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var f = new Vector3(floats[b + ForceOff], floats[b + ForceOff + 1], floats[b + ForceOff + 2]);
                    var t = new Vector3(floats[b + TorqueOff], floats[b + TorqueOff + 1], floats[b + TorqueOff + 2]);
                    if (f != Vector3.Zero || t != Vector3.Zero) pw.AddForce(e, f, t);
                }
            });
            ctx.Query("forces2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalForce2D, out var fCol)) return;
                var floats = fCol.Floats;
                var stride = fCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var fx = floats[b + Force2Off];
                    var fy = floats[b + Force2Off + 1];
                    var tz = floats[b + Torque2Off];
                    if (fx != 0f || fy != 0f || tz != 0f) pw.AddForce(e, new Vector3(fx, fy, 0f), new Vector3(0f, 0f, tz));
                }
            });

            // One-shot external impulses (cleared after application).
            ctx.Query("impulses").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalImpulse, out var iCol)) return;
                var floats = iCol.Floats;
                var words = iCol.Words;
                var stride = iCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var lin = new Vector3(floats[b + ImpLinOff], floats[b + ImpLinOff + 1], floats[b + ImpLinOff + 2]);
                    var ang = new Vector3(floats[b + ImpAngOff], floats[b + ImpAngOff + 1], floats[b + ImpAngOff + 2]);
                    if (lin == Vector3.Zero && ang == Vector3.Zero) continue;
                    pw.AddImpulse(e, lin, ang);
                    words[b + ImpLinOff] = 0u; words[b + ImpLinOff + 1] = 0u; words[b + ImpLinOff + 2] = 0u;
                    words[b + ImpAngOff] = 0u; words[b + ImpAngOff + 1] = 0u; words[b + ImpAngOff + 2] = 0u;
                }
            });
            ctx.Query("impulses2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalImpulse2D, out var iCol)) return;
                var floats = iCol.Floats;
                var words = iCol.Words;
                var stride = iCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var b = row * stride;
                    var lx = floats[b + Imp2LinOff];
                    var ly = floats[b + Imp2LinOff + 1];
                    var az = floats[b + Imp2AngOff];
                    if (lx == 0f && ly == 0f && az == 0f) continue;
                    pw.AddImpulse(e, new Vector3(lx, ly, 0f), new Vector3(0f, 0f, az));
                    words[b + Imp2LinOff] = 0u; words[b + Imp2LinOff + 1] = 0u;
                    words[b + Imp2AngOff] = 0u;
                }
            });

            // Kinematic movement drives velocity from previous pose toward current Transform.
            if (s.Kinematics.Count > 0)
            {
                var poses = ctx.Query("poses");
                var orderedKin = s.OrderedKinematics;
                orderedKin.Clear();
                orderedKin.AddRange(s.Kinematics);
                orderedKin.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
                foreach (var e in orderedKin)
                {
                    if (!s.Bodies.TryGetValue(e, out var tracked)) continue;
                    if (!poses.Locate(e, ref loc) || loc.Chunk is null || !loc.Chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) continue;
                    ReadTransformPose(tfCol.Words, tfCol.Floats, loc.Row * tfCol.StrideWords, out var tr, out var rot);
                    var pos = tracked.IsPlanar ? new Vector3(tr.X, tr.Y, 0f) : tr;
                    var q = tracked.IsPlanar
                        ? AboutZ(TransformMath.Angle2D(in rot))
                        : NormalizeOrIdentity(new Quaternion(rot.X, rot.Y, rot.Z, rot.W));
                    if (s.Teleported.Contains(e))
                    {
                        pw.SetBodyPose(e, pos, q, activate: true);
                        pw.SetBodyVelocity(e, Vector3.Zero, Vector3.Zero);
                    }
                    else
                    {
                        pw.MoveKinematic(e, pos, q, dt);
                    }
                    tracked.Last[0] = tr.X; tracked.Last[1] = tr.Y; tracked.Last[2] = tr.Z;
                    tracked.Last[3] = rot.X; tracked.Last[4] = rot.Y; tracked.Last[5] = rot.Z; tracked.Last[6] = rot.W;
                }
            }

            // Reconcile joints in deterministic ascending Entity order.
            var jointRows = ctx.Query("jointRows");
            ctx.Query("changedJoints").ForEach((e, _) => s.TouchedJoints.Add(e));
            if (bodiesChanged)
            {
                foreach (var p in s.PendingJoints) s.TouchedJoints.Add(p);
                jointRows.ForEach((e, _) => s.TouchedJoints.Add(e));
            }
            if (s.TouchedJoints.Count > 0)
            {
                var orderedJoints = s.TouchedJoints.ToArray();
                Array.Sort(orderedJoints, static (a, b) => a.Raw.CompareTo(b.Raw));
                foreach (var je in orderedJoints)
                {
                    var jr = jointRows.Get(je);
                    if (jr is null)
                    {
                        pw.RemoveJoint(je);
                        s.PendingJoints.Remove(je);
                        continue;
                    }
                    var jDesc = ReadJoint(je, jr);
                    if (pw.UpsertJoint(je, in jDesc)) s.PendingJoints.Remove(je);
                    else s.PendingJoints.Add(je);
                }
                s.TouchedJoints.Clear();
            }

            // Reconcile virtual character controllers (3D & 2D).
            var chars3d = ctx.Query("chars");
            var chars2d = ctx.Query("chars2d");
            if (s.TouchedCharacters.Count > 0)
            {
                foreach (var ce in s.TouchedCharacters)
                {
                    if (!chars3d.Has(ce) && !chars2d.Has(ce))
                    {
                        pw.RemoveCharacter(ce);
                        s.RefusedCharacters.Remove(ce);
                    }
                }
                s.TouchedCharacters.Clear();
            }

            chars3d.ForEachChunk((chunk, from, to) => PrepareCharacters(ctx.Logger, s, pw, chunk, from, to, false));
            chars2d.ForEachChunk((chunk, from, to) => PrepareCharacters(ctx.Logger, s, pw, chunk, from, to, true));

            // Hand this step's teleports to Record here, so they are consumed even when Record is disabled.
            s.StepTeleported.Clear();
            s.StepTeleported.UnionWith(s.Teleported);
            s.Teleported.Clear();
        });

    private static void PrepareCharacters(ISystemLogger log, PhysicsSyncState s, IPhysicsWorld pw, Chunk chunk, int from, int to, bool planar)
    {
        var ccDef = planar ? PhysicsComponents.CharacterController2D : PhysicsComponents.CharacterController;
        var cmDef = planar ? PhysicsComponents.CharacterMove2D : PhysicsComponents.CharacterMove;
        if (!chunk.TryGetColumn(ccDef, out var ccCol) ||
            !chunk.TryGetColumn(cmDef, out var cmCol) ||
            !chunk.TryGetColumn(CoreComponents.Transform, out var tfCol))
            return;
        var isChild = chunk.TryGetColumn(CoreComponents.ChildOf, out _);
        var entities = chunk.Entities;
        for (var row = from; row < to; row++)
        {
            var e = entities[row];
            if (isChild)
            {
                pw.RemoveCharacter(e);
                WarnOnce(log, s.RefusedCharacters, e, planar
                    ? "A CharacterController2D must be a root Entity; it gets no character in the Physics World."
                    : "A CharacterController must be a root Entity; it gets no character in the Physics World.");
                continue;
            }
            s.RefusedCharacters.Remove(e);
            var tf = row * tfCol.StrideWords + TfTransOff;
            var tr = new Vector3(tfCol.Floats[tf], tfCol.Floats[tf + 1], tfCol.Floats[tf + 2]);
            var cm = row * cmCol.StrideWords;
            var mv = cmCol.Floats;
            var velocity = planar
                ? new Vector3(mv[cm + Cm2VelOff], mv[cm + Cm2VelOff + 1], 0f)
                : new Vector3(mv[cm + CmVelOff], mv[cm + CmVelOff + 1], mv[cm + CmVelOff + 2]);
            var flags = (CharacterMoveFlags)cmCol.Words[cm + (planar ? Cm2FlagsOff : CmFlagsOff)];
            var desc = ReadCharacterDesc(planar, ccCol.Words, row * ccCol.StrideWords);
            if ((flags & CharacterMoveFlags.Teleport) != 0) s.Teleported.Add(e);
            s.CharacterVolumeForces.TryGetValue(e, out var volume);
            pw.UpsertCharacter(e, in desc, tr);
            pw.PrepareCharacter(e, new CharacterStepInput(
                tr,
                velocity,
                flags,
                desc.StepUpHeight,
                desc.StickToFloorDistance,
                desc.GravityScale,
                volume.Acceleration,
                volume.Drag));
        }
    }

    private static void WarnOnce(ISystemLogger log, Dictionary<Entity, string> cache, Entity entity, string message)
    {
        if (cache.TryGetValue(entity, out var prev) && string.Equals(prev, message, StringComparison.Ordinal)) return;
        cache[entity] = message;
        log.Warn(message);
    }

    /// <summary>Advances the active <see cref="IPhysicsWorld"/> by <c>FixedTime.step</c>.</summary>
    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        after: [PrepareSystemId],
        paramsMap: new()
        {
            ["physicsWorld"] = SystemParam.ResMut(PhysicsResources.World),
            ["queries"] = SystemParam.ResMut(PhysicsResources.Queries),
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["settings"] = SystemParam.Res(PhysicsResources.PhysicsSettings),
        },
        run: static ctx =>
        {
            if (!ctx.TryResource<IPhysicsWorld>("physicsWorld", out var pw)) return;
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("fixed")[0]);
            var steps = (int)Math.Max(1u, ctx.ReadResourceWords("settings")[0] ^ CollisionStepsMask);
            if (dt > 0f) pw.Step(dt, steps);
        });

    /// <summary>Writes post-step poses, velocities, character states, and sorted contact/sensor events back into ECS.</summary>
    public static SystemDefinition WritebackSystem { get; } = SystemDefinition.Define(
        WritebackSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        after: [StepSystemId],
        paramsMap: new()
        {
            ["physicsWorld"] = SystemParam.ResMut(PhysicsResources.World),
            ["queries"] = SystemParam.ResMut(PhysicsResources.Queries),
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["bodies"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(PhysicsComponents.Velocity),
            ]),
            ["bodies2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody2D),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(PhysicsComponents.Velocity2D),
            ]),
            ["chars"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(PhysicsComponents.CharacterState),
                QueryTerm.Write(PhysicsComponents.CharacterMove),
            ]),
            ["chars2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController2D),
                QueryTerm.Write(CoreComponents.Transform),
                QueryTerm.Write(PhysicsComponents.CharacterState2D),
                QueryTerm.Write(PhysicsComponents.CharacterMove2D),
            ]),
            ["collisionStarted"] = SystemParam.WriteMessages(PhysicsMessages.CollisionStarted),
            ["collisionEnded"] = SystemParam.WriteMessages(PhysicsMessages.CollisionEnded),
            ["sensorEntered"] = SystemParam.WriteMessages(PhysicsMessages.SensorEntered),
            ["sensorExited"] = SystemParam.WriteMessages(PhysicsMessages.SensorExited),
        },
        run: static ctx =>
        {
            var s = ctx.Resource<PhysicsSyncState>("state");
            if (!ctx.TryResource<IPhysicsWorld>("physicsWorld", out var pw)) return;
            var loc = new RowLocation();

            // Character states & transforms.
            s.CharacterResults.Clear();
            pw.CopyCharacterResults(s.CharacterResults);
            var chars3d = ctx.Query("chars");
            var chars2d = ctx.Query("chars2d");
            foreach (var cr in s.CharacterResults)
            {
                if (cr.IsPlanar)
                {
                    if (!chars2d.Locate(cr.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        var tb = r * tfCol.StrideWords;
                        var z = tfCol.Floats[tb + TfTransOff + 2];
                        WriteTransformTranslation(tfCol.Words, tb, cr.Position.X, cr.Position.Y, z);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterState2D, out var csCol))
                    {
                        var cb = r * csCol.StrideWords;
                        var cw = csCol.Words;
                        cw[cb + Cs2StateOff] = GroundStateWord(cr.GroundState);
                        WriteVec2(cw, cb + Cs2NormalOff, cr.GroundNormal.X, cr.GroundNormal.Y);
                        WriteVec2(cw, cb + Cs2GroundVelOff, cr.GroundVelocity.X, cr.GroundVelocity.Y);
                        WriteVec2(cw, cb + Cs2VelOff, cr.Velocity.X, cr.Velocity.Y);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterMove2D, out var cmCol))
                    {
                        var fAt = r * cmCol.StrideWords + Cm2FlagsOff;
                        if (cmCol.Words[fAt] != 0u) cmCol.Words[fAt] = 0u;
                    }
                }
                else
                {
                    if (!chars3d.Locate(cr.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        WriteTransformTranslation(tfCol.Words, r * tfCol.StrideWords, cr.Position.X, cr.Position.Y, cr.Position.Z);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterState, out var csCol))
                    {
                        var cb = r * csCol.StrideWords;
                        var cw = csCol.Words;
                        cw[cb + CsStateOff] = GroundStateWord(cr.GroundState);
                        WriteVec3(cw, cb + CsNormalOff, cr.GroundNormal);
                        WriteVec3(cw, cb + CsGroundVelOff, cr.GroundVelocity);
                        WriteVec3(cw, cb + CsVelOff, cr.Velocity);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterMove, out var cmCol))
                    {
                        var fAt = r * cmCol.StrideWords + CmFlagsOff;
                        if (cmCol.Words[fAt] != 0u) cmCol.Words[fAt] = 0u;
                    }
                }
            }

            // Drain deterministic contact and sensor events.
            s.StartedEvents.Clear();
            s.EndedEvents.Clear();
            pw.DrainEvents(s.StartedEvents, s.EndedEvents);
            var colStartWriter = ctx.MessagesWriter("collisionStarted");
            var colEndWriter = ctx.MessagesWriter("collisionEnded");
            var senEnterWriter = ctx.MessagesWriter("sensorEntered");
            var senExitWriter = ctx.MessagesWriter("sensorExited");

            foreach (var ev in s.StartedEvents)
            {
                var pt = new[] { ev.Point.X, ev.Point.Y, ev.Point.Z };
                var n = new[] { ev.Normal.X, ev.Normal.Y, ev.Normal.Z };
                colStartWriter.Write(
                    ("a", ev.A),
                    ("b", ev.B),
                    ("point", pt),
                    ("normal", n),
                    ("flags", (uint)ev.Flags));
                if (ev.IsSensor)
                {
                    senEnterWriter.Write(
                        ("a", ev.A),
                        ("b", ev.B),
                        ("sensor", ev.Sensor),
                        ("other", ev.Other),
                        ("point", pt),
                        ("normal", n),
                        ("flags", (uint)ev.Flags));
                }
            }

            foreach (var ev in s.EndedEvents)
            {
                colEndWriter.Write(
                    ("a", ev.A),
                    ("b", ev.B),
                    ("flags", (uint)ev.Flags));
                if (ev.IsSensor)
                {
                    senExitWriter.Write(
                        ("a", ev.A),
                        ("b", ev.B),
                        ("sensor", ev.Sensor),
                        ("other", ev.Other),
                        ("flags", (uint)ev.Flags));
                }
            }

            // Write back active (and newly sleeping) rigid bodies.
            s.ActiveSnapshots.Clear();
            pw.CopyActiveBodyStates(s.ActiveSnapshots);
            var bodies3d = ctx.Query("bodies");
            var bodies2d = ctx.Query("bodies2d");

            foreach (var snap in s.ActiveSnapshots)
            {
                if (!s.Bodies.TryGetValue(snap.Entity, out var tracked)) continue;
                if (snap.IsPlanar)
                {
                    if (!bodies2d.Locate(snap.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        var tb = r * tfCol.StrideWords;
                        ReadTransformPose(tfCol.Words, tfCol.Floats, tb, out var tr, out var rot);
                        if (snap.Kind == RigidBodyKind.Dynamic)
                        {
                            // 2D physics runs strictly at z = 0; preserve ECS Transform visual depth bit-for-bit.
                            var qz = snap.Rotation.Z;
                            var qw = snap.Rotation.W;
                            var qLen = MathF.Sqrt(qz * qz + qw * qw);
                            var nqz = qLen > 1e-8f ? qz / qLen : 0f;
                            var nqw = qLen > 1e-8f ? qw / qLen : 1f;
                            WriteTransformTranslation(tfCol.Words, tb, snap.Position.X, snap.Position.Y, tr.Z);
                            WriteTransformRotation(tfCol.Words, tb, 0f, 0f, nqz, nqw);
                            tracked.Last[0] = snap.Position.X; tracked.Last[1] = snap.Position.Y; tracked.Last[2] = tr.Z;
                            tracked.Last[3] = 0f; tracked.Last[4] = 0f; tracked.Last[5] = nqz; tracked.Last[6] = nqw;
                        }
                        else
                        {
                            tracked.Last[0] = tr.X; tracked.Last[1] = tr.Y; tracked.Last[2] = tr.Z;
                            tracked.Last[3] = rot.X; tracked.Last[4] = rot.Y; tracked.Last[5] = rot.Z; tracked.Last[6] = rot.W;
                        }
                    }
                    if (c.TryGetColumn(PhysicsComponents.Velocity2D, out var vCol))
                    {
                        var vb = r * vCol.StrideWords;
                        WriteVec2(vCol.Words, vb + Vel2LinOff, snap.LinearVelocity.X, snap.LinearVelocity.Y);
                        vCol.Words[vb + Vel2AngOff] = FieldSchema.FloatToCanonicalBits(snap.AngularVelocity.Z);
                    }
                    tracked.Last[7] = snap.LinearVelocity.X; tracked.Last[8] = snap.LinearVelocity.Y; tracked.Last[9] = 0f;
                    tracked.Last[10] = 0f; tracked.Last[11] = 0f; tracked.Last[12] = snap.AngularVelocity.Z;
                }
                else
                {
                    if (!bodies3d.Locate(snap.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (snap.Kind == RigidBodyKind.Dynamic && c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        var tb = r * tfCol.StrideWords;
                        WriteTransformTranslation(tfCol.Words, tb, snap.Position.X, snap.Position.Y, snap.Position.Z);
                        WriteTransformRotation(tfCol.Words, tb, snap.Rotation.X, snap.Rotation.Y, snap.Rotation.Z, snap.Rotation.W);
                        tracked.Last[0] = snap.Position.X; tracked.Last[1] = snap.Position.Y; tracked.Last[2] = snap.Position.Z;
                        tracked.Last[3] = snap.Rotation.X; tracked.Last[4] = snap.Rotation.Y; tracked.Last[5] = snap.Rotation.Z; tracked.Last[6] = snap.Rotation.W;
                    }
                    if (c.TryGetColumn(PhysicsComponents.Velocity, out var vCol))
                    {
                        var vb = r * vCol.StrideWords;
                        WriteVec3(vCol.Words, vb + VelLinOff, snap.LinearVelocity);
                        WriteVec3(vCol.Words, vb + VelAngOff, snap.AngularVelocity);
                    }
                    tracked.Last[7] = snap.LinearVelocity.X; tracked.Last[8] = snap.LinearVelocity.Y; tracked.Last[9] = snap.LinearVelocity.Z;
                    tracked.Last[10] = snap.AngularVelocity.X; tracked.Last[11] = snap.AngularVelocity.Y; tracked.Last[12] = snap.AngularVelocity.Z;
                }
            }
        });

    /// <summary>Records the latest two physics-step poses into <c>icicle.StepPoses</c> for interpolation.</summary>
    public static SystemDefinition RecordSystem { get; } = SystemDefinition.Define(
        RecordSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        after: [WritebackSystemId],
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["bodies"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.StepPoses),
            ]),
            ["bodies2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.RigidBody2D),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.StepPoses),
            ]),
            ["chars"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.StepPoses),
            ]),
            ["chars2d"] = SystemParam.Query([
                QueryTerm.Read(PhysicsComponents.CharacterController2D),
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Read(PhysicsComponents.StepPoses),
            ]),
            ["poses"] = SystemParam.Query([QueryTerm.Write(PhysicsComponents.StepPoses)]),
        },
        run: static ctx =>
        {
            var s = ctx.Resource<PhysicsSyncState>("state");
            var poses = ctx.Query("poses");
            var dstLoc = new RowLocation();

            void Remember(Query q, ComponentDefinition? rbDef)
            {
                q.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(CoreComponents.Transform, out var tfCol) ||
                        !chunk.TryGetColumn(PhysicsComponents.StepPoses, out var spCol))
                        return;
                    ColumnView rbCol = default;
                    var hasRb = rbDef is not null && chunk.TryGetColumn(rbDef, out rbCol);
                    var tfWords = tfCol.Words;
                    var tfFloats = tfCol.Floats;
                    var tfStride = tfCol.StrideWords;
                    var spFloats = spCol.Floats;
                    var spStride = spCol.StrideWords;
                    var entities = chunk.Entities;

                    for (var row = from; row < to; row++)
                    {
                        if (hasRb && rbCol.Words[row * rbCol.StrideWords + RbKindOff] == 0u)
                            continue;

                        ReadTransformPose(tfWords, tfFloats, row * tfStride, out var tTr, out var tRot);
                        var sb = row * spStride;
                        var pPrevTr = new Vector3(spFloats[sb + SpPrevTrOff], spFloats[sb + SpPrevTrOff + 1], spFloats[sb + SpPrevTrOff + 2]);
                        var pPrevRot = new Vector4(spFloats[sb + SpPrevRotOff], spFloats[sb + SpPrevRotOff + 1], spFloats[sb + SpPrevRotOff + 2], spFloats[sb + SpPrevRotOff + 3]);
                        var pTr = new Vector3(spFloats[sb + SpTrOff], spFloats[sb + SpTrOff + 1], spFloats[sb + SpTrOff + 2]);
                        var pRot = new Vector4(spFloats[sb + SpRotOff], spFloats[sb + SpRotOff + 1], spFloats[sb + SpRotOff + 2], spFloats[sb + SpRotOff + 3]);

                        var atStep = SameVec3(tTr, pTr) && SameVec4(tRot, pRot);
                        var atRest = SameVec3(pPrevTr, pTr) && SameVec4(pPrevRot, pRot);
                        if (atRest && atStep) continue;

                        // A teleport starts interpolation at the new pose instead of sweeping from the old one.
                        var restart = (pRot.X == 0f && pRot.Y == 0f && pRot.Z == 0f && pRot.W == 0f) || s.StepTeleported.Contains(entities[row]);
                        var nextPrevTr = restart ? tTr : pTr;
                        var nextPrevRot = restart ? tRot : pRot;

                        if (!poses.Locate(entities[row], ref dstLoc) || dstLoc.Chunk is null ||
                            !dstLoc.Chunk.TryGetColumn(PhysicsComponents.StepPoses, out var dstCol))
                            continue;
                        var db = dstLoc.Row * dstCol.StrideWords;
                        var dw = dstCol.Words;
                        WriteVec3(dw, db + SpPrevTrOff, nextPrevTr);
                        WriteVec4(dw, db + SpPrevRotOff, nextPrevRot);
                        WriteVec3(dw, db + SpTrOff, tTr);
                        WriteVec4(dw, db + SpRotOff, tRot);
                    }
                });
            }

            Remember(ctx.Query("bodies"), PhysicsComponents.RigidBody);
            Remember(ctx.Query("bodies2d"), PhysicsComponents.RigidBody2D);
            Remember(ctx.Query("chars"), null);
            Remember(ctx.Query("chars2d"), null);
        });

    /// <summary>
    /// Interpolates <c>GlobalTransform</c> by <c>FixedTime.accumulator / FixedTime.step</c> in <c>PostUpdate</c>
    /// without mutating <c>Transform</c> or affecting <c>WorldHasher</c>.
    /// </summary>
    public static SystemDefinition InterpolateSystem { get; } = SystemDefinition.Define(
        InterpolateSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformPlugin.TransformSetId],
        after: [TransformPlugin.PropagateSystemId, TransformPlugin.PoseSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["bodies"] = SystemParam.Query(
                [
                    QueryTerm.Read(CoreComponents.Transform),
                    QueryTerm.Read(PhysicsComponents.StepPoses),
                    QueryTerm.Read(CoreComponents.GlobalTransform),
                ],
                new QueryFilter(Without: [CoreComponents.ChildOf])),
            ["globals"] = SystemParam.Query([
                QueryTerm.Read(CoreComponents.Transform),
                QueryTerm.Write(CoreComponents.GlobalTransform),
            ]),
        },
        run: static ctx =>
        {
            var fixedWords = ctx.ReadResourceWords("fixed");
            var step = BitConverter.UInt32BitsToSingle(fixedWords[0]);
            var acc = BitConverter.UInt32BitsToSingle(fixedWords[1]);
            var alpha = step > 0f ? acc / step : 0f;
            var hierarchy = ctx.Hierarchy;
            var globals = ctx.Query("globals");
            var dstLoc = new RowLocation();

            ctx.Query("bodies").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(CoreComponents.Transform, out var tfCol) ||
                    !chunk.TryGetColumn(PhysicsComponents.StepPoses, out var spCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;

                var tfWords = tfCol.Words;
                var tfFloats = tfCol.Floats;
                var tfStride = tfCol.StrideWords;
                var spFloats = spCol.Floats;
                var spStride = spCol.StrideWords;
                var gtFloats = gtCol.Floats;
                var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> mat = stackalloc float[12];

                for (var row = from; row < to; row++)
                {
                    var tb = row * tfStride;
                    ReadTransformPose(tfWords, tfFloats, tb, out var tTr, out var tRot);
                    var sb = row * spStride;
                    var pTr = new Vector3(spFloats[sb + SpTrOff], spFloats[sb + SpTrOff + 1], spFloats[sb + SpTrOff + 2]);
                    var pRot = new Vector4(spFloats[sb + SpRotOff], spFloats[sb + SpRotOff + 1], spFloats[sb + SpRotOff + 2], spFloats[sb + SpRotOff + 3]);

                    // Skip bodies never stepped or teleported since the latest physics step.
                    if (!SameVec3(tTr, pTr) || !SameVec4(tRot, pRot)) continue;

                    var tScale = ReadTransformScale(tfWords, tb);
                    var pPrevTr = new Vector3(spFloats[sb + SpPrevTrOff], spFloats[sb + SpPrevTrOff + 1], spFloats[sb + SpPrevTrOff + 2]);
                    var pPrevRot = new Vector4(spFloats[sb + SpPrevRotOff], spFloats[sb + SpPrevRotOff + 1], spFloats[sb + SpPrevRotOff + 2], spFloats[sb + SpPrevRotOff + 3]);

                    Vector3 shownTr;
                    Vector4 shownRot;
                    if (SameVec3(pPrevTr, pTr) && SameVec4(pPrevRot, pRot))
                    {
                        shownTr = tTr;
                        shownRot = tRot;
                    }
                    else
                    {
                        shownTr = new Vector3(
                            pPrevTr.X + (pTr.X - pPrevTr.X) * alpha,
                            pPrevTr.Y + (pTr.Y - pPrevTr.Y) * alpha,
                            pPrevTr.Z + (pTr.Z - pPrevTr.Z) * alpha);

                        var dot = pPrevRot.X * pRot.X + pPrevRot.Y * pRot.Y + pPrevRot.Z * pRot.Z + pPrevRot.W * pRot.W;
                        var sign = dot < 0f ? -alpha : alpha;
                        var oneMinus = 1f - alpha;
                        var rx = pPrevRot.X * oneMinus + pRot.X * sign;
                        var ry = pPrevRot.Y * oneMinus + pRot.Y * sign;
                        var rz = pPrevRot.Z * oneMinus + pRot.Z * sign;
                        var rw = pPrevRot.W * oneMinus + pRot.W * sign;
                        var n = MathF.Sqrt(rx * rx + ry * ry + rz * rz + rw * rw);
                        shownRot = n > 1e-8f ? new Vector4(rx / n, ry / n, rz / n, rw / n) : new Vector4(0f, 0f, 0f, 1f);
                    }

                    float x = shownRot.X, y = shownRot.Y, z = shownRot.Z, w = shownRot.W;
                    float xx = x * x, yy = y * y, zz = z * z;
                    float xy = x * y, xz = x * z, yz = y * z;
                    float wx = w * x, wy = w * y, wz = w * z;
                    mat[0] = (1f - 2f * (yy + zz)) * tScale.X;
                    mat[1] = 2f * (xy - wz) * tScale.Y;
                    mat[2] = 2f * (xz + wy) * tScale.Z;
                    mat[3] = shownTr.X;
                    mat[4] = 2f * (xy + wz) * tScale.X;
                    mat[5] = (1f - 2f * (xx + zz)) * tScale.Y;
                    mat[6] = 2f * (yz - wx) * tScale.Z;
                    mat[7] = shownTr.Y;
                    mat[8] = 2f * (xz - wy) * tScale.X;
                    mat[9] = 2f * (yz + wx) * tScale.Y;
                    mat[10] = (1f - 2f * (xx + yy)) * tScale.Z;
                    mat[11] = shownTr.Z;

                    var curG = gtFloats.Slice(row * gtStride + GtMatrixOff, 12);
                    var changed = false;
                    for (var k = 0; k < 12; k++)
                    {
                        if (mat[k] != curG[k]) { changed = true; break; }
                    }
                    if (!changed) continue;

                    var e = entities[row];
                    if (!globals.Locate(e, ref dstLoc) || dstLoc.Chunk is null ||
                        !dstLoc.Chunk.TryGetColumn(CoreComponents.GlobalTransform, out var dstCol))
                        continue;
                    var dw = dstCol.Words;
                    var db = dstLoc.Row * dstCol.StrideWords + GtMatrixOff;
                    for (var k = 0; k < 12; k++) dw[db + k] = FieldSchema.FloatToCanonicalBits(mat[k]);
                    if (hierarchy.HasChildren(e))
                    {
                        var children = hierarchy.Children(e);
                        for (var ci = 0; ci < children.Count; ci++)
                        {
                            TransformMath.PlaceSubtree(children[ci], globals, hierarchy, mat);
                        }
                    }
                }
            });
        });
}
