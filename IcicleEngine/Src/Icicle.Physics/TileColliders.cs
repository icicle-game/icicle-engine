using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Makes the solid tiles of a <see cref="TileMap"/> solid for 2D physics, in the part of the map where the game plays.</summary>
public sealed class TileColliders(World world, float cellSize = 1f, Vector2 origin = default) : TileEntities(world, cellSize, origin)
{
    /// <summary>
    /// Puts Colliders under the solid tiles in <paramref name="simulationArea"/> and removes those outside it, and returns how
    /// many blocks of 16 by 16 cells it built: 0 when nothing had to change.
    /// </summary>
    public int Sync(TileMap map, TileSet tiles, TileArea simulationArea) => SyncBlocks(map, tiles, simulationArea, 0);

    protected override IEnumerable<Entity> Spawn(TileChunk chunk, TileSet set, uint texture)
    {
        foreach (var r in chunk.SolidRuns(set))
        {
            yield return World.Spawn(new Generated(), At(r.X + r.Width * .5f, r.Y + r.Height * .5f),
                new RigidBody2D(),
                new Collider2D { Shape = ColliderShape2DKind.Box, HalfExtents = new Vector2(r.Width, r.Height) * CellSize * .5f });
        }
    }
}
