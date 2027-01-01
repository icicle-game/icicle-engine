using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>What the clips of its figure add to a character in the next physics step.</summary>
/// <param name="Velocity">Meters per second in the world.</param>
/// <param name="Share">How much of the velocity in its CharacterMove this replaces.</param>
/// <param name="Height">Whether the clips decide its height too.</param>
internal readonly record struct CharacterTravel(Vector3 Velocity, float Share, bool Height);

/// <summary>
/// Moves a <see cref="CharacterController"/> by the travel of the clips its figure plays: <see cref="RootMotion"/> with
/// <see cref="RootMotionDrive.Character"/>. The figure then advances in FixedUpdate, right before the physics takes the travel,
/// so the feet and the ground under them go at the same speed at any frame rate.
/// </summary>
public static class RootMotionPlugin
{
    public const string SystemId = "icicle.physics.rootMotion";

    /// <summary>Turns the characters, and leaves their velocity to <see cref="PhysicsStep.PrepareSystem"/>.</summary>
    public static SystemDefinition System { get; } = SystemDefinition.Define(
        SystemId,
        on: CoreSchedules.FixedUpdate,
        @in: [PhysicsPlugin.PhysicsSetId],
        before: [PhysicsStep.PrepareSystemId],
        paramsMap: new()
        {
            ["state"] = SystemParam.ResMut(PhysicsResources.SyncState),
            ["fixed"] = SystemParam.Res(CoreResources.FixedTime),
            ["figures"] = SystemParam.Query([QueryTerm.Read(RootMotion.Definition), QueryTerm.Read(RootMotionStep.Definition)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
            ["places"] = SystemParam.Query([QueryTerm.Read(CoreComponents.Transform)]),
            ["characters"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [PhysicsComponents.CharacterController])),
        },
        run: static ctx =>
        {
            var travels = ctx.Resource<PhysicsSyncState>("state").CharacterTravels;
            travels.Clear();
            if (ctx.Query("figures").Any()) TakeTravels(ctx, travels);
        });

    private static void TakeTravels(SystemContext ctx, Dictionary<Entity, CharacterTravel> travels)
    {
        var seconds = ctx.Resource<FixedTimeData>("fixed").Step;
        var (parents, places, characters) = (ctx.Query("parents"), ctx.Query("places"), ctx.Query("characters"));
        ctx.Query("figures").ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(RootMotion.Definition, out var motions) || !chunk.TryGetColumn(RootMotionStep.Definition, out var steps)) return;
            var entities = chunk.Entities;
            var at = new RowLocation();
            for (var row = from; row < to; row++)
            {
                if (motions.Get<RootMotion>(row).Drive != RootMotionDrive.Character) continue;
                var step = steps.Get<RootMotionStep>(row);
                var (way, turn) = (step.Move, step.Turn);
                var character = entities[row];
                while (true)
                {
                    if (places.Locate(character, ref at) && at.Chunk!.TryGetColumn(CoreComponents.Transform, out var place))
                    {
                        var local = place.Get<Transform>(at.Row);
                        way = Vector3.Transform(way * local.Scale, local.Rotation);
                        // In a mirror a turn to the left is one to the right.
                        if (local.Scale.X * local.Scale.Z < 0f) turn = -turn;
                    }
                    if (characters.Has(character)) break;
                    character = JointPose.ParentOf(parents, character)
                        ?? throw new InvalidOperationException($"RootMotion on {entities[row]} drives a character, but neither it nor an Entity above it has a CharacterController.");
                }
                if (!travels.TryAdd(character, new CharacterTravel(way / seconds, step.Share, step.Height)))
                    throw new InvalidOperationException($"RootMotion on {entities[row]} drives the character {character}, which another figure drives already.");
                if (turn == 0f) continue;
                characters.Locate(character, ref at);
                at.Chunk!.TryGetColumn(CoreComponents.Transform, out var turned);
                var now = turned.Get<Transform>(at.Row);
                now.Rotation = Quaternion.Normalize(now.Rotation * SimMath.AxisAngle(Vector3.UnitY, turn));
                turned.Set(at.Row, in now);
            }
        });
    }

    /// <summary>For an App that has both Physics and Animation.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.rootMotion",
        icon: "translate",
        requires: [PhysicsPlugin.Instance, AnimationPlugin.Instance],
        register: [.. AnimationPlugin.CreateFixedSystems(PhysicsPlugin.PhysicsSetId, before: SystemId), System],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(
            FixedAnimation.Definition,
            new FixedAnimation(isShownLate: ctx.Registry.GetEntry(SystemDefinition.Kind, PhysicsStep.InterpolateSystemId) is { Enabled: true })));
}
