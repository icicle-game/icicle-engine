using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using BepuUtilities.Memory;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

internal readonly record struct BodyRecord(
    uint Handle,
    bool IsStatic,
    bool IsPlanar,
    RigidBodyKind Kind,
    BodyHandle BodyHandle,
    StaticHandle StaticHandle,
    TypedIndex ShapeIndex,
    Vector3 HullCenter,
    float Mass);

/// <summary>
/// Pure managed SIMD physics world backed by <c>BepuPhysics 2.5</c>.
/// Supports deterministic single-threaded execution (default) and optional multi-threaded execution via <see cref="ThreadDispatcher"/>.
/// </summary>
public sealed class BepuPhysicsWorld : IPhysicsWorld
{
    private readonly PhysicsWorldOptions _options;
    private readonly BufferPool _pool;
    private readonly ThreadDispatcher? _dispatcher;
    private readonly BepuSharedState _shared;
    private readonly Simulation _simulation;
    private readonly BodyHandle _worldAnchor;
    private readonly BepuJoints _joints;
    private readonly BepuCharacters _characters;

    private readonly Dictionary<Entity, BodyRecord> _bodies = [];
    private readonly Dictionary<uint, Entity> _entityByHandle = [];
    private readonly HashSet<Entity> _wasAwake = [];
    private readonly Dictionary<(ulong A, ulong B), ContactEndEvent> _activeContacts = [];
    private readonly List<ContactEvent> _pendingStarted = [];
    private readonly List<ContactEndEvent> _pendingEnded = [];
    private readonly List<Entity> _newlySleeping = [];
    private readonly List<CharacterStepResult> _characterResults = [];
    private readonly Dictionary<(ulong A, ulong B), RawContactRecord> _seenThisStep = [];
    private readonly HashSet<(uint, uint)> _seenBouncePairs = [];
    private readonly List<PendingBounce> _bounceScratch = [];
    private readonly List<(ulong A, ulong B)> _endedKeysScratch = [];

    private uint _nextHandle = 1u;
    private bool _disposed;

    public BepuPhysicsWorld(PhysicsWorldOptions? options = null)
    {
        _options = options ?? new PhysicsWorldOptions();
        _pool = new BufferPool();
        var workers = Math.Max(0, _options.WorkerThreads);
        if (workers > 0)
        {
            _dispatcher = new ThreadDispatcher(workers + 1);
            WorkerThreads = workers;
            Build = "multithread";
        }
        else
        {
            WorkerThreads = 0;
            Build = "singlethread";
        }

        _shared = new BepuSharedState(workers + 1);
        var solve = new SolveDescription(
            Math.Max(1, _options.VelocityIterations),
            Math.Max(1, _options.Substeps));
        _simulation = Simulation.Create(
            _pool,
            new BepuNarrowPhaseCallbacks(_shared),
            new BepuPoseIntegratorCallbacks(_shared),
            solve);

        // Hidden shapeless kinematic body used as anchor for fixed-to-world and static-attached constraints.
        _worldAnchor = _simulation.Bodies.Add(BodyDescription.CreateKinematic(
            RigidPose.Identity,
            default,
            new BodyActivityDescription(-1f)));
        _shared.EnsureBodyCapacity(_worldAnchor.Value);
        _shared.BodyMeta[_worldAnchor.Value] = default;
        _joints = new BepuJoints(this);
        _characters = new BepuCharacters(this);
    }

    public string BackendId => "icicle.physics.bepu";
    public string Build { get; }
    public int WorkerThreads { get; }
    public int JointBuildCount => _joints.BuildCount;
    public Simulation Simulation => _simulation;

    internal BufferPool Pool => _pool;
    internal BepuSharedState Shared => _shared;
    internal BodyHandle WorldAnchor => _worldAnchor;
    internal bool TryGetBodyRecord(Entity entity, out BodyRecord record) => _bodies.TryGetValue(entity, out record);

    public Entity? EntityOf(uint handle) =>
        _entityByHandle.TryGetValue(handle, out var entity) ? entity : null;

    public void SetGravity(Vector3 gravity)
    {
        ThrowIfDisposed();
        _shared.Gravity = gravity;
    }

    private uint AllocateHandle()
    {
        var h = _nextHandle++;
        if (h == PhysicsConstants.NoBodyHandle) h = _nextHandle++;
        return h;
    }

    public uint CreateBody(Entity entity, in RigidBodyDesc desc)
    {
        ThrowIfDisposed();
        if (_bodies.ContainsKey(entity)) DestroyBody(entity);
        if (_bodies.Count >= _options.MaxBodies) return PhysicsConstants.NoBodyHandle;

        if (!BepuShapes.TryAddBodyShape(in desc, _simulation.Shapes, _pool, out var shapeIndex, out var inertia, out var hullCenter, out var mass))
        {
            return PhysicsConstants.NoBodyHandle;
        }

        var rot = NormalizeOrIdentity(desc.Rotation);
        var pos = desc.IsPlanar ? new Vector3(desc.Position.X, desc.Position.Y, 0f) : desc.Position;
        var worldPos = pos + Vector3.Transform(hullCenter, rot);
        var pose = new RigidPose(worldPos, rot);
        var handle = AllocateHandle();

        if (desc.Kind == RigidBodyKind.Static)
        {
            var sh = _simulation.Statics.Add(new StaticDescription(pose, shapeIndex));
            _shared.EnsureStaticCapacity(sh.Value);
            _shared.StaticMeta[sh.Value] = new CollidableMeta
            {
                Active = true,
                Entity = entity,
                IsPlanar = desc.IsPlanar,
                Kind = RigidBodyKind.Static,
                Layers = desc.Surface.Layers,
                Friction = desc.Surface.Friction,
                Restitution = desc.Surface.Restitution,
                Flags = desc.Surface.Flags,
                Dynamic = desc.Dynamic,
                HullCenter = hullCenter,
                ShapeIndex = shapeIndex,
                ExternalHandle = handle,
                Mass = 0f,
            };
            _bodies[entity] = new BodyRecord(handle, true, desc.IsPlanar, RigidBodyKind.Static, default, sh, shapeIndex, hullCenter, 0f);
        }
        else
        {
            var detection = desc.ContinuousCollisionDetection
                ? ContinuousDetection.Continuous(1e-3f, 1e-3f)
                : ContinuousDetection.Discrete;
            var collidable = new CollidableDescription(shapeIndex, 0.1f, detection);
            var sleepThreshold = desc.AllowSleeping ? 0.01f : -1f;
            var activity = new BodyActivityDescription(sleepThreshold, 32);
            var linVel = desc.IsPlanar ? new Vector3(desc.LinearVelocity.X, desc.LinearVelocity.Y, 0f) : desc.LinearVelocity;
            var angVel = desc.IsPlanar ? new Vector3(0f, 0f, desc.AngularVelocity.Z) : desc.AngularVelocity;
            var vel = new BodyVelocity(linVel, angVel);

            var bodyDesc = desc.Kind == RigidBodyKind.Dynamic
                ? BodyDescription.CreateDynamic(pose, vel, inertia, collidable, activity)
                : BodyDescription.CreateKinematic(pose, vel, collidable, activity);

            var bh = _simulation.Bodies.Add(bodyDesc);
            _shared.EnsureBodyCapacity(bh.Value);
            _shared.BodyMeta[bh.Value] = new CollidableMeta
            {
                Active = true,
                Entity = entity,
                IsPlanar = desc.IsPlanar,
                Kind = desc.Kind,
                Layers = desc.Surface.Layers,
                Friction = desc.Surface.Friction,
                Restitution = desc.Surface.Restitution,
                Flags = desc.Surface.Flags,
                Dynamic = desc.Dynamic,
                HullCenter = hullCenter,
                ShapeIndex = shapeIndex,
                ExternalHandle = handle,
                Mass = desc.Kind == RigidBodyKind.Dynamic ? mass : 0f,
            };
            _bodies[entity] = new BodyRecord(handle, false, desc.IsPlanar, desc.Kind, bh, default, shapeIndex, hullCenter, desc.Kind == RigidBodyKind.Dynamic ? mass : 0f);
        }

        _entityByHandle[handle] = entity;
        return handle;
    }

    public void DestroyBody(Entity entity)
    {
        if (_disposed || !_bodies.Remove(entity, out var rec)) return;
        _joints.OnBodyRemoving(entity);
        _entityByHandle.Remove(rec.Handle);
        _wasAwake.Remove(entity);

        if (rec.IsStatic)
        {
            _shared.StaticMeta[rec.StaticHandle.Value] = default;
            _simulation.Statics.Remove(rec.StaticHandle);
        }
        else
        {
            _shared.BodyMeta[rec.BodyHandle.Value] = default;
            _simulation.Bodies.Remove(rec.BodyHandle);
        }

        _simulation.Shapes.RemoveAndDispose(rec.ShapeIndex, _pool);

        // Emit ended events immediately for any active pairs involving this removed entity.
        if (_activeContacts.Count > 0)
        {
            _endedKeysScratch.Clear();
            foreach (var (key, ev) in _activeContacts)
            {
                if (ev.A == entity || ev.B == entity)
                {
                    _endedKeysScratch.Add(key);
                    _pendingEnded.Add(ev);
                }
            }
            foreach (var k in _endedKeysScratch) _activeContacts.Remove(k);
        }
    }

    public bool HasBody(Entity entity, out uint handle)
    {
        if (_bodies.TryGetValue(entity, out var rec))
        {
            handle = rec.Handle;
            return true;
        }
        handle = PhysicsConstants.NoBodyHandle;
        return false;
    }

    public void SetBodyPose(Entity entity, Vector3 position, Quaternion rotation, bool activate)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec)) return;
        var q = NormalizeOrIdentity(rotation);
        var p = rec.IsPlanar ? new Vector3(position.X, position.Y, 0f) : position;
        var worldPos = p + Vector3.Transform(rec.HullCenter, q);

        if (rec.IsStatic)
        {
            var sRef = _simulation.Statics[rec.StaticHandle];
            sRef.Pose = new RigidPose(worldPos, q);
            sRef.UpdateBounds();
        }
        else
        {
            if (activate) _simulation.Awakener.AwakenBody(rec.BodyHandle);
            var bRef = _simulation.Bodies[rec.BodyHandle];
            bRef.Pose = new RigidPose(worldPos, q);
            bRef.UpdateBounds();
        }
    }

    public void SetBodyVelocity(Entity entity, Vector3 linear, Vector3 angular, bool activate = true)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec) || rec.IsStatic) return;
        if (activate) _simulation.Awakener.AwakenBody(rec.BodyHandle);
        var bRef = _simulation.Bodies[rec.BodyHandle];
        bRef.Velocity = rec.IsPlanar
            ? new BodyVelocity(new Vector3(linear.X, linear.Y, 0f), new Vector3(0f, 0f, angular.Z))
            : new BodyVelocity(linear, angular);
    }

    public void MoveKinematic(Entity entity, Vector3 targetPosition, Quaternion targetRotation, float dt)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec) || rec.Kind != RigidBodyKind.Kinematic || dt <= 0f) return;
        var bRef = _simulation.Bodies[rec.BodyHandle];
        var targetQ = NormalizeOrIdentity(targetRotation);
        var p = rec.IsPlanar ? new Vector3(targetPosition.X, targetPosition.Y, 0f) : targetPosition;
        var targetPos = p + Vector3.Transform(rec.HullCenter, targetQ);

        var deltaP = targetPos - bRef.Pose.Position;
        var linVel = deltaP / dt;

        var curQ = bRef.Pose.Orientation;
        var deltaQ = Quaternion.Multiply(targetQ, Quaternion.Conjugate(curQ));
        if (deltaQ.W < 0f) deltaQ = -deltaQ;
        var sinHalf = MathF.Sqrt(deltaQ.X * deltaQ.X + deltaQ.Y * deltaQ.Y + deltaQ.Z * deltaQ.Z);
        var angVel = Vector3.Zero;
        if (sinHalf > 1e-6f)
        {
            var angle = 2f * MathF.Atan2(sinHalf, deltaQ.W);
            angVel = new Vector3(deltaQ.X, deltaQ.Y, deltaQ.Z) * (angle / (sinHalf * dt));
        }

        if (rec.IsPlanar)
        {
            linVel.Z = 0f;
            angVel.X = 0f;
            angVel.Y = 0f;
        }

        if (linVel.LengthSquared() > 1e-10f || angVel.LengthSquared() > 1e-10f)
        {
            _simulation.Awakener.AwakenBody(rec.BodyHandle);
        }
        bRef.Velocity = new BodyVelocity(linVel, angVel);
    }

    public void AddForce(Entity entity, Vector3 force, Vector3 torque)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec) || rec.Kind != RigidBodyKind.Dynamic) return;
        // Forces queued here are integrated as impulse = F * dt inside Step if needed;
        // delegate directly via dynamic ExtraAcceleration? Better: accumulate per-step impulses via pending list.
        _pendingForces.Add((rec.BodyHandle, rec.IsPlanar ? new Vector3(force.X, force.Y, 0f) : force, rec.IsPlanar ? new Vector3(0f, 0f, torque.Z) : torque));
    }

    private readonly List<(BodyHandle Handle, Vector3 Force, Vector3 Torque)> _pendingForces = [];

    public void AddImpulse(Entity entity, Vector3 linearImpulse, Vector3 angularImpulse)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec) || rec.Kind != RigidBodyKind.Dynamic) return;
        _simulation.Awakener.AwakenBody(rec.BodyHandle);
        var bRef = _simulation.Bodies[rec.BodyHandle];
        var lin = rec.IsPlanar ? new Vector3(linearImpulse.X, linearImpulse.Y, 0f) : linearImpulse;
        var ang = rec.IsPlanar ? new Vector3(0f, 0f, angularImpulse.Z) : angularImpulse;
        if (lin != Vector3.Zero) bRef.ApplyLinearImpulse(lin);
        if (ang != Vector3.Zero) bRef.ApplyAngularImpulse(ang);
    }

    public void SetBodyDynamicProperties(Entity entity, in BodyDynamicProperties properties)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec) || rec.IsStatic) return;
        ref var meta = ref _shared.BodyMeta[rec.BodyHandle.Value];
        meta.Dynamic = properties;
        if (rec.Kind == RigidBodyKind.Dynamic && !_simulation.Bodies[rec.BodyHandle].Awake)
        {
            _simulation.Awakener.AwakenBody(rec.BodyHandle);
        }
    }

    public bool UpsertJoint(Entity jointEntity, in JointDesc desc)
    {
        ThrowIfDisposed();
        return _joints.Upsert(jointEntity, in desc);
    }

    public void RemoveJoint(Entity jointEntity)
    {
        if (!_disposed) _joints.Remove(jointEntity);
    }

    public void UpsertCharacter(Entity entity, in CharacterDesc desc, Vector3 initialPosition)
    {
        ThrowIfDisposed();
        _characters.Upsert(entity, in desc, initialPosition);
    }

    public void RemoveCharacter(Entity entity)
    {
        if (!_disposed) _characters.Remove(entity);
    }

    public void PrepareCharacter(Entity entity, in CharacterStepInput input)
    {
        ThrowIfDisposed();
        _characters.Prepare(entity, in input);
    }

    public void Step(float dt, int collisionSteps = 1)
    {
        ThrowIfDisposed();
        if (dt <= 0f || !float.IsFinite(dt)) return;
        var steps = Math.Max(1, collisionSteps);
        var subDt = dt / steps;

        // Snapshot currently awake bodies so bodies that go to sleep during Timestep are still written back.
        _wasAwake.Clear();
        var activeBefore = _simulation.Bodies.ActiveSet;
        for (var i = 0; i < activeBefore.Count; i++)
        {
            var bh = activeBefore.IndexToHandle[i].Value;
            if ((uint)bh < (uint)_shared.BodyMeta.Length && _shared.BodyMeta[bh].Active)
            {
                _wasAwake.Add(_shared.BodyMeta[bh].Entity);
            }
        }

        // Apply queued continuous forces as impulses (F * dt) across substeps.
        if (_pendingForces.Count > 0)
        {
            foreach (var (bh, f, t) in _pendingForces)
            {
                if (!_simulation.Bodies.BodyExists(bh)) continue;
                _simulation.Awakener.AwakenBody(bh);
                var bRef = _simulation.Bodies[bh];
                if (f != Vector3.Zero) bRef.ApplyLinearImpulse(f * dt);
                if (t != Vector3.Zero) bRef.ApplyAngularImpulse(t * dt);
            }
            _pendingForces.Clear();
        }

        _characters.Step(dt, _shared.Gravity, _characterResults);

        _shared.ClearWorkerScratch();
        _seenThisStep.Clear();

        _shared.SubstepDt = subDt;
        for (var s = 0; s < steps; s++)
        {
            _shared.ClearWorkerScratch();
            _simulation.Timestep(subDt, _dispatcher);
            ApplyRestitutionRebounds();
            ClampPlanarBodies();
            MergeWorkerContacts(_seenThisStep);
        }

        ReconcileContacts(_seenThisStep);

        _newlySleeping.Clear();
        foreach (var e in _wasAwake)
        {
            if (_bodies.TryGetValue(e, out var rec) && !rec.IsStatic && !_simulation.Bodies[rec.BodyHandle].Awake)
            {
                _newlySleeping.Add(e);
            }
        }
    }

    private void ApplyRestitutionRebounds()
    {
        var list = _bounceScratch;
        list.Clear();
        foreach (var bucket in _shared.WorkerBounces) list.AddRange(bucket);
        if (list.Count == 0) return;

        var seenPairs = _seenBouncePairs;
        seenPairs.Clear();

        // Sort deterministically by raw packed CollidableReference values for multithread reproducibility.
        list.Sort(static (x, y) =>
        {
            var c = x.A.Packed.CompareTo(y.A.Packed);
            if (c != 0) return c;
            c = x.B.Packed.CompareTo(y.B.Packed);
            return c != 0 ? c : y.ClosingSpeed.CompareTo(x.ClosingSpeed);
        });

        foreach (var b in list)
        {
            var lo = Math.Min(b.A.Packed, b.B.Packed);
            var hi = Math.Max(b.A.Packed, b.B.Packed);
            if (!seenPairs.Add((lo, hi))) continue;

            var dynA = b.A.Mobility == CollidableMobility.Dynamic;
            var dynB = b.B.Mobility == CollidableMobility.Dynamic;
            if (!dynA && !dynB) continue;

            var invMassA = dynA ? _simulation.Bodies[b.A.BodyHandle].LocalInertia.InverseMass : 0f;
            var invMassB = dynB ? _simulation.Bodies[b.B.BodyHandle].LocalInertia.InverseMass : 0f;
            var denom = invMassA + invMassB;
            if (denom <= 0f) continue;

            var vA = dynA ? _simulation.Bodies[b.A.BodyHandle].Velocity.Linear : _shared.GetCollidableLinearVelocity(b.A);
            var vB = dynB ? _simulation.Bodies[b.B.BodyHandle].Velocity.Linear : _shared.GetCollidableLinearVelocity(b.B);
            var currentSep = Vector3.Dot(vA - vB, b.NormalBToA);
            // Only rebound if the solver applied a resisting impulse during this substep (closing speed dropped).
            if (currentSep <= -b.ClosingSpeed + 0.25f) continue;
            var targetSep = b.Restitution * b.ClosingSpeed;
            var delta = targetSep - currentSep;
            if (delta <= 0.01f) continue;

            var impulseMag = delta / denom;
            var impulse = b.NormalBToA * impulseMag;
            if (dynA)
            {
                var refA = _simulation.Bodies[b.A.BodyHandle];
                refA.Velocity.Linear += impulse * invMassA;
            }
            if (dynB)
            {
                var refB = _simulation.Bodies[b.B.BodyHandle];
                refB.Velocity.Linear -= impulse * invMassB;
            }
        }
    }

    private void ClampPlanarBodies()
    {
        var active = _simulation.Bodies.ActiveSet;
        for (var i = 0; i < active.Count; i++)
        {
            var bh = active.IndexToHandle[i];
            if ((uint)bh.Value >= (uint)_shared.BodyMeta.Length) continue;
            ref readonly var meta = ref _shared.BodyMeta[bh.Value];
            if (!meta.Active || !meta.IsPlanar || meta.Kind != RigidBodyKind.Dynamic) continue;

            var bRef = _simulation.Bodies[bh];
            var p = bRef.Pose.Position;
            var q = bRef.Pose.Orientation;
            var len = MathF.Sqrt(q.Z * q.Z + q.W * q.W);
            var planarQ = len > 1e-8f ? new Quaternion(0f, 0f, q.Z / len, q.W / len) : Quaternion.Identity;
            bRef.Pose = new RigidPose(new Vector3(p.X, p.Y, 0f), planarQ);
            var v = bRef.Velocity;
            bRef.Velocity = new BodyVelocity(new Vector3(v.Linear.X, v.Linear.Y, 0f), new Vector3(0f, 0f, v.Angular.Z));
        }
    }

    private void MergeWorkerContacts(Dictionary<(ulong A, ulong B), RawContactRecord> seen)
    {
        foreach (var bucket in _shared.WorkerContacts)
        {
            foreach (var rec in bucket)
            {
                var key = (rec.A.Raw, rec.B.Raw);
                if (!seen.TryGetValue(key, out var existing) || rec.Depth > existing.Depth)
                {
                    seen[key] = rec;
                }
            }
        }
    }

    private bool IsBodyAwake(Entity entity) =>
        _bodies.TryGetValue(entity, out var rec) && !rec.IsStatic && _simulation.Bodies[rec.BodyHandle].Awake;

    private void ReconcileContacts(Dictionary<(ulong A, ulong B), RawContactRecord> seen)
    {
        foreach (var (key, rec) in seen)
        {
            if (!_activeContacts.ContainsKey(key))
            {
                _activeContacts[key] = new ContactEndEvent(rec.A, rec.B, rec.Sensor, rec.Other, rec.Flags);
                _pendingStarted.Add(new ContactEvent(rec.A, rec.B, rec.Sensor, rec.Other, rec.Point, rec.Normal, rec.Flags));
            }
        }

        if (_activeContacts.Count > 0)
        {
            _endedKeysScratch.Clear();
            foreach (var (key, ev) in _activeContacts)
            {
                if (seen.ContainsKey(key)) continue;
                var aliveA = _bodies.ContainsKey(ev.A);
                var aliveB = _bodies.ContainsKey(ev.B);
                // Preserve sleeping resting pairs until either body wakes or is destroyed.
                if (aliveA && aliveB && !IsBodyAwake(ev.A) && !IsBodyAwake(ev.B)) continue;
                _endedKeysScratch.Add(key);
                _pendingEnded.Add(ev);
            }
            for (var i = 0; i < _endedKeysScratch.Count; i++)
            {
                _activeContacts.Remove(_endedKeysScratch[i]);
            }
        }
    }

    public void CopyActiveBodyStates(List<BodyStateSnapshot> destination)
    {
        ThrowIfDisposed();
        var active = _simulation.Bodies.ActiveSet;
        for (var i = 0; i < active.Count; i++)
        {
            var bh = active.IndexToHandle[i];
            if ((uint)bh.Value >= (uint)_shared.BodyMeta.Length) continue;
            ref readonly var meta = ref _shared.BodyMeta[bh.Value];
            if (!meta.Active) continue;
            var bRef = _simulation.Bodies[bh];
            var originPos = bRef.Pose.Position - Vector3.Transform(meta.HullCenter, bRef.Pose.Orientation);
            if (meta.IsPlanar) originPos.Z = 0f;
            destination.Add(new BodyStateSnapshot(
                meta.Entity, meta.ExternalHandle, meta.IsPlanar, meta.Kind,
                false, originPos, bRef.Pose.Orientation, bRef.Velocity.Linear, bRef.Velocity.Angular));
        }

        foreach (var e in _newlySleeping)
        {
            if (!_bodies.TryGetValue(e, out var rec) || rec.IsStatic) continue;
            var bRef = _simulation.Bodies[rec.BodyHandle];
            if (bRef.Awake) continue;
            var originPos = bRef.Pose.Position - Vector3.Transform(rec.HullCenter, bRef.Pose.Orientation);
            if (rec.IsPlanar) originPos.Z = 0f;
            destination.Add(new BodyStateSnapshot(
                e, rec.Handle, rec.IsPlanar, rec.Kind,
                true, originPos, bRef.Pose.Orientation, bRef.Velocity.Linear, bRef.Velocity.Angular));
        }

        destination.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));
    }

    public void CopyCharacterResults(List<CharacterStepResult> destination) =>
        destination.AddRange(_characterResults);

    public void DrainEvents(List<ContactEvent> started, List<ContactEndEvent> ended)
    {
        if (_pendingStarted.Count > 0)
        {
            _pendingStarted.Sort(static (x, y) =>
            {
                var c = x.A.Raw.CompareTo(y.A.Raw);
                return c != 0 ? c : x.B.Raw.CompareTo(y.B.Raw);
            });
            started.AddRange(_pendingStarted);
            _pendingStarted.Clear();
        }
        if (_pendingEnded.Count > 0)
        {
            _pendingEnded.Sort(static (x, y) =>
            {
                var c = x.A.Raw.CompareTo(y.A.Raw);
                return c != 0 ? c : x.B.Raw.CompareTo(y.B.Raw);
            });
            ended.AddRange(_pendingEnded);
            _pendingEnded.Clear();
        }
    }

    public PhysicsBodyInfo? GetBody(Entity entity)
    {
        ThrowIfDisposed();
        if (!_bodies.TryGetValue(entity, out var rec)) return null;
        if (rec.IsStatic)
        {
            var sRef = _simulation.Statics[rec.StaticHandle];
            var pos = sRef.Pose.Position - Vector3.Transform(rec.HullCenter, sRef.Pose.Orientation);
            if (rec.IsPlanar) pos.Z = 0f;
            return new PhysicsBodyInfo(entity, rec.Handle, true, 0f, pos, sRef.Pose.Orientation, Vector3.Zero, Vector3.Zero, rec.IsPlanar, rec.Kind);
        }
        else
        {
            var bRef = _simulation.Bodies[rec.BodyHandle];
            var pos = bRef.Pose.Position - Vector3.Transform(rec.HullCenter, bRef.Pose.Orientation);
            if (rec.IsPlanar) pos.Z = 0f;
            return new PhysicsBodyInfo(entity, rec.Handle, !bRef.Awake, rec.Mass, pos, bRef.Pose.Orientation, bRef.Velocity.Linear, bRef.Velocity.Angular, rec.IsPlanar, rec.Kind);
        }
    }

    public PhysicsBodyInfo[] GetBodies()
    {
        ThrowIfDisposed();
        var list = new List<PhysicsBodyInfo>(_bodies.Count);
        foreach (var entity in _bodies.Keys)
        {
            var info = GetBody(entity);
            if (info.HasValue) list.Add(info.Value);
        }
        list.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));
        return [.. list];
    }

    public PhysicsStats GetStats()
    {
        ThrowIfDisposed();
        var activeCount = 0;
        var active = _simulation.Bodies.ActiveSet;
        for (var i = 0; i < active.Count; i++)
        {
            var bh = active.IndexToHandle[i].Value;
            if ((uint)bh < (uint)_shared.BodyMeta.Length && _shared.BodyMeta[bh].Active) activeCount++;
        }
        return new PhysicsStats(
            Bodies: _bodies.Count,
            ActiveBodies: activeCount,
            Contacts: _activeContacts.Count,
            DroppedEvents: 0,
            HeapBytes: GC.GetTotalMemory(false),
            Build: Build,
            WorkerThreads: WorkerThreads,
            Characters: _characters.Count,
            Joints: _joints.Count);
    }

    public QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.Raycast(this, origin, direction, maxDistance, planar: false, filter);
    }

    public QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.RaycastAll(this, origin, direction, maxDistance, planar: false, filter);
    }

    public QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.ShapeCast(this, in shape, in pose, direction, maxDistance, planar: false, filter);
    }

    public Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.OverlapShape(this, in shape, in pose, planar: false, filter);
    }

    public Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.OverlapPoint(this, point, planar: false, filter);
    }

    public QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        var hit = BepuQueries.Raycast(this, new Vector3(origin.X, origin.Y, 0f), new Vector3(direction.X, direction.Y, 0f), maxDistance, planar: true, filter);
        return hit.HasValue ? BepuQueries.ToHit2D(hit.Value) : null;
    }

    public QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        var hits = BepuQueries.RaycastAll(this, new Vector3(origin.X, origin.Y, 0f), new Vector3(direction.X, direction.Y, 0f), maxDistance, planar: true, filter);
        var result = new QueryHit2D[hits.Length];
        for (var i = 0; i < hits.Length; i++) result[i] = BepuQueries.ToHit2D(in hits[i]);
        return result;
    }

    public QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.ShapeCast2D(this, in shape, in pose, direction, maxDistance, filter);
    }

    public Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.OverlapShape2D(this, in shape, in pose, filter);
    }

    public Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null)
    {
        ThrowIfDisposed();
        return BepuQueries.OverlapPoint(this, new Vector3(point.X, point.Y, 0f), planar: true, filter);
    }

    internal static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        var lenSq = q.LengthSquared();
        return float.IsFinite(lenSq) && lenSq >= 1e-12f ? q * (1f / MathF.Sqrt(lenSq)) : Quaternion.Identity;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _joints.Clear();
        _characters.Clear();
        _bodies.Clear();
        _entityByHandle.Clear();
        _activeContacts.Clear();
        _pendingStarted.Clear();
        _pendingEnded.Clear();
        _pendingForces.Clear();
        _seenThisStep.Clear();
        _seenBouncePairs.Clear();
        _bounceScratch.Clear();
        _endedKeysScratch.Clear();
        _simulation.Dispose();
        _dispatcher?.Dispose();
        _pool.Clear();
    }
}
