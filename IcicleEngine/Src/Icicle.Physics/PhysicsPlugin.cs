using Icicle.Core;

namespace Icicle.Physics;

/// <summary>
/// Backend-neutral physics contract Plugin (<c>icicle.physics</c>).
/// Requires a Plugin providing <see cref="PhysicsContracts.BackendContractId"/>.
/// </summary>
public static class PhysicsPlugin
{
    public const string Name = "icicle.physics";
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.FixedUpdate"/> that move bodies and characters: a System that writes a
    /// <see cref="CharacterMove"/> or a force runs before it, one that reads what came of it after it.
    /// </summary>
    public const string PhysicsSetId = "icicle.physics";
    public const string PhysicsVolumeSetId = "icicle.physics.volume";

    public static SystemSetDefinition PhysicsSet { get; } = new(PhysicsSetId);

    public static SystemSetDefinition PhysicsVolumeSet { get; } = new(
        PhysicsVolumeSetId,
        new Anchors(Before: [PhysicsSetId]));

    /// <summary>
    /// Physics without the engine that computes it; <c>JoltPhysicsPlugin.Instance</c> brings both, and a Project turns that one
    /// on with <c>[plugins."icicle.physics.jolt"]</c> in <c>project.icicle</c>.
    /// </summary>
    public static PluginDefinition Instance { get; } = new(
        Name,
        requires: [PhysicsContracts.BackendContractId, TransformPlugin.Instance, VolumePlugin.Instance],
        register:
        [
            PhysicsComponents.StepPoses,
            PhysicsComponents.PhysicsHandle,
            PhysicsComponents.Velocity,
            PhysicsComponents.RigidBody,
            PhysicsComponents.Collider,
            PhysicsComponents.ConvexHull,
            PhysicsComponents.HeightField,
            PhysicsComponents.ExternalForce,
            PhysicsComponents.ExternalImpulse,
            PhysicsComponents.Velocity2D,
            PhysicsComponents.RigidBody2D,
            PhysicsComponents.Collider2D,
            PhysicsComponents.ExternalForce2D,
            PhysicsComponents.ExternalImpulse2D,
            PhysicsComponents.CharacterMove,
            PhysicsComponents.CharacterState,
            PhysicsComponents.CharacterController,
            PhysicsComponents.CharacterMove2D,
            PhysicsComponents.CharacterState2D,
            PhysicsComponents.CharacterController2D,
            PhysicsComponents.PhysicsJoint,
            PhysicsComponents.PhysicsVolume,
            PhysicsComponents.BlockingVolume,
            FollowCamera.Definition,
            FollowCameraState.Definition,
            PhysicsResources.Gravity,
            .. PhysicsResources.ConsoleGravity.Variables,
            PhysicsResources.PhysicsSettings,
            PhysicsResources.Backend,
            PhysicsResources.World,
            PhysicsResources.Queries,
            PhysicsResources.SyncState,
            PhysicsMessages.CollisionStarted,
            PhysicsMessages.CollisionEnded,
            PhysicsMessages.SensorEntered,
            PhysicsMessages.SensorExited,
            PhysicsSet,
            PhysicsVolumeSet,
            TileColliders.Definition,
            TileColliders.UpdateSystem,
            PhysicsVolumes.SyncBlockingVolumesSystem,
            PhysicsVolumes.ApplyPhysicsVolumesSystem,
            PhysicsStep.CollectSystem,
            PhysicsStep.PrepareSystem,
            PhysicsStep.StepSystem,
            PhysicsStep.WritebackSystem,
            PhysicsStep.RecordSystem,
            PhysicsStep.InterpolateSystem,
            FollowCameras.System,
            .. PhysicsMethods.All,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(PhysicsResources.SyncState, new PhysicsSyncState());
            ctx.World.SetResource(new TileColliders());
        },
        disposeSync: static (ctx, _) =>
        {
            var state = ctx.World.GetObjectResource<PhysicsSyncState>(PhysicsResources.SyncState);
            if (state is { OwnsWorld: true })
            {
                ctx.World.GetObjectResource<PhysicsWorld>(PhysicsResources.World)?.Dispose();
                state.OwnsWorld = false;
            }
        });
}
