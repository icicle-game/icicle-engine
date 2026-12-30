using System.Numerics;
using Icicle.Core;

namespace Icicle.Render;

/// <summary>
/// Draws a <see cref="TileMap"/> with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in
/// magenta.
/// </summary>
public sealed class TileSprites(World world, float cellSize = 1f, Vector2 origin = default) : TileEntities(world, cellSize, origin)
{
    /// <summary>
    /// Draws the tiles in <paramref name="view"/> and removes those outside it, and returns how many blocks of 16 by 16 cells it
    /// built: 0 when nothing had to change.
    /// </summary>
    /// <param name="texture">The texture to draw them with: <see cref="TileSet.TextureHandle"/>.</param>
    public int Sync(TileMap map, TileSet tiles, TileArea view, uint texture) => SyncBlocks(map, tiles, view, texture);

    protected override IEnumerable<Entity> Spawn(TileChunk chunk, TileSet set, uint texture)
    {
        foreach (var (x, y, id) in chunk.Cells())
        {
            var sprite = new Sprite();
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
