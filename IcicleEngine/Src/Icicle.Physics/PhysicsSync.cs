using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>What a body is built from; a difference rebuilds it. Its gravity scale and damping are left out, they change in place.</summary>
internal readonly record struct BodyFingerprint(
    RigidBodyKind Kind,
    bool IsPlanar,
    float Mass,
    RigidBodyFlags Flags,
    SurfaceMaterial Surface,
    uint ShapeKind,
    Vector3 Size,
    ulong Vertices,
    TerrainField? Ground)
{
    public static BodyFingerprint Of(in RigidBodyDesc desc)
    {
        var (kind, isBox, size, radius, halfHeight, vertices) = desc.IsPlanar
            ? ((uint)desc.Shape2D.Kind, desc.Shape2D.Kind == ColliderShape2DKind.Box, new Vector3(desc.Shape2D.HalfExtents, 0f),
                desc.Shape2D.Radius, desc.Shape2D.HalfHeight, Hash<Vector2>(desc.Shape2D.Vertices))
            : ((uint)desc.Shape3D.Kind, desc.Shape3D.Kind == ColliderShapeKind.Box, desc.Shape3D.HalfExtents,
                desc.Shape3D.Radius, desc.Shape3D.HalfHeight, desc.Shape3D.Kind == ColliderShapeKind.ConvexHull ? Hash<Vector3>(desc.Shape3D.Vertices) : 0UL);
        return new BodyFingerprint(
            desc.Kind, desc.IsPlanar, desc.Mass, desc.Flags, desc.Surface, kind, isBox ? size : new Vector3(radius, halfHeight, 0f), vertices, desc.Ground);
    }

    private static ulong Hash<T>(ReadOnlySpan<T> vertices) where T : unmanaged
    {
        var h = 14695981039346656037UL;
        foreach (var word in MemoryMarshal.Cast<T, uint>(vertices)) h = unchecked((h ^ word) * 1099511628211UL);
        return h;
    }
}

/// <summary>What the Physics World and the World last had in common for a body: what differs from it, the game has changed.</summary>
internal struct SyncedBody
{
    /// <summary>What a dynamic body goes by where no Physics Volume is.</summary>
    public BodyDynamicProperties Own;
    /// <summary>What it goes by now.</summary>
    public BodyDynamicProperties Dynamic;
    /// <summary>The scale of the Transform that the Collider was last read with.</summary>
    public Vector3 Scale;
    public Vector3 Linear;
    public Vector3 Angular;
    public Vector3 Translation;
    public Quaternion Rotation;
}

internal sealed class TrackedBody
{
    public required uint Handle { get; init; }
    public required bool IsPlanar { get; init; }
    public required RigidBodyKind Kind { get; init; }
    public required BodyFingerprint Fingerprint { get; init; }

    /// <summary>
    /// How the body lies in the space of its Entity, in meters: that of a limp Joint is in the middle of its capsule and turned along it.
    /// Null for the body of a RigidBody, which lies in it as the Transform says.
    /// </summary>
    public Placement? Lies { get; init; }

    public SyncedBody Last;

    /// <summary>A point in the space of the Entity as the body sees it, in meters.</summary>
    public Vector3 Point(Vector3 point)
    {
        point *= Last.Scale;
        return Lies is { } lies ? lies.Under(point, Quaternion.Identity).Position : point;
    }

    /// <summary>A direction in the space of the Entity as the body sees it.</summary>
    public Vector3 Direction(Vector3 direction) =>
        Lies is { } lies ? Placement.Rotate(Quaternion.Conjugate(lies.Rotation), direction) : direction;

    /// <summary>Where the Entity is when its body is at the last pose.</summary>
    public (Vector3 Position, Quaternion Rotation) EntityPose
    {
        get
        {
            if (Lies is not { } lies) return (Last.Translation, Last.Rotation);
            var rotation = TransformMath.MultiplyRotations(Last.Rotation, Quaternion.Conjugate(lies.Rotation));
            return (Last.Translation - Placement.Rotate(rotation, lies.Position), rotation);
        }
    }

    /// <summary>Remembers the pose the body was created at or written back to.</summary>
    public void WrotePose(Vector3 translation, Quaternion rotation) => (Last.Translation, Last.Rotation) = (translation, rotation);

    public void WroteVelocity(Vector3 linear, Vector3 angular) => (Last.Linear, Last.Angular) = (linear, angular);

    /// <summary>True when the pose differs bit-for-bit from the last one; it becomes the last pose.</summary>
    public bool Moved(Vector3 translation, Quaternion rotation)
    {
        if (translation.AsVector128().AsInt32() == Last.Translation.AsVector128().AsInt32() &&
            rotation.AsVector128().AsInt32() == Last.Rotation.AsVector128().AsInt32())
        {
            return false;
        }
        WrotePose(translation, rotation);
        return true;
    }
}

internal sealed class PhysicsSyncState : IResource<PhysicsSyncState>, IGoesBack
{
    static ResourceDefinition<PhysicsSyncState> IResource<PhysicsSyncState>.Definition => PhysicsResources.SyncState;

    public HashSet<Entity> TouchedBodies { get; } = [];
    public HashSet<Entity> TouchedJoints { get; } = [];
    public HashSet<Entity> TouchedCharacters { get; } = [];
    public Dictionary<Entity, TrackedBody> Bodies { get; } = [];
    public HashSet<Entity> Kinematics { get; } = [];
    public Dictionary<Entity, (string Reason, Vector3 Translation, Vector3 Scale)> RefusedBodies { get; } = [];
    public Dictionary<Entity, (string Reason, Vector3 Translation, Vector3 Scale)> RefusedCharacters { get; } = [];
    /// <summary>Characters whose figure lies limp: the Physics World has the bodies of the figure in place of their capsule.</summary>
    public HashSet<Entity> LimpCharacters { get; } = [];
    /// <summary>A body that a PhysicsJoint may hold was made, taken away, moved by hand or scaled.</summary>
    public bool AnchorsChanged { get; set; }
    public TeleportLedger Teleports { get; } = new();
    /// <summary>The Physics Volumes of this physics step, and whether the one before had any.</summary>
    public List<PlacedVolume<PhysicsVolume>> Volumes { get; set; } = s_none;
    public bool HadVolumes { get; set; }
    /// <summary>What pulls in this physics step where no Physics Volume is.</summary>
    public Vector3 Gravity { get; private set; }
    /// <summary>What else pushes characters in this physics step.</summary>
    public Dictionary<Entity, (Vector3 Acceleration, float Drag)> CharacterForces { get; } = [];
    public Dictionary<Entity, CharacterTravel> CharacterTravels { get; } = [];
    /// <summary>What else pushes dynamic bodies in this physics step, in newtons and newton meters at the center of mass.</summary>
    public List<(Entity Body, Vector3 Force, Vector3 Torque)> Forces { get; } = [];
    public List<Entity> OrderedKinematics { get; } = [];
    /// <summary>Ground is still loading: bodies are made and placed, but nothing moves, or it would fall through the World.</summary>
    public bool IsWaiting { get; set; }

    public List<BodyStateSnapshot> ActiveSnapshots { get; } = [];
    public List<CharacterStepResult> CharacterResults { get; } = [];
    public List<ContactEvent> StartedEvents { get; } = [];
    public List<ContactEndEvent> EndedEvents { get; } = [];

    private static readonly List<PlacedVolume<PhysicsVolume>> s_none = [];
    private readonly Stack<Image> _spare = [];

    /// <summary>
    /// Begins a physics step that nothing acts on yet, whatever became of the one before. All who push in it only add, between here and
    /// <see cref="PhysicsStep.PrepareSystem"/>.
    /// </summary>
    public void BeginStep(Vector3 gravity)
    {
        Gravity = gravity;
        Volumes = s_none;
        Forces.Clear();
        CharacterForces.Clear();
        CharacterTravels.Clear();
        LimpCharacters.Clear();
    }

    /// <summary>Makes a body and keeps it, or returns null when the Physics World takes none. <paramref name="scale"/> is that of the Entity.</summary>
    public TrackedBody? MakeBody(PhysicsWorld physics, Entity entity, in RigidBodyDesc desc, Vector3 scale, Placement? lies = null)
    {
        var acting = desc.Kind == RigidBodyKind.Dynamic ? DynamicAt(desc.Position, desc.Dynamic, desc.Surface.Layers.Membership) : desc.Dynamic;
        var handle = physics.CreateBody(entity, desc with { Dynamic = acting });
        if (handle == PhysicsConstants.NoBodyHandle) return null;
        var body = new TrackedBody
        {
            Handle = handle,
            IsPlanar = desc.IsPlanar,
            Kind = desc.Kind,
            Fingerprint = BodyFingerprint.Of(desc),
            Lies = lies,
            Last = new SyncedBody { Own = desc.Dynamic, Dynamic = acting, Scale = scale },
        };
        body.WrotePose(desc.Position, desc.Rotation);
        body.WroteVelocity(desc.LinearVelocity, desc.AngularVelocity);
        Bodies[entity] = body;
        if (desc.Kind == RigidBodyKind.Kinematic) Kinematics.Add(entity);
        AnchorsChanged = true;
        return body;
    }

    public void RemoveBody(PhysicsWorld physics, Entity entity)
    {
        physics.DestroyBody(entity);
        Bodies.Remove(entity);
        Kinematics.Remove(entity);
        AnchorsChanged = true;
    }

    /// <summary>What moves a body at a place in this physics step: what it goes by itself, changed by the Physics Volumes there.</summary>
    public BodyDynamicProperties DynamicAt(Vector3 place, in BodyDynamicProperties own, uint layers) => PhysicsVolumes.Over(Volumes, place, own, layers, Gravity);

    /// <summary>Gives a dynamic body at a place what moves it there.</summary>
    public void Weigh(PhysicsWorld physics, Entity entity, TrackedBody body, Vector3 place)
    {
        var acting = DynamicAt(place, body.Last.Own, body.Fingerprint.Surface.Layers.Membership);
        if (acting == body.Last.Dynamic) return;
        physics.SetBodyDynamicProperties(entity, in acting);
        body.Last.Dynamic = acting;
    }

    /// <summary>
    /// Goes through all that physics moves in the next step in 3D, as it goes into it: first the <paramref name="rows"/>, also those whose
    /// body is not made yet, then the parts of limp figures, as if each had a RigidBody and a Collider of its own.
    /// </summary>
    public void ForEachMoving(Query<RigidBody, Collider, Transform, Velocity> rows, Action<Entity, RigidBody, Collider, Transform, Velocity> visit)
    {
        foreach (var (entity, body, collider, place, velocity) in rows)
        {
            if (body.Kind == RigidBodyKind.Dynamic) visit(entity, body, collider, place, velocity);
        }
        foreach (var (entity, body) in Bodies)
        {
            if (body.Lies is null) continue;
            var (made, last) = (body.Fingerprint, body.Last);
            visit(entity,
                new RigidBody { Kind = made.Kind, Mass = made.Mass },
                new Collider { Shape = (ColliderShapeKind)made.ShapeKind, Radius = made.Size.X, HalfHeight = made.Size.Y, Layers = made.Surface.Layers.Membership },
                new Transform(last.Translation, last.Rotation),
                new Velocity { Linear = last.Linear, Angular = last.Angular });
        }
    }

    /// <summary>What the next Step goes by. The rest is worked out anew in every FixedUpdate before it is read.</summary>
    private sealed class Image(PhysicsSyncState of) : IDisposable
    {
        public readonly List<(Entity Entity, TrackedBody Body, SyncedBody Last)> Bodies = [];
        public Entity[] TouchedBodies = [];
        public Entity[] TouchedJoints = [];
        public Entity[] TouchedCharacters = [];
        public KeyValuePair<Entity, (string, Vector3, Vector3)>[] RefusedBodies = [];
        public bool HadVolumes;
        public TeleportLedger.Image Teleports;

        public void Dispose()
        {
            if (of._spare.Count < 16) of._spare.Push(this);
        }
    }

    public object Capture()
    {
        var image = _spare.TryPop(out var spare) ? spare : new Image(this);
        image.Bodies.Clear();
        foreach (var (entity, body) in Bodies) image.Bodies.Add((entity, body, body.Last));
        image.TouchedBodies = [.. TouchedBodies];
        image.TouchedJoints = [.. TouchedJoints];
        image.TouchedCharacters = [.. TouchedCharacters];
        image.RefusedBodies = [.. RefusedBodies];
        image.HadVolumes = HadVolumes;
        image.Teleports = Teleports.Capture();
        return image;
    }

    public void GoBack(object image)
    {
        var was = (Image)image;
        Bodies.Clear();
        Kinematics.Clear();
        foreach (var (entity, body, last) in was.Bodies)
        {
            body.Last = last;
            Bodies.Add(entity, body);
            if (body.Kind == RigidBodyKind.Kinematic) Kinematics.Add(entity);
        }
        TouchedBodies.Clear();
        TouchedBodies.UnionWith(was.TouchedBodies);
        TouchedJoints.Clear();
        TouchedJoints.UnionWith(was.TouchedJoints);
        TouchedCharacters.Clear();
        TouchedCharacters.UnionWith(was.TouchedCharacters);
        RefusedBodies.Clear();
        foreach (var (entity, why) in was.RefusedBodies) RefusedBodies.Add(entity, why);
        HadVolumes = was.HadVolumes;
        Teleports.GoBack(was.Teleports);
    }
}

/// <summary>
/// ECS synchronization systems driving <see cref="PhysicsWorld"/> during <c>FixedUpdate</c>
/// and non-destructive <c>GlobalTransform</c> interpolation during <c>PostUpdate</c>.
/// </summary>
public static class PhysicsStep
{
    public const string CollectSystemId = "icicle.physics.collect";
    public const string BeginSystemId = "icicle.physics.begin";
    public const string PrepareSystemId = "icicle.physics.prepare";
    public const string StepSystemId = "icicle.physics.step";
    public const string WritebackSystemId = "icicle.physics.writeback";
    public const string RecordSystemId = "icicle.physics.record";
    public const string InterpolateSystemId = "icicle.physics.interpolate";

    internal static readonly ColumnField<Vector3> TfTranslation = CoreComponents.Transform.Schema.Column<Vector3>("translation");
    private static readonly ColumnField<Quaternion> TfRotation = CoreComponents.Transform.Schema.Column<Quaternion>("rotation");
    private static readonly ColumnField<Vector3> TfScale = CoreComponents.Transform.Schema.Column<Vector3>("scale");
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");

    private static readonly ColumnField<Vector3> VelLinear = PhysicsComponents.Velocity.Schema.Column<Vector3>("linear");
    private static readonly ColumnField<Vector3> VelAngular = PhysicsComponents.Velocity.Schema.Column<Vector3>("angular");
    private static readonly ColumnField<Vector2> Vel2Linear = PhysicsComponents.Velocity2D.Schema.Column<Vector2>("linear");
    private static readonly ColumnField<float> Vel2Angular = PhysicsComponents.Velocity2D.Schema.Column<float>("angular");

    private static readonly ColumnField<Vector3> Force = PhysicsComponents.ExternalForce.Schema.Column<Vector3>("force");
    private static readonly ColumnField<Vector3> Torque = PhysicsComponents.ExternalForce.Schema.Column<Vector3>("torque");
    private static readonly ColumnField<Vector2> Force2 = PhysicsComponents.ExternalForce2D.Schema.Column<Vector2>("force");
    private static readonly ColumnField<float> Torque2 = PhysicsComponents.ExternalForce2D.Schema.Column<float>("torque");

    private static readonly ColumnField<Vector3> ImpLinear = PhysicsComponents.ExternalImpulse.Schema.Column<Vector3>("linear");
    private static readonly ColumnField<Vector3> ImpAngular = PhysicsComponents.ExternalImpulse.Schema.Column<Vector3>("angular");
    private static readonly ColumnField<Vector2> Imp2Linear = PhysicsComponents.ExternalImpulse2D.Schema.Column<Vector2>("linear");
    private static readonly ColumnField<float> Imp2Angular = PhysicsComponents.ExternalImpulse2D.Schema.Column<float>("angular");

    // RigidBody and RigidBody2D hold one schema, as CharacterController and CharacterController2D do.
    internal static readonly ColumnField<uint> RbKind = PhysicsComponents.RigidBody.Schema.Column<uint>("kind");
    private static readonly ColumnField<float> CcRadius = PhysicsComponents.CharacterController.Schema.Column<float>("radius");
    private static readonly ColumnField<float> CcHalfHeight = PhysicsComponents.CharacterController.Schema.Column<float>("halfHeight");
    private static readonly ColumnField<float> CcMaxSlope = PhysicsComponents.CharacterController.Schema.Column<float>("maxSlopeAngle");
    private static readonly ColumnField<float> CcStepUp = PhysicsComponents.CharacterController.Schema.Column<float>("stepUpHeight");
    private static readonly ColumnField<float> CcStick = PhysicsComponents.CharacterController.Schema.Column<float>("stickToFloorDistance");
    private static readonly ColumnField<float> CcMass = PhysicsComponents.CharacterController.Schema.Column<float>("mass");
    private static readonly ColumnField<float> CcMaxStrength = PhysicsComponents.CharacterController.Schema.Column<float>("maxStrength");
    private static readonly ColumnField<float> CcGravityScale = PhysicsComponents.CharacterController.Schema.Column<float>("gravityScale");
    internal static readonly ColumnField<uint> CcLayers = PhysicsComponents.CharacterController.Schema.Column<uint>("layers");
    private static readonly ColumnField<uint> CcMask = PhysicsComponents.CharacterController.Schema.Column<uint>("mask");

    private static readonly ColumnField<uint> Handle = PhysicsComponents.PhysicsHandle.Schema.Column<uint>("handle");

    private static readonly ColumnField<Vector3> SpPreviousTranslation = PhysicsComponents.StepPoses.Schema.Column<Vector3>("previousTranslation");
    private static readonly ColumnField<Quaternion> SpPreviousRotation = PhysicsComponents.StepPoses.Schema.Column<Quaternion>("previousRotation");
    private static readonly ColumnField<Vector3> SpTranslation = PhysicsComponents.StepPoses.Schema.Column<Vector3>("translation");
    private static readonly ColumnField<Quaternion> SpRotation = PhysicsComponents.StepPoses.Schema.Column<Quaternion>("rotation");

    private static readonly ColumnField<uint> CsGroundState = PhysicsComponents.CharacterState.Schema.Column<uint>("groundState");
    private static readonly ColumnField<Vector3> CsGroundNormal = PhysicsComponents.CharacterState.Schema.Column<Vector3>("groundNormal");
    private static readonly ColumnField<Vector3> CsGroundVelocity = PhysicsComponents.CharacterState.Schema.Column<Vector3>("groundVelocity");
    private static readonly ColumnField<Vector3> CsVelocity = PhysicsComponents.CharacterState.Schema.Column<Vector3>("velocity");
    private static readonly ColumnField<uint> CmFlags = PhysicsComponents.CharacterMove.Schema.Column<uint>("flags");
    internal static readonly ColumnField<Vector3> CmVelocity = PhysicsComponents.CharacterMove.Schema.Column<Vector3>("velocity");

    private static readonly ColumnField<uint> Cs2GroundState = PhysicsComponents.CharacterState2D.Schema.Column<uint>("groundState");
    private static readonly ColumnField<Vector2> Cs2GroundNormal = PhysicsComponents.CharacterState2D.Schema.Column<Vector2>("groundNormal");
    private static readonly ColumnField<Vector2> Cs2GroundVelocity = PhysicsComponents.CharacterState2D.Schema.Column<Vector2>("groundVelocity");
    private static readonly ColumnField<Vector2> Cs2Velocity = PhysicsComponents.CharacterState2D.Schema.Column<Vector2>("velocity");
    private static readonly ColumnField<uint> Cm2Flags = PhysicsComponents.CharacterMove2D.Schema.Column<uint>("flags");
    private static readonly ColumnField<Vector2> Cm2Velocity = PhysicsComponents.CharacterMove2D.Schema.Column<Vector2>("velocity");

    private static readonly ColumnField<Vector3> GravityValue = PhysicsResources.Gravity.Schema.Column<Vector3>("value");

    /// <summary>What pulls in this Step, from the params "gravity" and "console".</summary>
    internal static Vector3 GravityOf(SystemContext ctx) =>
        GravityValue.Read(PhysicsResources.ConsoleGravity.Over(ctx.Resource<ConsoleValues>("console"), ctx.ReadResourceWords("gravity")), 0);

    /// <summary>What pulls in this Step.</summary>
    internal static Vector3 GravityOf(World world) =>
        GravityValue.Read(PhysicsResources.ConsoleGravity.Over(world.GetObjectResource(ConsoleValues.Resource)!, world.GetResourceWords(PhysicsResources.Gravity)), 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameVec3(Vector3 a, Vector3 b) =>
        SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameRotation(Quaternion a, Quaternion b) =>
        SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z) && SameBits(a.W, b.W);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHandle(Query handles, Entity entity, uint handle, ref RowLocation loc)
    {
        if (handles.Locate(entity, ref loc) && loc.Chunk is not null &&
            loc.Chunk.TryGetColumn(PhysicsComponents.PhysicsHandle, out var col))
        {
            col.Set(Handle, loc.Row, handle);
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
        world.GetObjectResource<PhysicsSyncState>(PhysicsResources.SyncState)?.Teleports.Request(entity);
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
        return new Quaternion(0f, 0f, SimMath.Sin(half), SimMath.Cos(half));
    }

    private static bool SameBits(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private readonly record struct WantedBody(
        RigidBodyDesc Desc,
        bool IsRoot,
        uint CurrentHandle,
        Vector3 Translation,
        Quaternion Rotation,
        Vector3 Scale);

    /// <summary>False when the Entity asks for no body: its Components are gone, or it is a disabled blocker.</summary>
    private static bool TryReadWanted(Entity entity, Query bodies3d, Query bodies2d, out WantedBody wanted)
    {
        wanted = default;
        var row = bodies3d.Get(entity) ?? bodies2d.Get(entity);
        if (row is null || BodyRows.IsDisabled(row)) return false;
        var tf = row.GetColumn(CoreComponents.Transform);
        wanted = new WantedBody(
            BodyRows.Read(row),
            BodyRows.IsRoot(row),
            row.Get(PhysicsComponents.PhysicsHandle).Handle,
            tf.Get(TfTranslation, row.Row),
            tf.Get(TfRotation, row.Row),
            tf.Get(TfScale, row.Row));
        return true;
    }

    /// <summary>The Joint as its bodies see it: what it says of a body is in the space of that Entity, which is scaled and may lie otherwise than the body.</summary>
    private static JointDesc ReadJoint(Entity joint, RowCursor row, Dictionary<Entity, TrackedBody> bodies)
    {
        var j = row.Get(PhysicsComponents.PhysicsJoint);
        var desc = new JointDesc(
            j.Kind, j.BodyA, j.BodyB, j.AnchorA, j.AnchorB, j.AxisA, j.AxisB,
            j.MinLimit, j.MaxLimit, j.MotorTarget, j.MotorMaxForce, j.SpringFrequency, j.SpringDamping, j.Flags);
        if (desc.BodyB.IsNone)
            throw new InvalidOperationException($"Physics Joint {joint} has no bodyB Entity.");
        if (desc.BodyA.IsNone && !desc.FixedToWorld)
            throw new InvalidOperationException($"Physics Joint {joint} has no bodyA Entity and is not fixed to the world.");
        if (!desc.FixedToWorld && bodies.TryGetValue(desc.BodyA, out var a)) desc = desc with { AnchorA = a.Point(desc.AnchorA), AxisA = a.Direction(desc.AxisA) };
        if (bodies.TryGetValue(desc.BodyB, out var b)) desc = desc with { AnchorB = b.Point(desc.AnchorB), AxisB = b.Direction(desc.AxisB) };
        return desc;
    }

    private static CharacterDesc ReadCharacterDesc(bool planar, in ColumnView cc, int row) =>
        new(
            planar,
            cc.Get(CcRadius, row),
            cc.Get(CcHalfHeight, row),
            cc.Get(CcMaxSlope, row),
            cc.Get(CcStepUp, row),
            cc.Get(CcStick, row),
            cc.Get(CcMass, row),
            cc.Get(CcMaxStrength, row),
            cc.Get(CcGravityScale, row),
            new CollisionLayers(cc.Get(CcLayers, row), cc.Get(CcMask, row)));

    /// <summary>Forgets what acted on bodies in the physics step before. It is a System of its own, so that a Game can turn off any that pushes.</summary>
    public static SystemDefinition BeginSystem { get; } = SystemDefinition.Define(
        BeginSystemId,
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsVolumeSetId, PhysicsPlugin.PhysicsSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["gravity"] = SystemParam.Res(PhysicsResources.Gravity),
            ["console"] = SystemParam.Res(ConsoleValues.Resource),
        },
        run: static ctx => ctx.Resource<PhysicsSyncState>("state").BeginStep(GravityOf(ctx)));

    /// <summary>Captures lifecycle add/remove messages every Step so they never expire between FixedUpdates.</summary>
    public static SystemDefinition CollectSystem { get; } = SystemDefinition.Define(
        CollectSystemId,
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId, TransformPlugin.EndPreviewSetId, TransformPlugin.GenerateSetId],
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
            ["addedGround"] = SystemParam.ReadMessages(LifecycleMessage.Added(PhysicsComponents.HeightField)),
            ["removedGround"] = SystemParam.ReadMessages(LifecycleMessage.Removed(PhysicsComponents.HeightField)),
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
            DrainTo(ctx.MessagesReader("addedGround"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("removedGround"), s.TouchedBodies);
            DrainTo(ctx.MessagesReader("addedJoints"), s.TouchedJoints);
            DrainTo(ctx.MessagesReader("removedJoints"), s.TouchedJoints);
            DrainTo(ctx.MessagesReader("addedChars"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("removedChars"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("addedChars2d"), s.TouchedCharacters);
            DrainTo(ctx.MessagesReader("removedChars2d"), s.TouchedCharacters);
        });

    /// <summary>Synchronizes ECS rigid bodies, dynamic properties, teleports, forces, impulses, joints, and characters into <see cref="PhysicsWorld"/>.</summary>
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
            ["console"] = SystemParam.Res(ConsoleValues.Resource),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["bodies"] = SystemParam.Query(BodyRows.Terms),
            ["bodies2d"] = SystemParam.Query(BodyRows.Terms2D),
            ["handles"] = SystemParam.Query([QueryTerm.Write(PhysicsComponents.PhysicsHandle)]),
            ["changedBodies"] = SystemParam.Query([], new QueryFilter(Changed: [PhysicsComponents.RigidBody])),
            ["changedColliders"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody], Changed: [PhysicsComponents.Collider])),
            ["changedHulls"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody], Changed: [PhysicsComponents.ConvexHull])),
            ["grounds"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.HeightField)]),
            ["changedGrounds"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody], Changed: [PhysicsComponents.HeightField])),
            ["changedBlockers"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.BlockingVolume], Changed: [VolumeComponents.Volume])),
            ["changedBodies2d"] = SystemParam.Query([], new QueryFilter(Changed: [PhysicsComponents.RigidBody2D])),
            ["changedColliders2d"] = SystemParam.Query([], new QueryFilter(With: [PhysicsComponents.RigidBody2D], Changed: [PhysicsComponents.Collider2D])),
            ["moved"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(CoreComponents.Transform)], new QueryFilter(Without: [CoreComponents.ChildOf], Changed: [CoreComponents.Transform])),
            ["moved2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(CoreComponents.Transform)], new QueryFilter(Without: [CoreComponents.ChildOf], Changed: [CoreComponents.Transform])),
            ["pushed"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody), QueryTerm.Read(PhysicsComponents.Velocity)], new QueryFilter(Changed: [PhysicsComponents.Velocity])),
            ["pushed2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(PhysicsComponents.Velocity2D)], new QueryFilter(Changed: [PhysicsComponents.Velocity2D])),
            ["poses"] = SystemParam.Query([QueryTerm.Read(CoreComponents.Transform)]),
            ["forces"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.ExternalForce)]),
            ["forces2d"] = SystemParam.Query([QueryTerm.Read(PhysicsComponents.RigidBody2D), QueryTerm.Read(PhysicsComponents.ExternalForce2D)]),
            ["impulses"] = SystemParam.Query([QueryTerm.Write(PhysicsComponents.ExternalImpulse)], new QueryFilter(Changed: [PhysicsComponents.ExternalImpulse])),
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
            if (!ctx.TryResource<PhysicsWorld>("physicsWorld", out var pw)) return;

            pw.SetGravity(GravityOf(ctx));
            var dt = ctx.Resource<FixedTimeData>("fixed").Step;

            var bodies3d = ctx.Query("bodies");
            var bodies2d = ctx.Query("bodies2d");
            var handles = ctx.Query("handles");
            var loc = new RowLocation();

            ctx.Query("changedBodies").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedColliders").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedHulls").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedGrounds").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedBlockers").ForEach((e, _) => s.TouchedBodies.Add(e));
            s.IsWaiting = false;
            ctx.Query("grounds").ForEach((_, row) => s.IsWaiting |= row.GetObject<HeightField>(PhysicsComponents.HeightField)!.Heights is null);
            ctx.Query("changedBodies2d").ForEach((e, _) => s.TouchedBodies.Add(e));
            ctx.Query("changedColliders2d").ForEach((e, _) => s.TouchedBodies.Add(e));

            void SyncTouchedBodies()
            {
                if (s.TouchedBodies.Count == 0) return;
                var ordered = InEntityOrder(s.TouchedBodies);
                var bodyCount = s.Bodies.Count;

                // Pass 1: remove missing/structurally-changed bodies, or update dynamic properties in-place.
                foreach (var entity in ordered)
                {
                    // The body of a limp Joint comes and goes with its Ragdoll.
                    if (!s.Bodies.TryGetValue(entity, out var tracked) || tracked.Lies is not null) continue;
                    if (TryReadWanted(entity, bodies3d, bodies2d, out var now) &&
                        now.IsRoot &&
                        tracked.Fingerprint == BodyFingerprint.Of(now.Desc))
                    {
                        if (!SameVec3(tracked.Last.Scale, now.Scale))
                        {
                            tracked.Last.Scale = now.Scale;
                            s.AnchorsChanged = true;
                        }
                        if (now.CurrentHandle != tracked.Handle)
                        {
                            WriteHandle(handles, entity, tracked.Handle, ref loc);
                        }
                        if (tracked.Kind == RigidBodyKind.Dynamic)
                        {
                            tracked.Last.Own = now.Desc.Dynamic;
                            s.Weigh(pw, entity, tracked, now.Desc.Position);
                        }
                        continue;
                    }

                    s.RemoveBody(pw, entity);
                    WriteHandle(handles, entity, PhysicsConstants.NoBodyHandle, ref loc);
                }

                // Pass 2: create new/rebuilt bodies in ascending Entity order.
                CreateBodies(ordered);

                // Bodies that went left room in a Physics World that may have been full.
                if (s.Bodies.Count < bodyCount && !pw.IsFull) CreateBodies(InEntityOrder(s.RefusedBodies.Keys));

                s.TouchedBodies.Clear();
            }
            void CreateBodies(Entity[] ordered)
            {
                var without = 0;
                foreach (var entity in ordered)
                {
                    if (s.Bodies.ContainsKey(entity)) continue;
                    if (!TryReadWanted(entity, bodies3d, bodies2d, out var now))
                    {
                        s.RefusedBodies.Remove(entity);
                        continue;
                    }
                    if (!now.IsRoot)
                    {
                        WarnOnce(ctx.Logger, s.RefusedBodies, entity, "A RigidBody must be a root Entity; it gets no body in the Physics World.", now.Translation, now.Scale);
                        continue;
                    }

                    if (pw.IsFull)
                    {
                        if (!s.RefusedBodies.TryGetValue(entity, out var why) || why.Reason != NoRoom) without++;
                        s.RefusedBodies[entity] = (NoRoom, now.Translation, now.Scale);
                        continue;
                    }

                    if (s.MakeBody(pw, entity, now.Desc, now.Scale) is not { } made)
                    {
                        var isGround = !now.Desc.IsPlanar && now.Desc.Shape3D.Kind == ColliderShapeKind.HeightField;
                        if (isGround && s.IsWaiting) continue;
                        WarnOnce(ctx.Logger, s.RefusedBodies, entity,
                            isGround
                                ? "A Collider of the shape heightField needs a Terrain on its Entity and a static RigidBody; it gets no body in the Physics World."
                                : "The shape of a Collider has no volume, or its Entity is nowhere; it gets no body in the Physics World.",
                            now.Translation, now.Scale);
                        continue;
                    }

                    s.RefusedBodies.Remove(entity);
                    // As the Transform has it, which may be at a depth in 2D or not quite a rotation.
                    made.WrotePose(now.Translation, now.Rotation);
                    WriteHandle(handles, entity, made.Handle, ref loc);
                }
                if (without > 0) ctx.Logger.Warn($"The Physics World has as many bodies as there may be, so {without} Entities get none. Its Plugin takes more with maxBodies.");
            }
            SyncTouchedBodies();

            // What a Physics Volume does ends with it, so the step after the last one counts as well.
            var poses = ctx.Query("poses");
            if (s.Volumes.Count > 0 || s.HadVolumes)
            {
                foreach (var (entity, tracked) in s.Bodies)
                {
                    if (tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var place = tracked.Last.Translation;
                    if (tracked.Lies is null)
                    {
                        if (!poses.Locate(entity, ref loc) || loc.Chunk is null || !loc.Chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) continue;
                        place = tfCol.Get(TfTranslation, loc.Row);
                        if (tracked.IsPlanar) place.Z = 0f;
                    }
                    s.Weigh(pw, entity, tracked, place);
                }
                s.HadVolumes = s.Volumes.Count > 0;
            }

            // Detect direct Transform writes: a new pose teleports dynamic and static bodies, a new scale rebuilds any body.
            void SyncMovedQuery(Query q)
            {
                q.ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) return;
                    var entities = chunk.Entities;
                    for (var row = from; row < to; row++)
                    {
                        var entity = entities[row];
                        var (tr, scale) = (tfCol.Get(TfTranslation, row), tfCol.Get(TfScale, row));
                        if (!s.Bodies.TryGetValue(entity, out var tracked))
                        {
                            // It may have a finite position now, or a Collider with a volume, such as a hull that was at scale zero.
                            if (s.RefusedBodies.TryGetValue(entity, out var refused) &&
                                !(SameVec3(tr, refused.Translation) && SameVec3(scale, refused.Scale)))
                                s.TouchedBodies.Add(entity);
                            continue;
                        }
                        if (!SameVec3(scale, tracked.Last.Scale)) s.TouchedBodies.Add(entity);
                        if (tracked.Kind == RigidBodyKind.Kinematic) continue;
                        var rot = tfCol.Get(TfRotation, row);
                        if (!s.Teleports.BodyMoved(entity, tracked, tr, rot)) continue;
                        var pos = tracked.IsPlanar ? new Vector3(tr.X, tr.Y, 0f) : tr;
                        var quat = tracked.IsPlanar
                            ? AboutZ(TransformMath.Angle2D(in rot))
                            : NormalizeOrIdentity(rot);
                        pw.SetBodyPose(entity, pos, quat, activate: tracked.Kind == RigidBodyKind.Dynamic);
                        if (tracked.Kind == RigidBodyKind.Static) s.AnchorsChanged = true;
                    }
                });
            }
            SyncMovedQuery(ctx.Query("moved"));
            SyncMovedQuery(ctx.Query("moved2d"));
            SyncTouchedBodies();

            // Detect direct Velocity writes for dynamic bodies.
            ctx.Query("pushed").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.Velocity, out var vCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var (lin, ang) = (vCol.Get(VelLinear, row), vCol.Get(VelAngular, row));
                    if (SameVec3(lin, tracked.Last.Linear) && SameVec3(ang, tracked.Last.Angular)) continue;
                    tracked.WroteVelocity(lin, ang);
                    pw.SetBodyVelocity(e, lin, ang);
                }
            });
            ctx.Query("pushed2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.Velocity2D, out var vCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var lin = new Vector3(vCol.Get(Vel2Linear, row), 0f);
                    var ang = new Vector3(0f, 0f, vCol.Get(Vel2Angular, row));
                    if (SameVec3(lin, tracked.Last.Linear) && SameVec3(ang, tracked.Last.Angular)) continue;
                    tracked.WroteVelocity(lin, ang);
                    pw.SetBodyVelocity(e, lin, ang);
                }
            });

            // Continuous external forces, which would add up while no step takes them.
            if (!s.IsWaiting) ctx.Query("forces").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalForce, out var fCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic || tracked.IsPlanar) continue;
                    var (f, t) = (fCol.Get(Force, row), fCol.Get(Torque, row));
                    if (f != Vector3.Zero || t != Vector3.Zero) pw.AddForce(e, f, t);
                }
            });
            if (!s.IsWaiting) ctx.Query("forces2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalForce2D, out var fCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var (f, t) = (fCol.Get(Force2, row), fCol.Get(Torque2, row));
                    if (f != Vector2.Zero || t != 0f) pw.AddForce(e, new Vector3(f, 0f), new Vector3(0f, 0f, t));
                }
            });

            if (!s.IsWaiting)
                foreach (var (body, force, torque) in s.Forces) pw.AddForce(body, force, torque);

            // One-shot external impulses (cleared after application).
            ctx.Query("impulses").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalImpulse, out var iCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic || tracked.IsPlanar) continue;
                    var (lin, ang) = (iCol.Get(ImpLinear, row), iCol.Get(ImpAngular, row));
                    if (lin == Vector3.Zero && ang == Vector3.Zero) continue;
                    pw.AddImpulse(e, lin, ang);
                    iCol.Set(ImpLinear, row, Vector3.Zero);
                    iCol.Set(ImpAngular, row, Vector3.Zero);
                }
            });
            ctx.Query("impulses2d").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(PhysicsComponents.ExternalImpulse2D, out var iCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    if (!s.Bodies.TryGetValue(e, out var tracked) || tracked.Kind != RigidBodyKind.Dynamic) continue;
                    var (lin, ang) = (iCol.Get(Imp2Linear, row), iCol.Get(Imp2Angular, row));
                    if (lin == Vector2.Zero && ang == 0f) continue;
                    pw.AddImpulse(e, new Vector3(lin, 0f), new Vector3(0f, 0f, ang));
                    iCol.Set(Imp2Linear, row, Vector2.Zero);
                    iCol.Set(Imp2Angular, row, 0f);
                }
            });

            // Kinematic movement drives velocity from previous pose toward current Transform.
            if (s.Kinematics.Count > 0)
            {
                var orderedKin = s.OrderedKinematics;
                orderedKin.Clear();
                orderedKin.AddRange(s.Kinematics);
                orderedKin.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
                foreach (var e in orderedKin)
                {
                    if (!s.Bodies.TryGetValue(e, out var tracked)) continue;
                    if (!poses.Locate(e, ref loc) || loc.Chunk is null || !loc.Chunk.TryGetColumn(CoreComponents.Transform, out var tfCol)) continue;
                    var (tr, rot) = (tfCol.Get(TfTranslation, loc.Row), tfCol.Get(TfRotation, loc.Row));
                    var pos = tracked.IsPlanar ? new Vector3(tr.X, tr.Y, 0f) : tr;
                    var q = tracked.IsPlanar
                        ? AboutZ(TransformMath.Angle2D(in rot))
                        : NormalizeOrIdentity(rot);
                    if (s.IsWaiting || s.Teleports.IsRequested(e))
                    {
                        pw.SetBodyPose(e, pos, q, activate: true);
                        pw.SetBodyVelocity(e, Vector3.Zero, Vector3.Zero);
                    }
                    else
                    {
                        pw.MoveKinematic(e, pos, q, dt);
                    }
                    tracked.WrotePose(tr, rot);
                }
            }

            // Reconcile joints in deterministic ascending Entity order.
            var jointRows = ctx.Query("jointRows");
            ctx.Query("changedJoints").ForEach((e, _) => s.TouchedJoints.Add(e));
            if (s.AnchorsChanged)
            {
                s.AnchorsChanged = false;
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
                        continue;
                    }
                    var jDesc = ReadJoint(je, jr, s.Bodies);
                    pw.UpsertJoint(je, in jDesc);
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
                        s.Teleports.ForgetCharacter(ce);
                        s.RefusedCharacters.Remove(ce);
                    }
                }
                s.TouchedCharacters.Clear();
            }

            chars3d.ForEachChunk((chunk, from, to) => PrepareCharacters(ctx.Logger, s, pw, chunk, from, to, false));
            chars2d.ForEachChunk((chunk, from, to) => PrepareCharacters(ctx.Logger, s, pw, chunk, from, to, true));

            s.Teleports.EndPrepare();
        });

    private static void PrepareCharacters(SystemLogger log, PhysicsSyncState s, PhysicsWorld pw, Chunk chunk, int from, int to, bool planar)
    {
        ComponentDefinition ccDef = planar ? PhysicsComponents.CharacterController2D : PhysicsComponents.CharacterController;
        ComponentDefinition cmDef = planar ? PhysicsComponents.CharacterMove2D : PhysicsComponents.CharacterMove;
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
                s.Teleports.ForgetCharacter(e);
                WarnOnce(log, s.RefusedCharacters, e, planar
                    ? "A CharacterController2D must be a root Entity; it gets no character in the Physics World."
                    : "A CharacterController must be a root Entity; it gets no character in the Physics World.");
                continue;
            }
            s.RefusedCharacters.Remove(e);
            if (s.LimpCharacters.Contains(e))
            {
                pw.RemoveCharacter(e);
                s.Teleports.ForgetCharacter(e);
                continue;
            }
            var tr = tfCol.Get(TfTranslation, row);
            var velocity = planar ? new Vector3(cmCol.Get(Cm2Velocity, row), 0f) : cmCol.Get(CmVelocity, row);
            var flags = (CharacterMoveFlags)cmCol.Get(planar ? Cm2Flags : CmFlags, row);
            var desc = ReadCharacterDesc(planar, ccCol, row);
            if (!planar && s.CharacterTravels.TryGetValue(e, out var travel))
            {
                var wanted = velocity * (1f - travel.Share) + travel.Velocity;
                // Without height in the clips, a jump and gravity stay as they are.
                velocity = travel.Height ? wanted : wanted with { Y = velocity.Y };
                if (travel.Height) flags |= CharacterMoveFlags.Jump;
            }
            if (s.Teleports.CharacterTeleports(e, tr, planar, (flags & CharacterMoveFlags.Teleport) != 0)) flags |= CharacterMoveFlags.Teleport;
            s.CharacterForces.TryGetValue(e, out var pushed);
            pw.UpsertCharacter(e, in desc, tr);
            pw.PrepareCharacter(e, new CharacterStepInput(
                tr,
                velocity,
                flags,
                desc.StepUpHeight,
                desc.StickToFloorDistance,
                desc.GravityScale,
                pushed.Acceleration,
                pushed.Drag));
        }
    }

    private static Entity[] InEntityOrder(IReadOnlyCollection<Entity> entities)
    {
        var ordered = entities.ToArray();
        Array.Sort(ordered, static (a, b) => a.Raw.CompareTo(b.Raw));
        return ordered;
    }

    private const string NoRoom = "there is no room";

    private static void WarnOnce(SystemLogger log, Dictionary<Entity, (string Reason, Vector3 Translation, Vector3 Scale)> refused, Entity entity, string reason, Vector3 translation = default, Vector3 scale = default)
    {
        var isKnown = refused.TryGetValue(entity, out var last) && last.Reason == reason;
        refused[entity] = (reason, translation, scale);
        if (!isKnown) log.Warn(reason);
    }

    /// <summary>Advances the active <see cref="PhysicsWorld"/> by <c>FixedTime.step</c>.</summary>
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
            if (!ctx.TryResource<PhysicsWorld>("physicsWorld", out var pw)) return;
            if (ctx.Resource<PhysicsSyncState>("state").IsWaiting) return;
            var dt = ctx.Resource<FixedTimeData>("fixed").Step;
            var steps = (int)Math.Max(1u, ctx.Resource<PhysicsSettings>("settings").CollisionSteps);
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
            if (s.IsWaiting || !ctx.TryResource<PhysicsWorld>("physicsWorld", out var pw)) return;
            var loc = new RowLocation();

            // Character states & transforms.
            s.CharacterResults.Clear();
            pw.CopyCharacterResults(s.CharacterResults);
            var chars3d = ctx.Query("chars");
            var chars2d = ctx.Query("chars2d");
            foreach (var cr in s.CharacterResults)
            {
                s.Teleports.WroteCharacter(cr.Entity, cr.Position);
                if (cr.IsPlanar)
                {
                    if (!chars2d.Locate(cr.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        tfCol.Set(TfTranslation, r, cr.Position with { Z = tfCol.Get(TfTranslation, r).Z });
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterState2D, out var csCol))
                    {
                        csCol.Set(Cs2GroundState, r, GroundStateWord(cr.GroundState));
                        csCol.Set(Cs2GroundNormal, r, cr.GroundNormal.AsVector2());
                        csCol.Set(Cs2GroundVelocity, r, cr.GroundVelocity.AsVector2());
                        csCol.Set(Cs2Velocity, r, cr.Velocity.AsVector2());
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterMove2D, out var cmCol))
                    {
                        cmCol.Set(Cm2Flags, r, 0u);
                    }
                }
                else
                {
                    if (!chars3d.Locate(cr.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        tfCol.Set(TfTranslation, r, cr.Position);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterState, out var csCol))
                    {
                        csCol.Set(CsGroundState, r, GroundStateWord(cr.GroundState));
                        csCol.Set(CsGroundNormal, r, cr.GroundNormal);
                        csCol.Set(CsGroundVelocity, r, cr.GroundVelocity);
                        csCol.Set(CsVelocity, r, cr.Velocity);
                    }
                    if (c.TryGetColumn(PhysicsComponents.CharacterMove, out var cmCol))
                    {
                        cmCol.Set(CmFlags, r, 0u);
                    }
                }
            }

            // Drain deterministic contact and sensor events.
            s.StartedEvents.Clear();
            s.EndedEvents.Clear();
            pw.DrainEvents(s.StartedEvents, s.EndedEvents);
            var collisionStarted = ctx.MessagesWriter("collisionStarted");
            var collisionEnded = ctx.MessagesWriter("collisionEnded");
            var sensorEntered = ctx.MessagesWriter("sensorEntered");
            var sensorExited = ctx.MessagesWriter("sensorExited");

            foreach (var ev in s.StartedEvents)
            {
                var flags = (uint)ev.Flags;
                collisionStarted.Write(PhysicsMessages.CollisionStarted, new CollisionStarted { A = ev.A, B = ev.B, Point = ev.Point, Normal = ev.Normal, Flags = flags });
                if (ev.IsSensor)
                    sensorEntered.Write(PhysicsMessages.SensorEntered, new SensorEntered { A = ev.A, B = ev.B, Sensor = ev.Sensor, Other = ev.Other, Point = ev.Point, Normal = ev.Normal, Flags = flags });
            }

            foreach (var ev in s.EndedEvents)
            {
                var flags = (uint)ev.Flags;
                collisionEnded.Write(PhysicsMessages.CollisionEnded, new CollisionEnded { A = ev.A, B = ev.B, Flags = flags });
                if (ev.IsSensor)
                    sensorExited.Write(PhysicsMessages.SensorExited, new SensorExited { A = ev.A, B = ev.B, Sensor = ev.Sensor, Other = ev.Other, Flags = flags });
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
                        var (tr, rot) = (tfCol.Get(TfTranslation, r), tfCol.Get(TfRotation, r));
                        if (snap.Kind == RigidBodyKind.Dynamic)
                        {
                            // 2D physics runs strictly at z = 0; preserve ECS Transform visual depth bit-for-bit.
                            var qz = snap.Rotation.Z;
                            var qw = snap.Rotation.W;
                            var qLen = MathF.Sqrt(qz * qz + qw * qw);
                            var nqz = qLen > 1e-8f ? qz / qLen : 0f;
                            var nqw = qLen > 1e-8f ? qw / qLen : 1f;
                            (tr, rot) = (snap.Position with { Z = tr.Z }, new Quaternion(0f, 0f, nqz, nqw));
                            tfCol.Set(TfTranslation, r, tr);
                            tfCol.Set(TfRotation, r, rot);
                        }
                        tracked.WrotePose(tr, rot);
                    }
                    if (c.TryGetColumn(PhysicsComponents.Velocity2D, out var vCol))
                    {
                        vCol.Set(Vel2Linear, r, snap.LinearVelocity.AsVector2());
                        vCol.Set(Vel2Angular, r, snap.AngularVelocity.Z);
                    }
                    tracked.WroteVelocity(
                        new Vector3(snap.LinearVelocity.X, snap.LinearVelocity.Y, 0f),
                        new Vector3(0f, 0f, snap.AngularVelocity.Z));
                }
                else
                {
                    if (snap.Kind == RigidBodyKind.Dynamic) tracked.WrotePose(snap.Position, snap.Rotation);
                    tracked.WroteVelocity(snap.LinearVelocity, snap.AngularVelocity);
                    // The Joint of a limp figure has no RigidBody.
                    if (!bodies3d.Locate(snap.Entity, ref loc) || loc.Chunk is null) continue;
                    var c = loc.Chunk;
                    var r = loc.Row;
                    if (snap.Kind == RigidBodyKind.Dynamic && c.TryGetColumn(CoreComponents.Transform, out var tfCol))
                    {
                        tfCol.Set(TfTranslation, r, snap.Position);
                        tfCol.Set(TfRotation, r, snap.Rotation);
                    }
                    if (c.TryGetColumn(PhysicsComponents.Velocity, out var vCol))
                    {
                        vCol.Set(VelLinear, r, snap.LinearVelocity);
                        vCol.Set(VelAngular, r, snap.AngularVelocity);
                    }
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
                    var entities = chunk.Entities;

                    for (var row = from; row < to; row++)
                    {
                        if (hasRb && rbCol.Get(RbKind, row) == (uint)RigidBodyKind.Static)
                            continue;

                        var (tTr, tRot) = (tfCol.Get(TfTranslation, row), tfCol.Get(TfRotation, row));
                        var (pPrevTr, pPrevRot) = (spCol.Get(SpPreviousTranslation, row), spCol.Get(SpPreviousRotation, row));
                        var (pTr, pRot) = (spCol.Get(SpTranslation, row), spCol.Get(SpRotation, row));

                        var atStep = SameVec3(tTr, pTr) && SameRotation(tRot, pRot);
                        var atRest = SameVec3(pPrevTr, pTr) && SameRotation(pPrevRot, pRot);
                        if (atRest && atStep) continue;

                        // A teleport starts interpolation at the new pose instead of sweeping from the old one.
                        var restart = pRot == Quaternion.Zero || s.Teleports.TeleportedThisStep(entities[row]);

                        if (!poses.Locate(entities[row], ref dstLoc) || dstLoc.Chunk is null ||
                            !dstLoc.Chunk.TryGetColumn(PhysicsComponents.StepPoses, out var dstCol))
                            continue;
                        dstCol.Set(SpPreviousTranslation, dstLoc.Row, restart ? tTr : pTr);
                        dstCol.Set(SpPreviousRotation, dstLoc.Row, restart ? tRot : pRot);
                        dstCol.Set(SpTranslation, dstLoc.Row, tTr);
                        dstCol.Set(SpRotation, dstLoc.Row, tRot);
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
            var time = ctx.Resource<FixedTimeData>("fixed");
            var alpha = time.Step > 0f ? time.Accumulator / time.Step : 0f;
            var hierarchy = ctx.Hierarchy;
            var globals = ctx.Query("globals");
            var dstLoc = new RowLocation();

            ctx.Query("bodies").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(CoreComponents.Transform, out var tfCol) ||
                    !chunk.TryGetColumn(PhysicsComponents.StepPoses, out var spCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;

                var gtFloats = gtCol.Floats;
                var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                Span<float> mat = stackalloc float[12];

                for (var row = from; row < to; row++)
                {
                    var (tTr, tRot) = (tfCol.Get(TfTranslation, row), tfCol.Get(TfRotation, row));
                    var (pTr, pRot) = (spCol.Get(SpTranslation, row), spCol.Get(SpRotation, row));

                    // Skip bodies never stepped or teleported since the latest physics step.
                    if (!SameVec3(tTr, pTr) || !SameRotation(tRot, pRot)) continue;

                    var tScale = tfCol.Get(TfScale, row);
                    var (pPrevTr, pPrevRot) = (spCol.Get(SpPreviousTranslation, row), spCol.Get(SpPreviousRotation, row));

                    Vector3 shownTr;
                    Quaternion shownRot;
                    if (SameVec3(pPrevTr, pTr) && SameRotation(pPrevRot, pRot))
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
                        shownRot = n > 1e-8f ? new Quaternion(rx / n, ry / n, rz / n, rw / n) : new Quaternion(0f, 0f, 0f, 1f);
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
