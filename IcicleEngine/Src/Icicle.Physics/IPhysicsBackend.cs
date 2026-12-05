using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Configuration used by an <see cref="IPhysicsBackend"/> when constructing an <see cref="IPhysicsWorld"/>.</summary>
public sealed record PhysicsWorldOptions(
    int MaxBodies = 10240,
    int MaxBodyPairs = 65536,
    int MaxContactConstraints = 10240,
    int WorkerThreads = 0,
    int VelocityIterations = 8,
    int Substeps = 1);

/// <summary>
/// Deterministic narrow-phase physics queries and diagnostics.
/// 3D queries inspect only 3D colliders; 2D queries inspect only 2D colliders.
/// Ties in distance break by ascending <see cref="Entity.Raw"/>; entity lists are sorted ascending.
/// </summary>
public interface IPhysicsQueries
{
    QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null);
    /// <summary>Clears <paramref name="destination"/>, writes overlapping entities in ascending <see cref="Entity.Raw"/> order, and returns the hit count.</summary>
    int OverlapShape(in QueryShape shape, in QueryPose pose, List<Entity> destination, PhysicsQueryFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        var hits = OverlapShape(in shape, in pose, filter);
        destination.AddRange(hits);
        return hits.Length;
    }
    Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null);

    QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null);
    Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null);
    Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null);

    PhysicsBodyInfo? GetBody(Entity entity);
    PhysicsBodyInfo[] GetBodies();
    PhysicsStats GetStats();
}

/// <summary>
/// Replaceable simulation world owned by a physics backend.
/// Dispose releases solver memory pools and optional worker threads deterministically.
/// </summary>
public interface IPhysicsWorld : IPhysicsQueries, IDisposable
{
    string BackendId { get; }
    string Build { get; }
    int WorkerThreads { get; }
    int JointBuildCount { get; }

    Entity? EntityOf(uint handle);
    void SetGravity(Vector3 gravity);

    /// <summary>Creates a rigid body and returns its stable handle, or <see cref="PhysicsConstants.NoBodyHandle"/> if rejected.</summary>
    uint CreateBody(Entity entity, in RigidBodyDesc desc);
    void DestroyBody(Entity entity);
    bool HasBody(Entity entity, out uint handle);

    void SetBodyPose(Entity entity, Vector3 position, Quaternion rotation, bool activate);
    void SetBodyVelocity(Entity entity, Vector3 linear, Vector3 angular, bool activate = true);
    void MoveKinematic(Entity entity, Vector3 targetPosition, Quaternion targetRotation, float dt);
    void AddForce(Entity entity, Vector3 force, Vector3 torque);
    void AddImpulse(Entity entity, Vector3 linearImpulse, Vector3 angularImpulse);

    /// <summary>Updates per-body gravity scale, damping, and volume acceleration in-place without rebuilding the body.</summary>
    void SetBodyDynamicProperties(Entity entity, in BodyDynamicProperties properties);

    /// <summary>Creates or updates a constraint; live motor changes update in-place without rebuilding when structure matches.</summary>
    bool UpsertJoint(Entity jointEntity, in JointDesc desc);
    void RemoveJoint(Entity jointEntity);

    void UpsertCharacter(Entity entity, in CharacterDesc desc, Vector3 initialPosition);
    void RemoveCharacter(Entity entity);
    void PrepareCharacter(Entity entity, in CharacterStepInput input);

    void Step(float dt, int collisionSteps = 1);

    /// <summary>Copies post-step states of bodies that moved or went to sleep this step, sorted by ascending <see cref="Entity.Raw"/>.</summary>
    void CopyActiveBodyStates(List<BodyStateSnapshot> destination);
    /// <summary>Copies post-step character states sorted by ascending <see cref="Entity.Raw"/>.</summary>
    void CopyCharacterResults(List<CharacterStepResult> destination);
    /// <summary>Drains contact and sensor transitions since the previous drain, sorted by ascending <c>(A.Raw, B.Raw)</c>.</summary>
    void DrainEvents(List<ContactEvent> started, List<ContactEndEvent> ended);
}

/// <summary>Factory contract provided by a concrete physics backend plugin (<c>Provides = "icicle.physics.backend"</c>).</summary>
public interface IPhysicsBackend
{
    string Id { get; }
    IPhysicsWorld CreateWorld(PhysicsWorldOptions? options = null);
}
