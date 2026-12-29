using Icicle.Core;

namespace Icicle.Physics;

/// <summary>
/// Backend-neutral physics contract Plugin (<c>icicle.physics</c>).
/// Requires a Plugin providing <see cref="PhysicsContracts.BackendContractId"/>.
/// </summary>
public static class PhysicsPlugin
{
    public const string Name = "icicle.physics";
    public const string PhysicsSetId = "icicle.physics";
    public const string PhysicsVolumeSetId = "icicle.physics.volume";

    public static SystemSetDefinition PhysicsSet { get; } = new(PhysicsSetId);

    public static SystemSetDefinition PhysicsVolumeSet { get; } = new(
        PhysicsVolumeSetId,
        new Anchors(Before: [PhysicsSetId]));

    public static PluginDefinition Instance { get; } = new(
        Name,
        requires: [PhysicsContracts.BackendContractId, TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance],
        register:
        [
            PhysicsComponents.StepPoses,
            PhysicsComponents.PhysicsHandle,
            PhysicsComponents.Velocity,
            PhysicsComponents.RigidBody,
            PhysicsComponents.Collider,
            PhysicsComponents.ConvexHull,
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
            PhysicsComponents.FootIk,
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
            PhysicsVolumes.SyncBlockingVolumesSystem,
            PhysicsVolumes.ApplyPhysicsVolumesSystem,
            PhysicsStep.CollectSystem,
            PhysicsStep.PrepareSystem,
            PhysicsStep.StepSystem,
            PhysicsStep.WritebackSystem,
            PhysicsStep.RecordSystem,
            PhysicsStep.InterpolateSystem,
            FootIk.System,
            .. PhysicsMethods.All,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(PhysicsResources.SyncState, new PhysicsSyncState());
        },
        disposeSync: static (ctx, _) =>
        {
            var state = ctx.World.GetObjectResource<PhysicsSyncState>(PhysicsResources.SyncState);
            if (state is { OwnsWorld: true })
            {
                ctx.World.GetObjectResource<IPhysicsWorld>(PhysicsResources.World)?.Dispose();
                state.OwnsWorld = false;
            }
        });
}
