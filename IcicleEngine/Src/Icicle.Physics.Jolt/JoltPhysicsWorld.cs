using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Physics.Jolt;

/// <summary>Simulation world backed by Jolt Physics via <see cref="IJoltBridge"/> (native or browser WASM).</summary>
public sealed class JoltPhysicsWorld : IPhysicsWorld
{
    private readonly record struct JointStructuralKey(
        PhysicsJointKind Kind,
        ulong BodyARaw,
        ulong BodyBRaw,
        uint HandleA,
        uint HandleB,
        int AnchorAX, int AnchorAY, int AnchorAZ,
        int AnchorBX, int AnchorBY, int AnchorBZ,
        int AxisAX, int AxisAY, int AxisAZ,
        int AxisBX, int AxisBY, int AxisBZ,
        int MinLimit,
        int MaxLimit,
        int SpringFrequency,
        int SpringDamping,
        bool FixedToWorld);

    private sealed class JointEntry(uint handle, Entity bodyA, Entity bodyB, JointStructuralKey key, float motorTarget, float motorMaxForce, bool motorPositionMode)
    {
        public readonly uint Handle = handle;
        public readonly Entity BodyA = bodyA;
        public readonly Entity BodyB = bodyB;
        public readonly JointStructuralKey Key = key;
        public float MotorTarget = motorTarget;
        public float MotorMaxForce = motorMaxForce;
        public bool MotorPositionMode = motorPositionMode;
    }

    private readonly record struct CharacterStructuralKey(
        bool IsPlanar,
        int Radius,
        int HalfHeight,
        int MaxSlopeAngle,
        int Mass,
        int MaxStrength,
        uint LayerMembership,
        uint LayerFilter);

    private sealed class CharacterEntry(uint handle, bool isPlanar, CharacterStructuralKey key, Vector3 lastWrittenPos)
    {
        public readonly uint Handle = handle;
        public readonly bool IsPlanar = isPlanar;
        public readonly CharacterStructuralKey Key = key;
        public Vector3 LastWrittenPos = lastWrittenPos;
    }

    private readonly IJoltBridge _bridge;
    private readonly uint _world;
    private readonly int _maxBodies;
    private readonly int _substeps;

    private readonly Dictionary<Entity, uint> _bodies = [];
    private readonly Dictionary<uint, Entity> _entityByHandle = [];
    private readonly Dictionary<Entity, JointEntry> _joints = [];
    private readonly Dictionary<Entity, CharacterEntry> _characters = [];
    private readonly List<Entity> _deadJointScratch = [];

    private IjBodyState[] _bodyStateBuf = new IjBodyState[64];
    private IjCharacterResult[] _charResultBuf = new IjCharacterResult[16];
    private IjContactEvent[] _startedEventBuf = new IjContactEvent[32];
    private IjContactEndEvent[] _endedEventBuf = new IjContactEndEvent[32];
    private IjQueryHit[] _queryHitBuf = new IjQueryHit[32];
    private ulong[] _queryEntityBuf = new ulong[64];
    private ulong[] _excludeBuf = [];

    private bool _disposed;

    public JoltPhysicsWorld(PhysicsWorldOptions? options = null, IJoltBridge? bridge = null)
    {
        var opts = options ?? new PhysicsWorldOptions();
        _bridge = bridge ?? JoltPhysicsBackend.ResolveDefaultBridge();
        var abi = _bridge.Version();
        if (abi != JoltAbi.AbiVersion)
            throw new InvalidOperationException($"Unsupported icicle_jolt ABI version {abi}; expected {JoltAbi.AbiVersion}.");

        _maxBodies = Math.Max(1, opts.MaxBodies);
        _substeps = Math.Max(1, opts.Substeps);
        _world = _bridge.WorldCreate(
            (uint)_maxBodies,
            (uint)Math.Max(1, opts.MaxBodyPairs),
            (uint)Math.Max(1, opts.MaxContactConstraints),
            Math.Max(0, opts.WorkerThreads),
            (uint)Math.Max(1, opts.VelocityIterations),
            positionIterations: 2u);
        if (_world == 0u || _world == JoltAbi.InvalidHandle)
            throw new InvalidOperationException("Failed to create Jolt physics world.");

        if (_bridge.WorldGetStats(_world, out var stats))
        {
            Build = stats.IsMultithread != 0u ? "multithread" : "singlethread";
            WorkerThreads = (int)stats.WorkerThreads;
        }
        else
        {
            Build = opts.WorkerThreads > 0 ? "multithread" : "singlethread";
            WorkerThreads = Math.Max(0, opts.WorkerThreads);
        }
    }

    public string BackendId => JoltPhysicsPlugin.Name;
    public string Build { get; }
    public int WorkerThreads { get; }
    public int JointBuildCount { get; private set; }

    public Entity? EntityOf(uint handle) =>
        _entityByHandle.TryGetValue(handle, out var entity) ? entity : null;

    public void SetGravity(Vector3 gravity)
    {
        ThrowIfDisposed();
        if (!IsFinite(gravity)) return;
        _bridge.WorldSetGravity(_world, gravity.X, gravity.Y, gravity.Z);
    }

    public uint CreateBody(Entity entity, in RigidBodyDesc desc)
    {
        ThrowIfDisposed();
        if (_bodies.ContainsKey(entity)) DestroyBody(entity);
        if (_bodies.Count >= _maxBodies || !IsFinite(desc.Position))
            return PhysicsConstants.NoBodyHandle;

        ReadOnlySpan<float> hullVerts = default;
        uint hullVertCount = 0u;
        if (desc.IsPlanar)
        {
            if (desc.Shape2D.Kind == ColliderShape2DKind.Polygon)
            {
                if (!TryGetPolygon2D(desc.Shape2D.Vertices, out hullVerts, out hullVertCount))
                    return PhysicsConstants.NoBodyHandle;
            }
        }
        else if (desc.Shape3D.Kind == ColliderShapeKind.ConvexHull)
        {
            if (!TryGetHull3D(desc.Shape3D.Vertices, out hullVerts, out hullVertCount))
                return PhysicsConstants.NoBodyHandle;
        }

        var rot = NormalizeOrIdentity(desc.Rotation, desc.IsPlanar);
        var ijDesc = new IjBodyDesc
        {
            EntityRaw = entity.Raw,
            Kind = (uint)desc.Kind,
            IsPlanar = desc.IsPlanar ? 1u : 0u,
            BodyFlags = (uint)desc.Flags,
            ColliderFlags = (uint)desc.Surface.Flags,
            LayerMembership = desc.Surface.Layers.Membership,
            LayerFilter = desc.Surface.Layers.Filter,
            ShapeKind = desc.IsPlanar ? (uint)desc.Shape2D.Kind : (uint)desc.Shape3D.Kind,
            Mass = desc.Mass,
            Friction = desc.Surface.Friction,
            Restitution = desc.Surface.Restitution,
            Density = desc.Surface.Density,
            PositionX = desc.Position.X,
            PositionY = desc.Position.Y,
            PositionZ = desc.IsPlanar ? 0f : desc.Position.Z,
            RotationX = rot.X,
            RotationY = rot.Y,
            RotationZ = rot.Z,
            RotationW = rot.W,
            LinearVelocityX = desc.LinearVelocity.X,
            LinearVelocityY = desc.LinearVelocity.Y,
            LinearVelocityZ = desc.IsPlanar ? 0f : desc.LinearVelocity.Z,
            AngularVelocityX = desc.IsPlanar ? 0f : desc.AngularVelocity.X,
            AngularVelocityY = desc.IsPlanar ? 0f : desc.AngularVelocity.Y,
            AngularVelocityZ = desc.AngularVelocity.Z,
            HalfExtentsX = desc.IsPlanar ? desc.Shape2D.HalfExtents.X : desc.Shape3D.HalfExtents.X,
            HalfExtentsY = desc.IsPlanar ? desc.Shape2D.HalfExtents.Y : desc.Shape3D.HalfExtents.Y,
            HalfExtentsZ = desc.IsPlanar ? PhysicsConstants.PlanarHalfDepth : desc.Shape3D.HalfExtents.Z,
            Radius = desc.IsPlanar ? desc.Shape2D.Radius : desc.Shape3D.Radius,
            HalfHeight = desc.IsPlanar ? desc.Shape2D.HalfHeight : desc.Shape3D.HalfHeight,
            Dynamic = ToIjDynamicProps(desc.Dynamic),
        };

        var handle = _bridge.BodyCreate(_world, in ijDesc, hullVerts, hullVertCount);
        if (handle == 0u || handle == JoltAbi.InvalidHandle)
            return PhysicsConstants.NoBodyHandle;

        _bodies[entity] = handle;
        _entityByHandle[handle] = entity;
        return handle;
    }

    public void DestroyBody(Entity entity)
    {
        if (_disposed || !_bodies.Remove(entity, out var handle)) return;
        _entityByHandle.Remove(handle);

        // Native ij_body_destroy removes attached constraints; drop mirrored local entries without double-destroying.
        if (_joints.Count > 0)
        {
            _deadJointScratch.Clear();
            foreach (var (je, entry) in _joints)
            {
                if (entry.BodyA == entity || entry.BodyB == entity)
                    _deadJointScratch.Add(je);
            }
            for (var i = 0; i < _deadJointScratch.Count; i++)
                _joints.Remove(_deadJointScratch[i]);
            _deadJointScratch.Clear();
        }

        _bridge.BodyDestroy(_world, handle);
    }

    public bool HasBody(Entity entity, out uint handle)
    {
        if (_bodies.TryGetValue(entity, out handle))
            return true;
        handle = PhysicsConstants.NoBodyHandle;
        return false;
    }

    public void SetBodyPose(Entity entity, Vector3 position, Quaternion rotation, bool activate)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle) || !IsFinite(position)) return;
        var q = NormalizeOrIdentity(rotation, planar: false);
        _bridge.BodySetPose(_world, handle, position.X, position.Y, position.Z, q.X, q.Y, q.Z, q.W, activate ? 1u : 0u);
    }

    public void SetBodyVelocity(Entity entity, Vector3 linear, Vector3 angular, bool activate = true)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle) || !IsFinite(linear) || !IsFinite(angular)) return;
        _bridge.BodySetVelocity(_world, handle, linear.X, linear.Y, linear.Z, angular.X, angular.Y, angular.Z, activate ? 1u : 0u);
    }

    public void MoveKinematic(Entity entity, Vector3 targetPosition, Quaternion targetRotation, float dt)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle) || !IsFinite(targetPosition) || !float.IsFinite(dt) || dt <= 0f) return;
        var q = NormalizeOrIdentity(targetRotation, planar: false);
        _bridge.BodyMoveKinematic(_world, handle, targetPosition.X, targetPosition.Y, targetPosition.Z, q.X, q.Y, q.Z, q.W, dt);
    }

    public void AddForce(Entity entity, Vector3 force, Vector3 torque)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle) || !IsFinite(force) || !IsFinite(torque)) return;
        _bridge.BodyAddForce(_world, handle, force.X, force.Y, force.Z, torque.X, torque.Y, torque.Z);
    }

    public void AddImpulse(Entity entity, Vector3 linearImpulse, Vector3 angularImpulse)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle) || !IsFinite(linearImpulse) || !IsFinite(angularImpulse)) return;
        _bridge.BodyAddImpulse(_world, handle, linearImpulse.X, linearImpulse.Y, linearImpulse.Z, angularImpulse.X, angularImpulse.Y, angularImpulse.Z);
    }

    public void SetBodyDynamicProperties(Entity entity, in BodyDynamicProperties properties)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle)) return;
        var props = ToIjDynamicProps(in properties);
        _bridge.BodySetDynamicProps(_world, handle, in props);
    }

    public bool UpsertJoint(Entity jointEntity, in JointDesc desc)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(desc.BodyB, out var handleB))
        {
            RemoveJoint(jointEntity);
            return false;
        }

        var handleA = JoltAbi.InvalidHandle;
        var bodyA = Entity.None;
        if (!desc.FixedToWorld)
        {
            if (desc.BodyA == desc.BodyB || !_bodies.TryGetValue(desc.BodyA, out handleA))
            {
                RemoveJoint(jointEntity);
                return false;
            }
            bodyA = desc.BodyA;
        }

        var key = new JointStructuralKey(
            desc.Kind,
            bodyA.Raw,
            desc.BodyB.Raw,
            handleA,
            handleB,
            Bits(desc.AnchorA.X), Bits(desc.AnchorA.Y), Bits(desc.AnchorA.Z),
            Bits(desc.AnchorB.X), Bits(desc.AnchorB.Y), Bits(desc.AnchorB.Z),
            Bits(desc.AxisA.X), Bits(desc.AxisA.Y), Bits(desc.AxisA.Z),
            Bits(desc.AxisB.X), Bits(desc.AxisB.Y), Bits(desc.AxisB.Z),
            Bits(desc.MinLimit),
            Bits(desc.MaxLimit),
            Bits(desc.SpringFrequency),
            Bits(desc.SpringDamping),
            desc.FixedToWorld);

        if (_joints.TryGetValue(jointEntity, out var existing) && existing.Key == key)
        {
            var posMode = desc.MotorPositionMode;
            if (Bits(existing.MotorTarget) != Bits(desc.MotorTarget) ||
                Bits(existing.MotorMaxForce) != Bits(desc.MotorMaxForce) ||
                existing.MotorPositionMode != posMode)
            {
                if (desc.Kind is PhysicsJointKind.Hinge or PhysicsJointKind.Slider)
                    _bridge.JointUpdateMotor(_world, existing.Handle, desc.MotorTarget, desc.MotorMaxForce, posMode ? 1u : 0u);
                existing.MotorTarget = desc.MotorTarget;
                existing.MotorMaxForce = desc.MotorMaxForce;
                existing.MotorPositionMode = posMode;
            }
            return true;
        }

        RemoveJoint(jointEntity);

        var ijDesc = new IjJointDesc
        {
            Kind = (uint)desc.Kind,
            Flags = (uint)desc.Flags,
            BodyAHandle = handleA,
            BodyBHandle = handleB,
            AnchorAX = desc.AnchorA.X,
            AnchorAY = desc.AnchorA.Y,
            AnchorAZ = desc.AnchorA.Z,
            AnchorBX = desc.AnchorB.X,
            AnchorBY = desc.AnchorB.Y,
            AnchorBZ = desc.AnchorB.Z,
            AxisAX = desc.AxisA.X,
            AxisAY = desc.AxisA.Y,
            AxisAZ = desc.AxisA.Z,
            AxisBX = desc.AxisB.X,
            AxisBY = desc.AxisB.Y,
            AxisBZ = desc.AxisB.Z,
            MinLimit = desc.MinLimit,
            MaxLimit = desc.MaxLimit,
            MotorTarget = desc.MotorTarget,
            MotorMaxForce = desc.MotorMaxForce,
            SpringFrequency = desc.SpringFrequency,
            SpringDamping = desc.SpringDamping,
        };

        var jh = _bridge.JointCreate(_world, in ijDesc);
        if (jh == 0u || jh == JoltAbi.InvalidHandle)
            return false;

        _joints[jointEntity] = new JointEntry(jh, bodyA, desc.BodyB, key, desc.MotorTarget, desc.MotorMaxForce, desc.MotorPositionMode);
        JointBuildCount++;
        return true;
    }

    public void RemoveJoint(Entity jointEntity)
    {
        if (_disposed || !_joints.Remove(jointEntity, out var entry)) return;
        _bridge.JointDestroy(_world, entry.Handle);
    }

    public void UpsertCharacter(Entity entity, in CharacterDesc desc, Vector3 initialPosition)
    {
        ThrowIfDisposed();
        var key = new CharacterStructuralKey(
            desc.IsPlanar,
            Bits(desc.Radius),
            Bits(desc.HalfHeight),
            Bits(desc.MaxSlopeAngle),
            Bits(desc.Mass),
            Bits(desc.MaxStrength),
            desc.Layers.Membership,
            desc.Layers.Filter);

        if (_characters.TryGetValue(entity, out var existing))
        {
            if (existing.Key == key) return;
            _bridge.CharacterDestroy(_world, existing.Handle);
            _characters.Remove(entity);
        }

        var effPos = desc.IsPlanar ? new Vector3(initialPosition.X, initialPosition.Y, 0f) : initialPosition;
        var ijDesc = new IjCharacterDesc
        {
            EntityRaw = entity.Raw,
            IsPlanar = desc.IsPlanar ? 1u : 0u,
            LayerMembership = desc.Layers.Membership,
            LayerFilter = desc.Layers.Filter,
            Radius = desc.Radius,
            HalfHeight = desc.HalfHeight,
            MaxSlopeAngle = desc.MaxSlopeAngle,
            StepUpHeight = desc.StepUpHeight,
            StickToFloorDistance = desc.StickToFloorDistance,
            Mass = desc.Mass,
            MaxStrength = desc.MaxStrength,
            GravityScale = desc.GravityScale,
        };

        var ch = _bridge.CharacterCreate(_world, in ijDesc, effPos.X, effPos.Y, effPos.Z);
        if (ch == 0u || ch == JoltAbi.InvalidHandle) return;
        _characters[entity] = new CharacterEntry(ch, desc.IsPlanar, key, effPos);
    }

    public void RemoveCharacter(Entity entity)
    {
        if (_disposed || !_characters.Remove(entity, out var entry)) return;
        _bridge.CharacterDestroy(_world, entry.Handle);
    }

    public void PrepareCharacter(Entity entity, in CharacterStepInput input)
    {
        ThrowIfDisposed();
        if (!_characters.TryGetValue(entity, out var entry)) return;

        var effPos = entry.IsPlanar ? new Vector3(input.Position.X, input.Position.Y, 0f) : input.Position;
        var flags = input.Flags;
        if ((flags & CharacterMoveFlags.Teleport) == 0 && IsFinite(effPos) &&
            (Bits(effPos.X) != Bits(entry.LastWrittenPos.X) ||
             Bits(effPos.Y) != Bits(entry.LastWrittenPos.Y) ||
             (!entry.IsPlanar && Bits(effPos.Z) != Bits(entry.LastWrittenPos.Z))))
        {
            flags |= CharacterMoveFlags.Teleport;
        }

        var ijInput = new IjCharacterInput
        {
            PositionX = effPos.X,
            PositionY = effPos.Y,
            PositionZ = effPos.Z,
            DesiredVelX = input.DesiredVelocity.X,
            DesiredVelY = input.DesiredVelocity.Y,
            DesiredVelZ = entry.IsPlanar ? 0f : input.DesiredVelocity.Z,
            Flags = (uint)flags,
            StepUpHeight = input.StepUpHeight,
            StickToFloorDistance = input.StickToFloorDistance,
            GravityScale = input.GravityScale,
        };
        _bridge.CharacterPrepare(_world, entry.Handle, in ijInput);
    }

    public void Step(float dt, int collisionSteps = 1)
    {
        ThrowIfDisposed();
        if (!float.IsFinite(dt) || dt <= 0f) return;
        var steps = Math.Max(1, collisionSteps) * _substeps;
        _bridge.WorldStep(_world, dt, steps);
    }

    public void CopyActiveBodyStates(List<BodyStateSnapshot> destination)
    {
        ThrowIfDisposed();
        var count = (int)_bridge.WorldCopyActiveStates(_world, _bodyStateBuf);
        if (count > _bodyStateBuf.Length)
        {
            _bodyStateBuf = new IjBodyState[NextCapacity(count)];
            count = (int)_bridge.WorldCopyActiveStates(_world, _bodyStateBuf);
        }
        var n = Math.Min(count, _bodyStateBuf.Length);
        for (var i = 0; i < n; i++)
        {
            ref readonly var s = ref _bodyStateBuf[i];
            destination.Add(new BodyStateSnapshot(
                new Entity(s.EntityRaw),
                s.Handle,
                s.IsPlanar != 0u,
                (RigidBodyKind)s.Kind,
                s.Sleeping != 0u,
                new Vector3(s.PositionX, s.PositionY, s.PositionZ),
                new Quaternion(s.RotationX, s.RotationY, s.RotationZ, s.RotationW),
                new Vector3(s.LinearVelocityX, s.LinearVelocityY, s.LinearVelocityZ),
                new Vector3(s.AngularVelocityX, s.AngularVelocityY, s.AngularVelocityZ)));
        }
    }

    public void CopyCharacterResults(List<CharacterStepResult> destination)
    {
        ThrowIfDisposed();
        if (_characters.Count == 0) return;
        var count = (int)_bridge.WorldCopyCharacterResults(_world, _charResultBuf);
        if (count > _charResultBuf.Length)
        {
            _charResultBuf = new IjCharacterResult[NextCapacity(count)];
            count = (int)_bridge.WorldCopyCharacterResults(_world, _charResultBuf);
        }
        var n = Math.Min(count, _charResultBuf.Length);
        for (var i = 0; i < n; i++)
        {
            ref readonly var r = ref _charResultBuf[i];
            var entity = new Entity(r.EntityRaw);
            var isPlanar = r.IsPlanar != 0u;
            var pos = new Vector3(r.PositionX, r.PositionY, isPlanar ? 0f : r.PositionZ);
            if (_characters.TryGetValue(entity, out var entry))
                entry.LastWrittenPos = pos;

            destination.Add(new CharacterStepResult(
                entity,
                isPlanar,
                pos,
                new Vector3(r.VelocityX, r.VelocityY, isPlanar ? 0f : r.VelocityZ),
                (CharacterGroundState)r.GroundState,
                new Vector3(r.GroundNormalX, r.GroundNormalY, isPlanar ? 0f : r.GroundNormalZ),
                new Vector3(r.GroundVelocityX, r.GroundVelocityY, isPlanar ? 0f : r.GroundVelocityZ)));
        }
    }

    public void DrainEvents(List<ContactEvent> started, List<ContactEndEvent> ended)
    {
        ThrowIfDisposed();
        _bridge.WorldGetEventCounts(_world, out var startedCount, out var endedCount);
        if (startedCount == 0u && endedCount == 0u) return;

        var ns = (int)startedCount;
        var ne = (int)endedCount;
        if (ns > _startedEventBuf.Length) _startedEventBuf = new IjContactEvent[NextCapacity(ns)];
        if (ne > _endedEventBuf.Length) _endedEventBuf = new IjContactEndEvent[NextCapacity(ne)];

        var sSpan = ns > 0 ? _startedEventBuf.AsSpan(0, ns) : Span<IjContactEvent>.Empty;
        var eSpan = ne > 0 ? _endedEventBuf.AsSpan(0, ne) : Span<IjContactEndEvent>.Empty;
        _bridge.WorldDrainEvents(_world, sSpan, eSpan);

        for (var i = 0; i < ns; i++)
        {
            ref readonly var ev = ref sSpan[i];
            started.Add(new ContactEvent(
                new Entity(ev.ARaw),
                new Entity(ev.BRaw),
                new Entity(ev.SensorRaw),
                new Entity(ev.OtherRaw),
                new Vector3(ev.PointX, ev.PointY, ev.PointZ),
                new Vector3(ev.NormalX, ev.NormalY, ev.NormalZ),
                (ColliderFlags)ev.Flags));
        }

        for (var i = 0; i < ne; i++)
        {
            ref readonly var ev = ref eSpan[i];
            ended.Add(new ContactEndEvent(
                new Entity(ev.ARaw),
                new Entity(ev.BRaw),
                new Entity(ev.SensorRaw),
                new Entity(ev.OtherRaw),
                (ColliderFlags)ev.Flags));
        }
    }

    public PhysicsBodyInfo? GetBody(Entity entity)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var handle)) return null;
        return _bridge.BodyGetInfo(_world, handle, out var s) ? ToBodyInfo(in s) : null;
    }

    public PhysicsBodyInfo[] GetBodies()
    {
        ThrowIfDisposed();
        if (_bodies.Count == 0) return [];
        var count = (int)_bridge.WorldCopyAllStates(_world, _bodyStateBuf);
        if (count > _bodyStateBuf.Length)
        {
            _bodyStateBuf = new IjBodyState[NextCapacity(count)];
            count = (int)_bridge.WorldCopyAllStates(_world, _bodyStateBuf);
        }
        var n = Math.Min(count, _bodyStateBuf.Length);
        var result = new PhysicsBodyInfo[n];
        for (var i = 0; i < n; i++)
            result[i] = ToBodyInfo(in _bodyStateBuf[i]);
        return result;
    }

    public PhysicsStats GetStats()
    {
        ThrowIfDisposed();
        _bridge.WorldGetStats(_world, out var st);
        return new PhysicsStats(
            Bodies: (int)st.Bodies,
            ActiveBodies: (int)st.ActiveBodies,
            Contacts: (int)st.Contacts,
            DroppedEvents: (int)st.DroppedEvents,
            HeapBytes: unchecked((long)st.HeapBytes),
            Build: st.IsMultithread != 0u ? "multithread" : "singlethread",
            WorkerThreads: (int)st.WorkerThreads,
            Characters: (int)st.Characters,
            Joints: (int)st.Joints);
    }

    public QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return RaycastCore(origin, direction, maxDistance, planar: false, filter);
    }

    public QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return RaycastAllCore(origin, direction, maxDistance, planar: false, filter);
    }

    public QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        if (!IsValidRay(pose.Translation, direction, maxDistance, planar: false)) return null;
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return null;

        ReadOnlySpan<float> hullVerts = default;
        uint hullCount = 0u;
        if (shape.Kind == ColliderShapeKind.ConvexHull && !TryGetHull3D(shape.Vertices, out hullVerts, out hullCount))
            return null;

        var rot = NormalizeOrIdentity(pose.Rotation, planar: false);
        var q = new IjShapeCastQuery
        {
            ShapeKind = (uint)shape.Kind,
            IsPlanar = 0u,
            Mask = mask,
            HalfExtentsX = shape.HalfExtents.X,
            HalfExtentsY = shape.HalfExtents.Y,
            HalfExtentsZ = shape.HalfExtents.Z,
            Radius = shape.Radius,
            HalfHeight = shape.HalfHeight,
            PositionX = pose.Translation.X,
            PositionY = pose.Translation.Y,
            PositionZ = pose.Translation.Z,
            RotationX = rot.X,
            RotationY = rot.Y,
            RotationZ = rot.Z,
            RotationW = rot.W,
            DirectionX = direction.X,
            DirectionY = direction.Y,
            DirectionZ = direction.Z,
            MaxDistance = maxDistance,
        };
        return _bridge.QueryShapeCast(_world, in q, hullVerts, hullCount, exclude, out var hit) ? ToQueryHit(in hit) : null;
    }

    public Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return CopyEntities(OverlapShapeCore(in shape, in pose, filter));
    }

    public int OverlapShape(in QueryShape shape, in QueryPose pose, List<Entity> destination, PhysicsQueryFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfDisposed();
        destination.Clear();
        var n = OverlapShapeCore(in shape, in pose, filter);
        if (n == 0) return 0;
        destination.EnsureCapacity(n);
        for (var i = 0; i < n; i++)
            destination.Add(new Entity(_queryEntityBuf[i]));
        return n;
    }

    private int OverlapShapeCore(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter)
    {
        if (!IsFinite(pose.Translation)) return 0;
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return 0;

        ReadOnlySpan<float> hullVerts = default;
        uint hullCount = 0u;
        if (shape.Kind == ColliderShapeKind.ConvexHull && !TryGetHull3D(shape.Vertices, out hullVerts, out hullCount))
            return 0;

        var rot = NormalizeOrIdentity(pose.Rotation, planar: false);
        var q = new IjOverlapShapeQuery
        {
            ShapeKind = (uint)shape.Kind,
            IsPlanar = 0u,
            Mask = mask,
            HalfExtentsX = shape.HalfExtents.X,
            HalfExtentsY = shape.HalfExtents.Y,
            HalfExtentsZ = shape.HalfExtents.Z,
            Radius = shape.Radius,
            HalfHeight = shape.HalfHeight,
            PositionX = pose.Translation.X,
            PositionY = pose.Translation.Y,
            PositionZ = pose.Translation.Z,
            RotationX = rot.X,
            RotationY = rot.Y,
            RotationZ = rot.Z,
            RotationW = rot.W,
        };
        var count = (int)_bridge.QueryOverlapShape(_world, in q, hullVerts, hullCount, exclude, _queryEntityBuf);
        if (count > _queryEntityBuf.Length)
        {
            _queryEntityBuf = new ulong[NextCapacity(count)];
            count = (int)_bridge.QueryOverlapShape(_world, in q, hullVerts, hullCount, exclude, _queryEntityBuf);
        }
        return Math.Min(count, _queryEntityBuf.Length);
    }

    public Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return OverlapPointCore(point, planar: false, filter);
    }

    public QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        var hit = RaycastCore(new Vector3(origin.X, origin.Y, 0f), new Vector3(direction.X, direction.Y, 0f), maxDistance, planar: true, filter);
        return hit.HasValue ? ToHit2D(hit.Value) : null;
    }

    public QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        var hits = RaycastAllCore(new Vector3(origin.X, origin.Y, 0f), new Vector3(direction.X, direction.Y, 0f), maxDistance, planar: true, filter);
        if (hits.Length == 0) return [];
        var result = new QueryHit2D[hits.Length];
        for (var i = 0; i < hits.Length; i++) result[i] = ToHit2D(hits[i]);
        return result;
    }

    public QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        var pos3 = new Vector3(pose.Translation.X, pose.Translation.Y, 0f);
        var dir3 = new Vector3(direction.X, direction.Y, 0f);
        if (!IsValidRay(pos3, dir3, maxDistance, planar: true)) return null;
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return null;

        ReadOnlySpan<float> hullVerts = default;
        uint hullCount = 0u;
        if (shape.Kind == ColliderShape2DKind.Polygon && !TryGetPolygon2D(shape.Vertices, out hullVerts, out hullCount))
            return null;

        var rot = PlanarRotation(pose.Angle);
        var q = new IjShapeCastQuery
        {
            ShapeKind = (uint)shape.Kind,
            IsPlanar = 1u,
            Mask = mask,
            HalfExtentsX = shape.HalfExtents.X,
            HalfExtentsY = shape.HalfExtents.Y,
            HalfExtentsZ = PhysicsConstants.PlanarHalfDepth,
            Radius = shape.Radius,
            HalfHeight = shape.HalfHeight,
            PositionX = pos3.X,
            PositionY = pos3.Y,
            PositionZ = 0f,
            RotationX = 0f,
            RotationY = 0f,
            RotationZ = rot.Z,
            RotationW = rot.W,
            DirectionX = dir3.X,
            DirectionY = dir3.Y,
            DirectionZ = 0f,
            MaxDistance = maxDistance,
        };
        return _bridge.QueryShapeCast(_world, in q, hullVerts, hullCount, exclude, out var hit) ? ToHit2D(ToQueryHit(in hit)) : null;
    }

    public Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        if (!float.IsFinite(pose.Translation.X) || !float.IsFinite(pose.Translation.Y)) return [];
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return [];

        ReadOnlySpan<float> hullVerts = default;
        uint hullCount = 0u;
        if (shape.Kind == ColliderShape2DKind.Polygon && !TryGetPolygon2D(shape.Vertices, out hullVerts, out hullCount))
            return [];

        var rot = PlanarRotation(pose.Angle);
        var q = new IjOverlapShapeQuery
        {
            ShapeKind = (uint)shape.Kind,
            IsPlanar = 1u,
            Mask = mask,
            HalfExtentsX = shape.HalfExtents.X,
            HalfExtentsY = shape.HalfExtents.Y,
            HalfExtentsZ = PhysicsConstants.PlanarHalfDepth,
            Radius = shape.Radius,
            HalfHeight = shape.HalfHeight,
            PositionX = pose.Translation.X,
            PositionY = pose.Translation.Y,
            PositionZ = 0f,
            RotationX = 0f,
            RotationY = 0f,
            RotationZ = rot.Z,
            RotationW = rot.W,
        };
        var count = (int)_bridge.QueryOverlapShape(_world, in q, hullVerts, hullCount, exclude, _queryEntityBuf);
        if (count > _queryEntityBuf.Length)
        {
            _queryEntityBuf = new ulong[NextCapacity(count)];
            count = (int)_bridge.QueryOverlapShape(_world, in q, hullVerts, hullCount, exclude, _queryEntityBuf);
        }
        return CopyEntities(count);
    }

    public Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return OverlapPointCore(new Vector3(point.X, point.Y, 0f), planar: true, filter);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _joints.Clear();
        _characters.Clear();
        _bodies.Clear();
        _entityByHandle.Clear();
        _deadJointScratch.Clear();
        _bridge.WorldDestroy(_world);
    }

    private QueryHit? RaycastCore(Vector3 origin, Vector3 direction, float maxDistance, bool planar, PhysicsQueryFilter? filter)
    {
        if (!IsValidRay(origin, direction, maxDistance, planar)) return null;
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return null;

        var q = new IjRayQuery
        {
            OriginX = origin.X,
            OriginY = origin.Y,
            OriginZ = planar ? 0f : origin.Z,
            DirectionX = direction.X,
            DirectionY = direction.Y,
            DirectionZ = planar ? 0f : direction.Z,
            MaxDistance = maxDistance,
            IsPlanar = planar ? 1u : 0u,
            Mask = mask,
            NearestOnly = 1u,
        };
        Span<IjQueryHit> single = stackalloc IjQueryHit[1];
        return _bridge.QueryRaycast(_world, in q, exclude, single) > 0u ? ToQueryHit(in single[0]) : null;
    }

    private QueryHit[] RaycastAllCore(Vector3 origin, Vector3 direction, float maxDistance, bool planar, PhysicsQueryFilter? filter)
    {
        if (!IsValidRay(origin, direction, maxDistance, planar)) return [];
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return [];

        var q = new IjRayQuery
        {
            OriginX = origin.X,
            OriginY = origin.Y,
            OriginZ = planar ? 0f : origin.Z,
            DirectionX = direction.X,
            DirectionY = direction.Y,
            DirectionZ = planar ? 0f : direction.Z,
            MaxDistance = maxDistance,
            IsPlanar = planar ? 1u : 0u,
            Mask = mask,
            NearestOnly = 0u,
        };
        var count = (int)_bridge.QueryRaycast(_world, in q, exclude, _queryHitBuf);
        if (count > _queryHitBuf.Length)
        {
            _queryHitBuf = new IjQueryHit[NextCapacity(count)];
            count = (int)_bridge.QueryRaycast(_world, in q, exclude, _queryHitBuf);
        }
        var n = Math.Min(count, _queryHitBuf.Length);
        if (n == 0) return [];
        var result = new QueryHit[n];
        for (var i = 0; i < n; i++)
            result[i] = ToQueryHit(in _queryHitBuf[i]);
        return result;
    }

    private Entity[] OverlapPointCore(Vector3 point, bool planar, PhysicsQueryFilter? filter)
    {
        if (!IsFinite(point)) return [];
        var mask = ResolveFilter(filter, out var exclude);
        if (mask == 0u) return [];

        var count = (int)_bridge.QueryOverlapPoint(_world, point.X, point.Y, planar ? 0f : point.Z, planar ? 1u : 0u, mask, exclude, _queryEntityBuf);
        if (count > _queryEntityBuf.Length)
        {
            _queryEntityBuf = new ulong[NextCapacity(count)];
            count = (int)_bridge.QueryOverlapPoint(_world, point.X, point.Y, planar ? 0f : point.Z, planar ? 1u : 0u, mask, exclude, _queryEntityBuf);
        }
        return CopyEntities(count);
    }

    private Entity[] CopyEntities(int count)
    {
        var n = Math.Min(count, _queryEntityBuf.Length);
        if (n == 0) return [];
        var result = new Entity[n];
        for (var i = 0; i < n; i++)
            result[i] = new Entity(_queryEntityBuf[i]);
        return result;
    }

    private uint ResolveFilter(PhysicsQueryFilter? filter, out ReadOnlySpan<ulong> exclude)
    {
        if (!filter.HasValue)
        {
            exclude = default;
            return PhysicsConstants.AllLayers;
        }
        var f = filter.Value;
        var list = f.Exclude;
        if (list is null || list.Count == 0)
        {
            exclude = default;
            return f.Mask;
        }
        if (list.Count > _excludeBuf.Length)
            _excludeBuf = new ulong[NextCapacity(list.Count)];
        for (var i = 0; i < list.Count; i++)
            _excludeBuf[i] = list[i].Raw;
        exclude = _excludeBuf.AsSpan(0, list.Count);
        return f.Mask;
    }

    private static IjDynamicProps ToIjDynamicProps(in BodyDynamicProperties p) => new()
    {
        GravityScale = p.GravityScale,
        LinearDamping = p.LinearDamping,
        AngularDamping = p.AngularDamping,
        OverrideGravity = p.OverrideGravity ? 1u : 0u,
        CustomGravityX = p.CustomGravity.X,
        CustomGravityY = p.CustomGravity.Y,
        CustomGravityZ = p.CustomGravity.Z,
        ExtraAccelX = p.ExtraAcceleration.X,
        ExtraAccelY = p.ExtraAcceleration.Y,
        ExtraAccelZ = p.ExtraAcceleration.Z,
    };

    private static PhysicsBodyInfo ToBodyInfo(in IjBodyState s) => new(
        new Entity(s.EntityRaw),
        s.Handle,
        s.Sleeping != 0u,
        s.Mass,
        new Vector3(s.PositionX, s.PositionY, s.PositionZ),
        new Quaternion(s.RotationX, s.RotationY, s.RotationZ, s.RotationW),
        new Vector3(s.LinearVelocityX, s.LinearVelocityY, s.LinearVelocityZ),
        new Vector3(s.AngularVelocityX, s.AngularVelocityY, s.AngularVelocityZ),
        s.IsPlanar != 0u,
        (RigidBodyKind)s.Kind);

    private static QueryHit ToQueryHit(in IjQueryHit h) => new(
        new Entity(h.EntityRaw),
        h.Distance,
        new Vector3(h.PointX, h.PointY, h.PointZ),
        new Vector3(h.NormalX, h.NormalY, h.NormalZ));

    private static QueryHit2D ToHit2D(in QueryHit h) => new(
        h.Entity,
        h.Distance,
        new Vector2(h.Point.X, h.Point.Y),
        new Vector2(h.Normal.X, h.Normal.Y));

    private static bool TryGetPolygon2D(Vector2[]? vertices, out ReadOnlySpan<float> floats, out uint count)
    {
        floats = default;
        count = 0u;
        if (vertices is null || vertices.Length < 3) return false;
        for (var i = 0; i < vertices.Length; i++)
        {
            if (!float.IsFinite(vertices[i].X) || !float.IsFinite(vertices[i].Y)) return false;
        }
        var p0 = vertices[0];
        var valid = false;
        for (var i = 1; i < vertices.Length && !valid; i++)
        {
            var a = vertices[i] - p0;
            for (var j = i + 1; j < vertices.Length; j++)
            {
                var b = vertices[j] - p0;
                if (MathF.Abs(a.X * b.Y - a.Y * b.X) > 1e-6f)
                {
                    valid = true;
                    break;
                }
            }
        }
        if (!valid) return false;
        floats = MemoryMarshal.Cast<Vector2, float>(vertices.AsSpan());
        count = (uint)vertices.Length;
        return true;
    }

    private static bool TryGetHull3D(Vector3[]? vertices, out ReadOnlySpan<float> floats, out uint count)
    {
        floats = default;
        count = 0u;
        if (vertices is null || vertices.Length < 4) return false;
        for (var i = 0; i < vertices.Length; i++)
        {
            if (!IsFinite(vertices[i])) return false;
        }
        var p0 = vertices[0];
        var valid = false;
        for (var i = 1; i < vertices.Length && !valid; i++)
        {
            var a = vertices[i] - p0;
            for (var j = i + 1; j < vertices.Length && !valid; j++)
            {
                var cross = Vector3.Cross(a, vertices[j] - p0);
                if (cross.LengthSquared() < 1e-10f) continue;
                for (var k = j + 1; k < vertices.Length; k++)
                {
                    if (MathF.Abs(Vector3.Dot(cross, vertices[k] - p0)) > 1e-7f)
                    {
                        valid = true;
                        break;
                    }
                }
            }
        }
        if (!valid) return false;
        floats = MemoryMarshal.Cast<Vector3, float>(vertices.AsSpan());
        count = (uint)vertices.Length;
        return true;
    }

    private static bool IsValidRay(Vector3 origin, Vector3 direction, float maxDistance, bool planar)
    {
        if (!IsFinite(origin) || !IsFinite(direction) || !float.IsFinite(maxDistance) || maxDistance <= 0f)
            return false;
        var lenSq = planar
            ? direction.X * direction.X + direction.Y * direction.Y
            : direction.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-16f;
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static Quaternion NormalizeOrIdentity(Quaternion q, bool planar)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            return Quaternion.Identity;
        if (planar)
        {
            var lenSq2 = q.Z * q.Z + q.W * q.W;
            if (lenSq2 < 1e-12f) return Quaternion.Identity;
            var inv2 = 1f / MathF.Sqrt(lenSq2);
            return new Quaternion(0f, 0f, q.Z * inv2, q.W * inv2);
        }
        var lenSq = q.LengthSquared();
        return lenSq >= 1e-12f ? q * (1f / MathF.Sqrt(lenSq)) : Quaternion.Identity;
    }

    private static Quaternion PlanarRotation(float angle) =>
        float.IsFinite(angle)
            ? new Quaternion(0f, 0f, MathF.Sin(angle * 0.5f), MathF.Cos(angle * 0.5f))
            : Quaternion.Identity;

    private static int Bits(float v) => BitConverter.SingleToInt32Bits(v);

    internal static int NextCapacity(int needed)
    {
        if (needed <= 16) return 16;
        if (needed > 0x4000_0000) return needed;
        var cap = 16;
        while (cap < needed) cap *= 2;
        return cap;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
