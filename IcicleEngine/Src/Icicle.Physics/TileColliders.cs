using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Makes the solid tiles of every <see cref="TileMapInstance"/> solid for 2D physics: a box for each run of them.</summary>
internal sealed class TileColliders : TileEntities, IResource<TileColliders>
{
    public static ResourceDefinition<TileColliders> Definition { get; } = ResourceDefinition.DefineObject<TileColliders>("icicle.tiles.colliders", state: false);

    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        "icicle.tiles.colliders",
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId, TransformPlugin.EndPreviewSetId],
        @in: [TransformPlugin.GenerateSetId],
        edit: EditPolicy.Run,
        pinned: true,
        run: static (World world, TileColliders tiles, Query<TileMapInstance> maps, AssetStore assets, SystemLogger log) => tiles.Update(world, maps, assets, log));

    // A body belongs to a root Entity, so they stand in the World and not below the map.
    protected override Transform? PlaceOf(World world, Entity map, in TileMapInstance instance) =>
        instance.Solid && TransformMath.TransformUnder(TransformMath.CurrentGlobalMatrix(world, map)) is { HasValue: true } at ? at.Value : null;

    protected override IEnumerable<Entity> Spawn(World world, Entity map, Transform at, TileChunk chunk, TileSet set)
    {
        foreach (var run in chunk.SolidRuns(set))
        {
            var middle = new Vector3(run.X + run.Width * 0.5f, run.Y + run.Height * 0.5f, 0f);
            yield return world.Spawn(
                new Generated(), new TileMapPiece(), at with { Translation = at.Translation + Vector3.Transform(middle * at.Scale, at.Rotation) },
                new RigidBody2D(), new Collider2D { Shape = ColliderShape2DKind.Box, HalfExtents = new Vector2(run.Width, run.Height) * 0.5f });
        }
    }
}
