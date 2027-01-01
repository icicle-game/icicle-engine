using System.Numerics;
using Icicle.Core;

namespace Icicle.Render;

/// <summary>Draws every <see cref="TileMapInstance"/> with a Sprite for each tile, below its Entity.</summary>
internal sealed class TileSprites : TileEntities, IResource<TileSprites>
{
    public static ResourceDefinition<TileSprites> Definition { get; } = ResourceDefinition.DefineObject<TileSprites>("icicle.tiles.sprites", state: false);

    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        "icicle.tiles.sprites",
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId, TransformPlugin.EndPreviewSetId],
        @in: [TransformPlugin.GenerateSetId],
        edit: EditPolicy.Run,
        pinned: true,
        run: static (World world, TileSprites tiles, Query<TileMapInstance> maps, AssetStore assets, SystemLogger log) => tiles.Update(world, maps, assets, log));

    // They move with the map, so its place is no reason to make them anew.
    protected override Transform? PlaceOf(World world, Entity map, in TileMapInstance instance) => instance.Drawn ? new Transform() : null;

    protected override IEnumerable<Entity> Spawn(World world, Entity map, Transform at, TileChunk chunk, TileSet set)
    {
        foreach (var (x, y, id) in chunk.Cells())
        {
            var sprite = set.Tiles.TryGetValue(id, out var tile)
                ? new Sprite { Texture = set.TextureHandle, Rect = tile.Rect, Size = Vector2.One }
                : new Sprite { Color = new Vector4(1f, 0f, 1f, 1f), Size = Vector2.One };
            yield return world.Spawn(new Generated(), new TileMapPiece(), new ChildOf(map), new Transform(new Vector3(x + 0.5f, y + 0.5f, 0f)), sprite, new Sorting { Order = chunk.Key.Layer });
        }
    }
}
