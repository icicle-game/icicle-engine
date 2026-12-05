using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

internal struct CollidableMeta
{
    public bool Active;
    public Entity Entity;
    public bool IsPlanar;
    public RigidBodyKind Kind;
    public CollisionLayers Layers;
    public float Friction;
    public float Restitution;
    public ColliderFlags Flags;
    public BodyDynamicProperties Dynamic;
    public Vector3 HullCenter;
    public TypedIndex ShapeIndex;
    public uint ExternalHandle;
    public float Mass;

    public readonly bool IsSensor => (Flags & ColliderFlags.Sensor) != 0;
    public readonly bool ReportsEvents => (Flags & ColliderFlags.Events) != 0;
}

internal readonly record struct RawContactRecord(
    Entity A,
    Entity B,
    Entity Sensor,
    Entity Other,
    Vector3 Point,
    Vector3 Normal,
    float Depth,
    ColliderFlags Flags);

internal readonly record struct PendingBounce(
    CollidableReference A,
    CollidableReference B,
    Vector3 NormalBToA,
    float Restitution,
    float ClosingSpeed);

internal sealed class BepuSharedState
{
    public CollidableMeta[] BodyMeta = new CollidableMeta[256];
    public CollidableMeta[] StaticMeta = new CollidableMeta[256];
    public Vector3 Gravity = new(0f, -9.81f, 0f);
    public float SubstepDt = 1f / 60f;
    public Simulation Simulation = null!;
    public List<RawContactRecord>[] WorkerContacts;
    public List<PendingBounce>[] WorkerBounces;

    public BepuSharedState(int workerSlots)
    {
        var count = Math.Max(1, workerSlots);
        WorkerContacts = new List<RawContactRecord>[count];
        WorkerBounces = new List<PendingBounce>[count];
        for (var i = 0; i < count; i++)
        {
            WorkerContacts[i] = [];
            WorkerBounces[i] = [];
        }
    }

    public void EnsureBodyCapacity(int index)
    {
        if (index < BodyMeta.Length) return;
        Array.Resize(ref BodyMeta, Math.Max(BodyMeta.Length * 2, index + 64));
    }

    public void EnsureStaticCapacity(int index)
    {
        if (index < StaticMeta.Length) return;
        Array.Resize(ref StaticMeta, Math.Max(StaticMeta.Length * 2, index + 64));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly CollidableMeta TryGetMeta(CollidableReference r)
    {
        if (r.Mobility == CollidableMobility.Static)
        {
            var idx = r.StaticHandle.Value;
            if ((uint)idx < (uint)StaticMeta.Length && StaticMeta[idx].Active)
            {
                return ref StaticMeta[idx];
            }
        }
        else
        {
            var idx = r.BodyHandle.Value;
            if ((uint)idx < (uint)BodyMeta.Length && BodyMeta[idx].Active)
            {
                return ref BodyMeta[idx];
            }
        }
        return ref Unsafe.NullRef<CollidableMeta>();
    }

    public Vector3 GetCollidablePosition(CollidableReference r) =>
        r.Mobility == CollidableMobility.Static
            ? Simulation.Statics[r.StaticHandle].Pose.Position
            : Simulation.Bodies[r.BodyHandle].Pose.Position;

    public Vector3 GetCollidableLinearVelocity(CollidableReference r) =>
        r.Mobility == CollidableMobility.Static
            ? Vector3.Zero
            : Simulation.Bodies[r.BodyHandle].Velocity.Linear;

    public void ClearWorkerScratch()
    {
        for (var i = 0; i < WorkerContacts.Length; i++) WorkerContacts[i].Clear();
        for (var i = 0; i < WorkerBounces.Length; i++) WorkerBounces[i].Clear();
    }

    public void EnsureWorkerSlot(int workerIndex)
    {
        if (workerIndex < WorkerContacts.Length) return;
        var next = Math.Max(WorkerContacts.Length * 2, workerIndex + 1);
        var oldLen = WorkerContacts.Length;
        Array.Resize(ref WorkerContacts, next);
        Array.Resize(ref WorkerBounces, next);
        for (var i = oldLen; i < next; i++)
        {
            WorkerContacts[i] = [];
            WorkerBounces[i] = [];
        }
    }
}

internal struct BepuNarrowPhaseCallbacks(BepuSharedState state) : INarrowPhaseCallbacks
{
    private readonly BepuSharedState _state = state;
    private static readonly SpringSettings DefaultContactSpring = new(30f, 1f);

    public void Initialize(Simulation simulation) => _state.Simulation = simulation;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
    {
        if (a.Mobility == CollidableMobility.Static && b.Mobility == CollidableMobility.Static) return false;
        ref readonly var ma = ref _state.TryGetMeta(a);
        if (Unsafe.IsNullRef(in ma)) return false;
        ref readonly var mb = ref _state.TryGetMeta(b);
        if (Unsafe.IsNullRef(in mb)) return false;
        if (ma.IsPlanar != mb.IsPlanar) return false;
        return ma.Layers.InteractsWith(in mb.Layers);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;

    public bool ConfigureContactManifold<TManifold>(
        int workerIndex,
        CollidablePair pair,
        ref TManifold manifold,
        out PairMaterialProperties pairMaterial)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        ref readonly var ma = ref _state.TryGetMeta(pair.A);
        ref readonly var mb = ref _state.TryGetMeta(pair.B);
        if (Unsafe.IsNullRef(in ma) || Unsafe.IsNullRef(in mb))
        {
            pairMaterial = default;
            return false;
        }

        var friction = MathF.Sqrt(MathF.Max(0f, ma.Friction * mb.Friction));
        var restitution = Math.Clamp(MathF.Max(ma.Restitution, mb.Restitution), 0f, 1f);
        pairMaterial = new PairMaterialProperties(friction, 2f, DefaultContactSpring);

        var isSensor = ma.IsSensor || mb.IsSensor;
        var reports = isSensor || ma.ReportsEvents || mb.ReportsEvents;
        var count = manifold.Count;

        if (count > 0 && (reports || (!isSensor && restitution > 0.01f)))
        {
            var bestDepth = float.NegativeInfinity;
            var bestIdx = -1;
            for (var i = 0; i < count; i++)
            {
                var d = manifold.GetDepth(i);
                if (d > bestDepth)
                {
                    bestDepth = d;
                    bestIdx = i;
                }
            }

            if (bestIdx >= 0)
            {
                // Bepu convex manifold normals point from B toward A.
                var nBToA = manifold.GetNormal(bestIdx);
                if (reports && bestDepth >= 0f)
                {
                    var posA = _state.GetCollidablePosition(pair.A);
                    var worldPt = posA + manifold.GetOffset(bestIdx);
                    var swapped = mb.Entity.Raw < ma.Entity.Raw;
                    var ea = swapped ? mb.Entity : ma.Entity;
                    var eb = swapped ? ma.Entity : mb.Entity;
                    var normalAToB = swapped ? nBToA : -nBToA;
                    var flags = (isSensor ? ColliderFlags.Sensor : ColliderFlags.None) |
                                ((ma.ReportsEvents || mb.ReportsEvents) ? ColliderFlags.Events : ColliderFlags.None);
                    Entity sensor;
                    Entity other;
                    if (ma.IsSensor && !mb.IsSensor) { sensor = ma.Entity; other = mb.Entity; }
                    else if (mb.IsSensor && !ma.IsSensor) { sensor = mb.Entity; other = ma.Entity; }
                    else { sensor = ea; other = eb; }

                    var slot = (uint)workerIndex < (uint)_state.WorkerContacts.Length ? workerIndex : 0;
                    _state.WorkerContacts[slot].Add(new RawContactRecord(ea, eb, sensor, other, worldPt, normalAToB, bestDepth, flags));
                }

                if (!isSensor && restitution > 0.01f)
                {
                    var vA = _state.GetCollidableLinearVelocity(pair.A);
                    var vB = _state.GetCollidableLinearVelocity(pair.B);
                    var closing = Vector3.Dot(vB - vA, nBToA);
                    // Catch both penetrating contacts and speculative contacts that close within this substep.
                    if (closing > 0.25f && bestDepth + closing * _state.SubstepDt >= -1e-3f)
                    {
                        var slot = (uint)workerIndex < (uint)_state.WorkerBounces.Length ? workerIndex : 0;
                        _state.WorkerBounces[slot].Add(new PendingBounce(pair.A, pair.B, nBToA, restitution, closing));
                    }
                }
            }
        }

        return !isSensor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ConfigureContactManifold(
        int workerIndex,
        CollidablePair pair,
        int childIndexA,
        int childIndexB,
        ref ConvexContactManifold manifold) => true;

    public void Dispose() { }
}

internal struct BepuPoseIntegratorCallbacks(BepuSharedState state) : IPoseIntegratorCallbacks
{
    private readonly BepuSharedState _state = state;

    public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
    public bool AllowSubstepsForUnconstrainedBodies => false;
    public bool IntegrateVelocityForKinematics => false;

    public void Initialize(Simulation simulation) => _state.Simulation = simulation;

    public void PrepareForIntegration(float dt) { }

    public void IntegrateVelocity(
        Vector<int> bodyIndices,
        Vector3Wide position,
        QuaternionWide orientation,
        BodyInertiaWide localInertia,
        Vector<int> integrationMask,
        int workerIndex,
        Vector<float> dt,
        ref BodyVelocityWide velocity)
    {
        var activeSet = _state.Simulation.Bodies.ActiveSet;
        var metas = _state.BodyMeta;
        var worldGravity = _state.Gravity;
        var laneCount = Vector<float>.Count;

        // Fast vectorized path when every active lane is a standard 3D dynamic body sharing uniform dynamic properties and dt.
        var canVectorize = true;
        var hasAny = false;
        float sharedGravScale = 0f, sharedLinDamp = 0f, sharedAngDamp = 0f, sharedDt = 0f;
        for (var lane = 0; lane < laneCount; lane++)
        {
            if (integrationMask[lane] == 0) continue;
            var bodyIndex = bodyIndices[lane];
            var handle = activeSet.IndexToHandle[bodyIndex].Value;
            if ((uint)handle >= (uint)metas.Length) { canVectorize = false; break; }
            ref readonly var meta = ref metas[handle];
            if (!meta.Active || meta.Kind != RigidBodyKind.Dynamic || meta.IsPlanar) { canVectorize = false; break; }
            var laneDt = dt[lane];
            if (laneDt <= 0f) { canVectorize = false; break; }
            ref readonly var dyn = ref meta.Dynamic;
            if (dyn.OverrideGravity || dyn.ExtraAcceleration != Vector3.Zero) { canVectorize = false; break; }
            if (!hasAny)
            {
                sharedGravScale = dyn.GravityScale;
                sharedLinDamp = dyn.LinearDamping;
                sharedAngDamp = dyn.AngularDamping;
                sharedDt = laneDt;
                hasAny = true;
            }
            else if (dyn.GravityScale != sharedGravScale ||
                     dyn.LinearDamping != sharedLinDamp ||
                     dyn.AngularDamping != sharedAngDamp ||
                     laneDt != sharedDt)
            {
                canVectorize = false;
                break;
            }
        }

        if (canVectorize)
        {
            if (!hasAny) return;
            var accel = worldGravity * sharedGravScale;
            var dvX = new Vector<float>(accel.X * sharedDt);
            var dvY = new Vector<float>(accel.Y * sharedDt);
            var dvZ = new Vector<float>(accel.Z * sharedDt);
            var linDecay = new Vector<float>(sharedLinDamp > 0f ? MathF.Exp(-sharedLinDamp * sharedDt) : 1f);
            var angDecay = new Vector<float>(sharedAngDamp > 0f ? MathF.Exp(-sharedAngDamp * sharedDt) : 1f);
            var mask = Vector.AsVectorSingle(integrationMask);
            velocity.Linear.X = Vector.ConditionalSelect(mask, (velocity.Linear.X + dvX) * linDecay, velocity.Linear.X);
            velocity.Linear.Y = Vector.ConditionalSelect(mask, (velocity.Linear.Y + dvY) * linDecay, velocity.Linear.Y);
            velocity.Linear.Z = Vector.ConditionalSelect(mask, (velocity.Linear.Z + dvZ) * linDecay, velocity.Linear.Z);
            velocity.Angular.X = Vector.ConditionalSelect(mask, velocity.Angular.X * angDecay, velocity.Angular.X);
            velocity.Angular.Y = Vector.ConditionalSelect(mask, velocity.Angular.Y * angDecay, velocity.Angular.Y);
            velocity.Angular.Z = Vector.ConditionalSelect(mask, velocity.Angular.Z * angDecay, velocity.Angular.Z);
            return;
        }

        for (var lane = 0; lane < laneCount; lane++)
        {
            if (integrationMask[lane] == 0) continue;
            var bodyIndex = bodyIndices[lane];
            var handle = activeSet.IndexToHandle[bodyIndex].Value;
            if ((uint)handle >= (uint)metas.Length) continue;
            ref readonly var meta = ref metas[handle];
            if (!meta.Active || meta.Kind != RigidBodyKind.Dynamic) continue;

            var laneDt = dt[lane];
            if (laneDt <= 0f) continue;

            ref readonly var dyn = ref meta.Dynamic;
            var grav = dyn.OverrideGravity ? dyn.CustomGravity : worldGravity * dyn.GravityScale;
            var accel = grav + dyn.ExtraAcceleration;
            var linDecay = dyn.LinearDamping > 0f ? MathF.Exp(-dyn.LinearDamping * laneDt) : 1f;
            var angDecay = dyn.AngularDamping > 0f ? MathF.Exp(-dyn.AngularDamping * laneDt) : 1f;

            ref var lx = ref GatherScatter.Get(ref velocity.Linear.X, lane);
            ref var ly = ref GatherScatter.Get(ref velocity.Linear.Y, lane);
            ref var lz = ref GatherScatter.Get(ref velocity.Linear.Z, lane);
            ref var ax = ref GatherScatter.Get(ref velocity.Angular.X, lane);
            ref var ay = ref GatherScatter.Get(ref velocity.Angular.Y, lane);
            ref var az = ref GatherScatter.Get(ref velocity.Angular.Z, lane);

            lx = (lx + accel.X * laneDt) * linDecay;
            ly = (ly + accel.Y * laneDt) * linDecay;
            if (meta.IsPlanar)
            {
                lz = 0f;
                ax = 0f;
                ay = 0f;
                az *= angDecay;
            }
            else
            {
                lz = (lz + accel.Z * laneDt) * linDecay;
                ax *= angDecay;
                ay *= angDecay;
                az *= angDecay;
            }
        }
    }
}
