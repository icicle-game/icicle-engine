using System.Numerics;
using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>One Sprite per non-empty cell in visible blocks. Unknown tiles stay visible in magenta.</summary>
public sealed class TileSprites(World world, float cellSize = 1f, Vector2 origin = default) : TileEntities(world, cellSize, origin)
{
    public int Sync(TileMap map, TileSet tiles, TileArea view, uint texture) => SyncBlocks(map, tiles, view, texture);

    protected override IEnumerable<Entity> Spawn(TileChunk chunk, TileSet set, uint texture)
    {
        foreach (var (x, y, id) in chunk.Cells())
        {
            var sprite = SpriteRow.Default;
            sprite.Size = new Vector2(CellSize);
            if (set.Tiles.TryGetValue(id, out var tile))
            {
                sprite.Texture = texture;
                sprite.Rect = tile.Rect;
            }
            else sprite.Color = new Vector4(1, 0, 1, 1);
            yield return World.Spawn(SceneComponents.Generated.Init(), At(x + .5f, y + .5f), SpriteComponents.Sprite.Init(sprite),
                SpriteComponents.Sorting.Init(("order", chunk.Key.Layer)));
        }
    }
}
