using System.Numerics;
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
    public Dictionary<Entity, BodyDynamicProperties> VolumeOverrides { get; } = [];
    public bool HadVolumeOverrides { get; set; }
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

    private static bool SameSlice(ReadOnlySpan<float> values, float[] last, int offset)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (!SameBits(values[i], last[offset + i])) return false;
        }
        return true;
    }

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

    private static JointDesc ReadJoint(RowCursor row)
    {
        var j = row.Read(PhysicsComponents.PhysicsJoint)!;
        return new JointDesc(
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
    }

    private static CharacterDesc ReadCharacterDesc(bool planar, IReadOnlyDictionary<string, object?> c) =>
        new(
            planar,
            (float)c["radius"]!,
            (float)c["halfHeight"]!,
            (float)c["maxSlopeAngle"]!,
            (float)c["stepUpHeight"]!,
            (float)c["stickToFloorDistance"]!,
            (float)c["mass"]!,
            (float)c["maxStrength"]!,
            (float)c["gravityScale"]!,
            new CollisionLayers((uint)c["layers"]!, (uint)c["mask"]!));

    /// <summary>Captures lifecycle add/remove messages every Step so they never expire between FixedUpdates.</summary>
    public static SystemDefinition CollectSystem { get; } = SystemDefinition.Define(
        CollectSystemId,
        on: CoreSchedules.First,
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
                foreach (var msg in r.Read()) dst.Add((Entity)msg["entity"]!);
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
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
            ["world"] = SystemParam.World(),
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
            var pw = EnsureWorld(ctx.World, s);
            if (pw is null) return;

            var gravArr = (float[])ctx.ReadResource("gravity")["value"]!;
            pw.SetGravity(new Vector3(gravArr[0], gravArr[1], gravArr[2]));
            var dt = (float)ctx.ReadResource("fixed")["step"]!;

            var bodies3d = ctx.Query("bodies");
            var bodies2d = ctx.Query("bodies2d");
            var handles = ctx.Query("handles");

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
                            handles.Get(entity)?.SetField(PhysicsComponents.PhysicsHandle, "handle", tracked.Handle);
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
                    handles.Get(entity)?.SetField(PhysicsComponents.PhysicsHandle, "handle", PhysicsConstants.NoBodyHandle);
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
                    handles.Get(entity)?.SetField(PhysicsComponents.PhysicsHandle, "handle", handle);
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
                        var rbDef = tracked.IsPlanar ? PhysicsComponents.RigidBody2D : PhysicsComponents.RigidBody;
                        var rbRec = ctx.World.Alive(entity) ? ctx.World.Get(entity, rbDef) : null;
                        if (rbRec is null) continue;
                        target = new BodyDynamicProperties(
                            (float)rbRec["gravityScale"]!,
                            (float)rbRec["linearDamping"]!,
                            (float)rbRec["angularDamping"]!);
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
            void SyncMoved(Entity entity, RowCursor row, ComponentDefinition rbDef)
            {
                if (!s.Bodies.TryGetValue(entity, out var tracked) || tracked.Kind == RigidBodyKind.Kinematic) return;
                var tr = row.GetField<float[]>(CoreComponents.Transform, "translation");
                var rot = row.GetField<float[]>(CoreComponents.Transform, "rotation");
                if (SameSlice(tr, tracked.Last, 0) && SameSlice(rot, tracked.Last, 3)) return;
                tr.CopyTo(tracked.Last, 0);
                rot.CopyTo(tracked.Last, 3);
                var pos = tracked.IsPlanar ? new Vector3(tr[0], tr[1], 0f) : ToVec3(tr);
                var q = tracked.IsPlanar
                    ? AboutZ(TransformMath.Angle2D(new Vector4(rot[0], rot[1], rot[2], rot[3])))
                    : ToQuat(rot);
                pw.SetBodyPose(entity, pos, q, activate: tracked.Kind == RigidBodyKind.Dynamic);
                if (tracked.Kind == RigidBodyKind.Static) bodiesChanged = true;
                _ = rbDef;
            }
            ctx.Query("moved").ForEach((e, r) => SyncMoved(e, r, PhysicsComponents.RigidBody));
            ctx.Query("moved2d").ForEach((e, r) => SyncMoved(e, r, PhysicsComponents.RigidBody2D));

            // Detect direct Velocity writes for dynamic bodies.
            ctx.Query("pushed").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var lin = r.GetField<float[]>(PhysicsComponents.Velocity, "linear");
                var ang = r.GetField<float[]>(PhysicsComponents.Velocity, "angular");
                if (SameSlice(lin, tracked.Last, 7) && SameSlice(ang, tracked.Last, 10)) return;
                lin.CopyTo(tracked.Last, 7);
                ang.CopyTo(tracked.Last, 10);
                pw.SetBodyVelocity(e, ToVec3(lin), ToVec3(ang));
            });
            ctx.Query("pushed2d").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var lin2 = r.GetField<float[]>(PhysicsComponents.Velocity2D, "linear");
                var ang2 = r.GetField<float>(PhysicsComponents.Velocity2D, "angular");
                ReadOnlySpan<float> lin = [lin2[0], lin2[1], 0f];
                ReadOnlySpan<float> ang = [0f, 0f, ang2];
                if (SameSlice(lin, tracked.Last, 7) && SameSlice(ang, tracked.Last, 10)) return;
                lin.CopyTo(tracked.Last.AsSpan(7));
                ang.CopyTo(tracked.Last.AsSpan(10));
                pw.SetBodyVelocity(e, new Vector3(lin2[0], lin2[1], 0f), new Vector3(0f, 0f, ang2));
            });

            // Continuous external forces.
            ctx.Query("forces").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var f = ToVec3(r.GetField<float[]>(PhysicsComponents.ExternalForce, "force"));
                var t = ToVec3(r.GetField<float[]>(PhysicsComponents.ExternalForce, "torque"));
                if (f != Vector3.Zero || t != Vector3.Zero) pw.AddForce(e, f, t);
            });
            ctx.Query("forces2d").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var f2 = r.GetField<float[]>(PhysicsComponents.ExternalForce2D, "force");
                var t2 = r.GetField<float>(PhysicsComponents.ExternalForce2D, "torque");
                if (f2[0] != 0f || f2[1] != 0f || t2 != 0f)
                {
                    pw.AddForce(e, new Vector3(f2[0], f2[1], 0f), new Vector3(0f, 0f, t2));
                }
            });

            // One-shot external impulses (cleared after application).
            ctx.Query("impulses").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var lin = ToVec3(r.GetField<float[]>(PhysicsComponents.ExternalImpulse, "linear"));
                var ang = ToVec3(r.GetField<float[]>(PhysicsComponents.ExternalImpulse, "angular"));
                if (lin == Vector3.Zero && ang == Vector3.Zero) return;
                pw.AddImpulse(e, lin, ang);
                r.SetField(PhysicsComponents.ExternalImpulse, "linear", new[] { 0f, 0f, 0f });
                r.SetField(PhysicsComponents.ExternalImpulse, "angular", new[] { 0f, 0f, 0f });
            });
            ctx.Query("impulses2d").ForEach((e, r) =>
            {
                if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) return;
                var lin2 = r.GetField<float[]>(PhysicsComponents.ExternalImpulse2D, "linear");
                var ang2 = r.GetField<float>(PhysicsComponents.ExternalImpulse2D, "angular");
                if (lin2[0] == 0f && lin2[1] == 0f && ang2 == 0f) return;
                pw.AddImpulse(e, new Vector3(lin2[0], lin2[1], 0f), new Vector3(0f, 0f, ang2));
                r.SetField(PhysicsComponents.ExternalImpulse2D, "linear", new[] { 0f, 0f });
                r.SetField(PhysicsComponents.ExternalImpulse2D, "angular", 0f);
            });

            // Kinematic movement drives velocity from previous pose toward current Transform.
            if (s.Kinematics.Count > 0)
            {
                var poses = ctx.Query("poses");
                var orderedKin = s.Kinematics.ToArray();
                Array.Sort(orderedKin, static (a, b) => a.Raw.CompareTo(b.Raw));
                foreach (var e in orderedKin)
                {
                    var pr = poses.Get(e);
                    if (pr is null || !s.Bodies.TryGetValue(e, out var tracked)) continue;
                    var tr = pr.GetField<float[]>(CoreComponents.Transform, "translation");
                    var rot = pr.GetField<float[]>(CoreComponents.Transform, "rotation");
                    var pos = tracked.IsPlanar ? new Vector3(tr[0], tr[1], 0f) : ToVec3(tr);
                    var q = tracked.IsPlanar
                        ? AboutZ(TransformMath.Angle2D(new Vector4(rot[0], rot[1], rot[2], rot[3])))
                        : ToQuat(rot);
                    pw.MoveKinematic(e, pos, q, dt);
                    tr.CopyTo(tracked.Last, 0);
                    rot.CopyTo(tracked.Last, 3);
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
                    var jDesc = ReadJoint(jr);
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

            chars3d.ForEach((e, r) =>
            {
                if (r.Has(CoreComponents.ChildOf))
                {
                    pw.RemoveCharacter(e);
                    WarnOnce(ctx.Logger, s.RefusedCharacters, e, "A CharacterController must be a root Entity; it gets no character in the Physics World.");
                    return;
                }
                s.RefusedCharacters.Remove(e);
                var c = r.Read(PhysicsComponents.CharacterController)!;
                var m = r.Read(PhysicsComponents.CharacterMove)!;
                var tr = ToVec3(r.GetField<float[]>(CoreComponents.Transform, "translation"));
                var desc = ReadCharacterDesc(false, c);
                pw.UpsertCharacter(e, in desc, tr);
                pw.PrepareCharacter(e, new CharacterStepInput(
                    tr,
                    ToVec3((float[])m["velocity"]!),
                    (CharacterMoveFlags)(uint)m["flags"]!,
                    desc.StepUpHeight,
                    desc.StickToFloorDistance,
                    desc.GravityScale));
            });

            chars2d.ForEach((e, r) =>
            {
                if (r.Has(CoreComponents.ChildOf))
                {
                    pw.RemoveCharacter(e);
                    WarnOnce(ctx.Logger, s.RefusedCharacters, e, "A CharacterController2D must be a root Entity; it gets no character in the Physics World.");
                    return;
                }
                s.RefusedCharacters.Remove(e);
                var c = r.Read(PhysicsComponents.CharacterController2D)!;
                var m = r.Read(PhysicsComponents.CharacterMove2D)!;
                var tr = ToVec3(r.GetField<float[]>(CoreComponents.Transform, "translation"));
                var mv2 = (float[])m["velocity"]!;
                var desc = ReadCharacterDesc(true, c);
                pw.UpsertCharacter(e, in desc, tr);
                pw.PrepareCharacter(e, new CharacterStepInput(
                    tr,
                    new Vector3(mv2[0], mv2[1], 0f),
                    (CharacterMoveFlags)(uint)m["flags"]!,
                    desc.StepUpHeight,
                    desc.StickToFloorDistance,
                    desc.GravityScale));
            });
        });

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
            ["world"] = SystemParam.World(),
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["settings"] = SystemParam.Res(PhysicsResources.PhysicsSettings),
        },
        run: static ctx =>
        {
            var s = ctx.Resource<PhysicsSyncState>("state");
            var pw = EnsureWorld(ctx.World, s);
            if (pw is null) return;
            var dt = (float)ctx.ReadResource("fixed")["step"]!;
            var steps = (int)Math.Max(1u, (uint)ctx.ReadResource("settings")["collisionSteps"]!);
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
            ["world"] = SystemParam.World(),
            ["state"] = SystemParam.Res(PhysicsResources.SyncState),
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
            var pw = ctx.World.GetObjectResource<IPhysicsWorld>(PhysicsResources.World);
            if (pw is null) return;

            // Character states & transforms.
            s.CharacterResults.Clear();
            pw.CopyCharacterResults(s.CharacterResults);
            var chars3d = ctx.Query("chars");
            var chars2d = ctx.Query("chars2d");
            foreach (var cr in s.CharacterResults)
            {
                if (cr.IsPlanar)
                {
                    var row = chars2d.Get(cr.Entity);
                    if (row is null) continue;
                    var curTr = row.GetField<float[]>(CoreComponents.Transform, "translation");
                    row.SetField(CoreComponents.Transform, "translation", new[] { cr.Position.X, cr.Position.Y, curTr[2] });
                    row.SetField(PhysicsComponents.CharacterState2D, "groundState", cr.GroundState.ToWireName());
                    row.SetField(PhysicsComponents.CharacterState2D, "groundNormal", new[] { cr.GroundNormal.X, cr.GroundNormal.Y });
                    row.SetField(PhysicsComponents.CharacterState2D, "groundVelocity", new[] { cr.GroundVelocity.X, cr.GroundVelocity.Y });
                    row.SetField(PhysicsComponents.CharacterState2D, "velocity", new[] { cr.Velocity.X, cr.Velocity.Y });
                    if (row.GetField<uint>(PhysicsComponents.CharacterMove2D, "flags") != 0u)
                    {
                        row.SetField(PhysicsComponents.CharacterMove2D, "flags", 0u);
                    }
                }
                else
                {
                    var row = chars3d.Get(cr.Entity);
                    if (row is null) continue;
                    row.SetField(CoreComponents.Transform, "translation", new[] { cr.Position.X, cr.Position.Y, cr.Position.Z });
                    row.SetField(PhysicsComponents.CharacterState, "groundState", cr.GroundState.ToWireName());
                    row.SetField(PhysicsComponents.CharacterState, "groundNormal", new[] { cr.GroundNormal.X, cr.GroundNormal.Y, cr.GroundNormal.Z });
                    row.SetField(PhysicsComponents.CharacterState, "groundVelocity", new[] { cr.GroundVelocity.X, cr.GroundVelocity.Y, cr.GroundVelocity.Z });
                    row.SetField(PhysicsComponents.CharacterState, "velocity", new[] { cr.Velocity.X, cr.Velocity.Y, cr.Velocity.Z });
                    if (row.GetField<uint>(PhysicsComponents.CharacterMove, "flags") != 0u)
                    {
                        row.SetField(PhysicsComponents.CharacterMove, "flags", 0u);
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
                    var row = bodies2d.Get(snap.Entity);
                    if (row is null) continue;
                    var tr = row.GetField<float[]>(CoreComponents.Transform, "translation");
                    var rot = row.GetField<float[]>(CoreComponents.Transform, "rotation");
                    if (snap.Kind == RigidBodyKind.Dynamic)
                    {
                        // 2D physics runs strictly at z = 0; preserve ECS Transform visual depth bit-for-bit.
                        var newTr = new[] { snap.Position.X, snap.Position.Y, tr[2] };
                        var qz = snap.Rotation.Z;
                        var qw = snap.Rotation.W;
                        var qLen = MathF.Sqrt(qz * qz + qw * qw);
                        var newRot = qLen > 1e-8f ? new[] { 0f, 0f, qz / qLen, qw / qLen } : new[] { 0f, 0f, 0f, 1f };
                        row.SetField(CoreComponents.Transform, "translation", newTr);
                        row.SetField(CoreComponents.Transform, "rotation", newRot);
                        newTr.CopyTo(tracked.Last, 0);
                        newRot.CopyTo(tracked.Last, 3);
                    }
                    else
                    {
                        tr.CopyTo(tracked.Last, 0);
                        rot.CopyTo(tracked.Last, 3);
                    }
                    var lin2 = new[] { snap.LinearVelocity.X, snap.LinearVelocity.Y };
                    var angZ = snap.AngularVelocity.Z;
                    row.SetField(PhysicsComponents.Velocity2D, "linear", lin2);
                    row.SetField(PhysicsComponents.Velocity2D, "angular", angZ);
                    tracked.Last[7] = lin2[0]; tracked.Last[8] = lin2[1]; tracked.Last[9] = 0f;
                    tracked.Last[10] = 0f; tracked.Last[11] = 0f; tracked.Last[12] = angZ;
                }
                else
                {
                    var row = bodies3d.Get(snap.Entity);
                    if (row is null) continue;
                    if (snap.Kind == RigidBodyKind.Dynamic)
                    {
                        var newTr = new[] { snap.Position.X, snap.Position.Y, snap.Position.Z };
                        var newRot = new[] { snap.Rotation.X, snap.Rotation.Y, snap.Rotation.Z, snap.Rotation.W };
                        row.SetField(CoreComponents.Transform, "translation", newTr);
                        row.SetField(CoreComponents.Transform, "rotation", newRot);
                        newTr.CopyTo(tracked.Last, 0);
                        newRot.CopyTo(tracked.Last, 3);
                    }
                    var lin = new[] { snap.LinearVelocity.X, snap.LinearVelocity.Y, snap.LinearVelocity.Z };
                    var ang = new[] { snap.AngularVelocity.X, snap.AngularVelocity.Y, snap.AngularVelocity.Z };
                    row.SetField(PhysicsComponents.Velocity, "linear", lin);
                    row.SetField(PhysicsComponents.Velocity, "angular", ang);
                    lin.CopyTo(tracked.Last, 7);
                    ang.CopyTo(tracked.Last, 10);
                }
            }
        });

    private static bool SameArray(float[] a, float[] b)
    {
        for (var i = 0; i < a.Length; i++)
        {
            if (!SameBits(a[i], b[i])) return false;
        }
        return true;
    }

    /// <summary>Records the latest two physics-step poses into <c>icicle.StepPoses</c> for interpolation.</summary>
    public static SystemDefinition RecordSystem { get; } = SystemDefinition.Define(
        RecordSystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        after: [WritebackSystemId],
        paramsMap: new()
        {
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
            var poses = ctx.Query("poses");

            void Remember(Query q, ComponentDefinition? rbDef)
            {
                q.ForEach((e, r) =>
                {
                    if (rbDef is not null && string.Equals(r.GetField<string>(rbDef, "kind"), "static", StringComparison.Ordinal))
                        return;

                    var tTr = r.GetField<float[]>(CoreComponents.Transform, "translation");
                    var tRot = r.GetField<float[]>(CoreComponents.Transform, "rotation");
                    var pPrevTr = r.GetField<float[]>(PhysicsComponents.StepPoses, "previousTranslation");
                    var pPrevRot = r.GetField<float[]>(PhysicsComponents.StepPoses, "previousRotation");
                    var pTr = r.GetField<float[]>(PhysicsComponents.StepPoses, "translation");
                    var pRot = r.GetField<float[]>(PhysicsComponents.StepPoses, "rotation");

                    var atStep = SameArray(tTr, pTr) && SameArray(tRot, pRot);
                    var atRest = SameArray(pPrevTr, pTr) && SameArray(pPrevRot, pRot);
                    if (atRest && atStep) return;

                    var first = pRot[0] == 0f && pRot[1] == 0f && pRot[2] == 0f && pRot[3] == 0f;
                    var nextPrevTr = first ? tTr : pTr;
                    var nextPrevRot = first ? tRot : pRot;

                    var dst = poses.Get(e);
                    if (dst is null) return;
                    dst.SetField(PhysicsComponents.StepPoses, "previousTranslation", nextPrevTr);
                    dst.SetField(PhysicsComponents.StepPoses, "previousRotation", nextPrevRot);
                    dst.SetField(PhysicsComponents.StepPoses, "translation", tTr);
                    dst.SetField(PhysicsComponents.StepPoses, "rotation", tRot);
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
            var fixedRec = ctx.ReadResource("fixed");
            var step = (float)fixedRec["step"]!;
            var acc = (float)fixedRec["accumulator"]!;
            var alpha = step > 0f ? acc / step : 0f;
            var hierarchy = ctx.Hierarchy;
            var globals = ctx.Query("globals");

            ctx.Query("bodies").ForEach((e, r) =>
            {
                var tTr = r.GetField<float[]>(CoreComponents.Transform, "translation");
                var tRot = r.GetField<float[]>(CoreComponents.Transform, "rotation");
                var pTr = r.GetField<float[]>(PhysicsComponents.StepPoses, "translation");
                var pRot = r.GetField<float[]>(PhysicsComponents.StepPoses, "rotation");

                // Skip bodies never stepped or teleported since the latest physics step.
                if (!SameArray(tTr, pTr) || !SameArray(tRot, pRot)) return;

                var tScale = r.GetField<float[]>(CoreComponents.Transform, "scale");
                var pPrevTr = r.GetField<float[]>(PhysicsComponents.StepPoses, "previousTranslation");
                var pPrevRot = r.GetField<float[]>(PhysicsComponents.StepPoses, "previousRotation");

                Vector3 shownTr;
                Vector4 shownRot;
                if (SameArray(pPrevTr, pTr) && SameArray(pPrevRot, pRot))
                {
                    shownTr = ToVec3(tTr);
                    shownRot = new Vector4(tRot[0], tRot[1], tRot[2], tRot[3]);
                }
                else
                {
                    shownTr = new Vector3(
                        pPrevTr[0] + (pTr[0] - pPrevTr[0]) * alpha,
                        pPrevTr[1] + (pTr[1] - pPrevTr[1]) * alpha,
                        pPrevTr[2] + (pTr[2] - pPrevTr[2]) * alpha);

                    var dot = pPrevRot[0] * pRot[0] + pPrevRot[1] * pRot[1] + pPrevRot[2] * pRot[2] + pPrevRot[3] * pRot[3];
                    var sign = dot < 0f ? -alpha : alpha;
                    var oneMinus = 1f - alpha;
                    var rx = pPrevRot[0] * oneMinus + pRot[0] * sign;
                    var ry = pPrevRot[1] * oneMinus + pRot[1] * sign;
                    var rz = pPrevRot[2] * oneMinus + pRot[2] * sign;
                    var rw = pPrevRot[3] * oneMinus + pRot[3] * sign;
                    var n = MathF.Sqrt(rx * rx + ry * ry + rz * rz + rw * rw);
                    shownRot = n > 1e-8f ? new Vector4(rx / n, ry / n, rz / n, rw / n) : new Vector4(0f, 0f, 0f, 1f);
                }

                var m = TransformMath.GlobalMatrix(new TransformData(shownTr, shownRot, ToVec3(tScale)));
                var curG = r.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                var changed = false;
                for (var k = 0; k < 12; k++)
                {
                    if (m[k] != curG[k])
                    {
                        changed = true;
                        break;
                    }
                }
                if (!changed) return;

                var dst = globals.Get(e);
                if (dst is null) return;
                dst.SetField(CoreComponents.GlobalTransform, "matrix", m);
                if (hierarchy.HasChildren(e))
                {
                    hierarchy.ForEachChild(e, child => TransformMath.PlaceSubtree(child, globals, hierarchy, m));
                }
            });
        });
}
