using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Static top surfaces for fine terrain patches. Coarse patches are presentation only.</summary>
public sealed class TerrainColliders : IDisposable
{
    private readonly World _world;
    private readonly List<Entity> _entities = [];

    public TerrainColliders(World world, TerrainPatch patch)
    {
        _world = world;
        if (patch.Coarse) return;
        try
        {
            var origin = patch.Vertices[0].Position;
            if (patch.Vertices.All(v => v.Position.Y == origin.Y))
            {
                float r = TerrainPatch.Size / 2f;
                _entities.Add(world.Spawn(new Generated(), new Transform(origin + new Vector3(r, -.5f, r)),
                    new RigidBody(),
                    new Collider { HalfExtents = new(r, .5f, r) }));
                return;
            }
            for (int i = 0; i < patch.Indices.Count; i += 3)
            {
                Vector3 a = patch.Vertices[patch.Indices[i]].Position;
                Vector3 b = patch.Vertices[patch.Indices[i + 1]].Position;
                Vector3 c = patch.Vertices[patch.Indices[i + 2]].Position;
                var center = (a + b + c) / 3 - Vector3.UnitY * .5f;
                a -= center;
                b -= center;
                c -= center;
                Vector3[] vertices = [a, b, c, a - Vector3.UnitY, b - Vector3.UnitY, c - Vector3.UnitY];
                _entities.Add(world.Spawn(new Generated(), new Transform(center), new RigidBody(),
                    new Collider { Shape = ColliderShapeKind.ConvexHull },
                    PhysicsComponents.ConvexHull.Init(vertices)));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var entity in _entities)
            if (_world.Alive(entity)) _world.Despawn(entity);
        _entities.Clear();
    }
}
