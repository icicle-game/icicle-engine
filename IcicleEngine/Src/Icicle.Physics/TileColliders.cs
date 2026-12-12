using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Static 2D boxes near active bodies. Keep the simulation area independent of the camera.</summary>
public sealed class TileColliders(World world, float cellSize = 1f, Vector2 origin = default) : TileEntities(world, cellSize, origin)
{
    public int Sync(TileMap map, TileSet tiles, TileArea simulationArea) => SyncBlocks(map, tiles, simulationArea, 0);

    protected override IEnumerable<Entity> Spawn(TileChunk chunk, TileSet set, uint texture)
    {
        foreach (var r in chunk.SolidRuns(set))
        {
            float[] half = [r.Width * CellSize * .5f, r.Height * CellSize * .5f];
            yield return World.Spawn(SceneComponents.Generated.Init(), At(r.X + r.Width * .5f, r.Y + r.Height * .5f),
                PhysicsComponents.RigidBody2D.Init(("kind", "static")),
                PhysicsComponents.Collider2D.Init(("shape", "box"), ("halfExtents", half)));
        }
    }
}
