using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Configuration used by an <see cref="IPhysicsBackend"/> when constructing an <see cref="PhysicsWorld"/>.</summary>
public sealed record PhysicsWorldOptions(
    int MaxBodies = 10240,
    int MaxBodyPairs = 65536,
    int MaxContactConstraints = 10240,
    int WorkerThreads = 0,
    int VelocityIterations = 8,
    int Substeps = 1);

/// <summary>
/// Asks physics what is where, with rays, shapes and points: 3D queries find only 3D Colliders, 2D queries only 2D ones, and
/// lists of Entities always come in the same order.
/// </summary>
public abstract class PhysicsQueries : IResource<PhysicsQueries>
{
    static ResourceDefinition<PhysicsQueries> IResource<PhysicsQueries>.Definition => PhysicsResources.Queries;

    /// <summary>
    /// The nearest 3D Collider along <paramref name="direction"/> within <paramref name="maxDistance"/> meters, or null; sensors
    /// count unless the filter leaves them out.
    /// </summary>
    public abstract QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null);
    /// <summary>Clears <paramref name="destination"/>, writes overlapping entities in ascending <see cref="Entity.Raw"/> order, and returns the hit count.</summary>
    public virtual int OverlapShape(in QueryShape shape, in QueryPose pose, List<Entity> destination, PhysicsQueryFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        var hits = OverlapShape(in shape, in pose, filter);
        destination.AddRange(hits);
        return hits.Length;
    }
    public abstract Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null);

    /// <summary>Evaluates a batch of 3D nearest-hit raycasts, writing each hit or <see langword="null"/> to <paramref name="results"/> and returning total hits.</summary>
    public virtual int RaycastBatch(ReadOnlySpan<RaycastRequest> requests, Span<QueryHit?> results)
    {
        if (requests.IsEmpty) return 0;
        if (results.Length < requests.Length)
            throw new ArgumentException($"Result span length ({results.Length}) is smaller than request count ({requests.Length}).", nameof(results));
        var hits = 0;
        for (var i = 0; i < requests.Length; i++)
        {
            ref readonly var r = ref requests[i];
            var hit = Raycast(r.Origin, r.Direction, r.MaxDistance, new PhysicsQueryFilter(r.LayerMask, IncludeSensors: r.IncludeSensors));
            results[i] = hit;
            if (hit.HasValue) hits++;
        }
        return hits;
    }

    /// <summary>Evaluates a batch of 3D nearest-hit shape casts, writing each hit or <see langword="null"/> to <paramref name="results"/> and returning total hits.</summary>
    public virtual int ShapeCastBatch(ReadOnlySpan<ShapeCastRequest> requests, Span<QueryHit?> results)
    {
        if (requests.IsEmpty) return 0;
        if (results.Length < requests.Length)
            throw new ArgumentException($"Result span length ({results.Length}) is smaller than request count ({requests.Length}).", nameof(results));
        var hits = 0;
        for (var i = 0; i < requests.Length; i++)
        {
            ref readonly var r = ref requests[i];
            var shape = r.Shape;
            var pose = r.Pose;
            var hit = ShapeCast(in shape, in pose, r.Direction, r.MaxDistance, new PhysicsQueryFilter(r.LayerMask, IncludeSensors: r.IncludeSensors));
            results[i] = hit;
            if (hit.HasValue) hits++;
        }
        return hits;
    }

    /// <summary>
    /// Evaluates a batch of 3D shape overlaps into a flat CSR entity buffer (pass empty <paramref name="entities"/> for a count-only pass)
    /// and returns total overlapping entities across all requests.
    /// </summary>
    public virtual int OverlapShapeBatch(
        ReadOnlySpan<OverlapShapeRequest> requests,
        Span<Entity> entities,
        Span<int> offsets = default,
        Span<int> counts = default)
    {
        if (requests.IsEmpty) return 0;
        if (!offsets.IsEmpty && offsets.Length < requests.Length)
            throw new ArgumentException($"Offset span length ({offsets.Length}) is smaller than request count ({requests.Length}).", nameof(offsets));
        if (!counts.IsEmpty && counts.Length < requests.Length)
            throw new ArgumentException($"Count span length ({counts.Length}) is smaller than request count ({requests.Length}).", nameof(counts));
        var total = 0;
        var written = 0;
        for (var i = 0; i < requests.Length; i++)
        {
            ref readonly var r = ref requests[i];
            var shape = r.Shape;
            var pose = r.Pose;
            var hits = OverlapShape(in shape, in pose, new PhysicsQueryFilter(r.LayerMask, IncludeSensors: r.IncludeSensors));
            if (!offsets.IsEmpty) offsets[i] = total;
            if (!counts.IsEmpty) counts[i] = hits.Length;
            if (hits.Length > 0 && written < entities.Length)
            {
                var copy = Math.Min(hits.Length, entities.Length - written);
                hits.AsSpan(0, copy).CopyTo(entities.Slice(written, copy));
                written += copy;
            }
            total += hits.Length;
        }
        return total;
    }

    public abstract QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    public abstract Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null);
    public abstract Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null);

    public abstract PhysicsBodyInfo? GetBody(Entity entity);
    public abstract PhysicsBodyInfo[] GetBodies();
    public abstract PhysicsStats GetStats();
}

/// <summary>
/// Replaceable simulation world owned by a physics backend.
/// Dispose releases solver memory pools and optional worker threads deterministically.
/// </summary>
public abstract class PhysicsWorld : PhysicsQueries, IGoesBack, IDisposable
{
    public abstract void Dispose();

    /// <inheritdoc/>
    public abstract object Capture();

    /// <inheritdoc/>
    public abstract void GoBack(object image);

    public abstract string BackendId { get; }
    public abstract string Build { get; }
    public abstract int WorkerThreads { get; }
    public abstract int JointBuildCount { get; }

    public abstract Entity? EntityOf(uint handle);
    public abstract void SetGravity(Vector3 gravity);

    /// <summary>Creates a rigid body and returns its stable handle, or <see cref="PhysicsConstants.NoBodyHandle"/> if rejected.</summary>
    public abstract uint CreateBody(Entity entity, in RigidBodyDesc desc);
    /// <summary>Whether it has as many bodies as there may be, so that <see cref="CreateBody"/> refuses every other.</summary>
    public abstract bool IsFull { get; }
    public abstract void DestroyBody(Entity entity);
    public abstract bool HasBody(Entity entity, out uint handle);

    public abstract void SetBodyPose(Entity entity, Vector3 position, Quaternion rotation, bool activate);
    public abstract void SetBodyVelocity(Entity entity, Vector3 linear, Vector3 angular, bool activate = true);
    public abstract void MoveKinematic(Entity entity, Vector3 targetPosition, Quaternion targetRotation, float dt);
    public abstract void AddForce(Entity entity, Vector3 force, Vector3 torque);
    public abstract void AddImpulse(Entity entity, Vector3 linearImpulse, Vector3 angularImpulse);

    /// <summary>Updates per-body gravity scale, damping, and volume acceleration in-place without rebuilding the body.</summary>
    public abstract void SetBodyDynamicProperties(Entity entity, in BodyDynamicProperties properties);

    /// <summary>Creates or updates a constraint; live motor changes update in-place without rebuilding when structure matches.</summary>
    public abstract bool UpsertJoint(Entity jointEntity, in JointDesc desc);
    public abstract void RemoveJoint(Entity jointEntity);

    /// <summary>Joins two bodies like a shoulder or a knee, until one of them is destroyed. The bodies do not collide with each other.</summary>
    public abstract bool CreateSwingTwistJoint(in SwingTwistJointDesc desc);

    public abstract void UpsertCharacter(Entity entity, in CharacterDesc desc, Vector3 initialPosition);
    public abstract void RemoveCharacter(Entity entity);
    public abstract void PrepareCharacter(Entity entity, in CharacterStepInput input);

    public abstract void Step(float dt, int collisionSteps = 1);

    /// <summary>Copies post-step states of bodies that moved or went to sleep this step, sorted by ascending <see cref="Entity.Raw"/>.</summary>
    public abstract void CopyActiveBodyStates(List<BodyStateSnapshot> destination);
    /// <summary>Copies post-step character states sorted by ascending <see cref="Entity.Raw"/>.</summary>
    public abstract void CopyCharacterResults(List<CharacterStepResult> destination);
    /// <summary>Drains contact and sensor transitions since the previous drain, sorted by ascending <c>(A.Raw, B.Raw)</c>.</summary>
    public abstract void DrainEvents(List<ContactEvent> started, List<ContactEndEvent> ended);
}

/// <summary>Factory contract provided by a concrete physics backend plugin (<c>Provides = "icicle.physics.backend"</c>).</summary>
public interface IPhysicsBackend
{
    string Id { get; }
    PhysicsWorld CreateWorld(PhysicsWorldOptions? options = null);
}
