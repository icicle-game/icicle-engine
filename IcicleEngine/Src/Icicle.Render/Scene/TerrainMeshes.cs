using System.Numerics;
using Icicle.Core;
using Icicle.Render.Pools;

namespace Icicle.Render;

/// <summary>Draws the patches of a <see cref="TerrainStream"/>; two of them in one game need different names.</summary>
public sealed class TerrainMeshes
{
    private readonly World _world;
    private readonly AssetStore _assets;
    private readonly string _name;
    private readonly uint _material;
    private readonly uint _vegetation;
    private readonly Stack<string> _free = [];
    private int _next;

    public TerrainMeshes(World world, string name, uint material = 0, uint vegetation = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _world = world;
        _assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
        (_name, _material, _vegetation) = (name, material, vegetation);
    }

    public static BakedMesh Bake(TerrainPatch patch)
    {
        int n = patch.Vertices.Count;
        var positions = new float[n * 3];
        var normals = new float[n * 7];
        var uvs = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            var (position, normal) = patch.Vertices[i];
            position.CopyTo(positions, i * 3);
            normal.CopyTo(normals, i * 7);
            // U follows +X along the slope, V follows +Z.
            var tangent = Vector3.Normalize(new Vector3(normal.Y, -normal.X, 0));
            tangent.CopyTo(normals, i * 7 + 3);
            normals[i * 7 + 6] = -1;
            uvs[i] = new Vector2(position.X, position.Z) / TerrainPatch.Size;
        }
        return BakedMesh.FromMeshData(Primitives.BuildMeshData(positions, normals, uvs, patch.Indices));
    }

    /// <summary>
    /// Shows the ground of a patch, and its plants when it was given a mesh for them, until the result is disposed; it is made to
    /// be the <c>acquire</c> of a <see cref="TerrainStream"/>.
    /// </summary>
    public TerrainMesh Acquire(TerrainPatch patch)
    {
        var baked = Bake(patch);
        string reference = _free.TryPop(out var slot) ? slot : $"icicle.mesh:#terrain/{_name}/{_next++}";
        var handle = _assets.Create(reference, baked);
        var entities = new List<Entity>(1 + patch.Vegetation.Count);
        var lease = new TerrainMesh(handle, () =>
        {
            foreach (var entity in entities)
                if (_world.Alive(entity)) _world.Despawn(entity);
            _assets.Release(reference);
            _free.Push(reference);
        });
        try
        {
            entities.Add(_world.Spawn(SceneComponents.Generated.Init(), CoreComponents.Transform.Init(new Transform()),
                MeshRendererComponents.MeshRenderer.Init(("mesh", handle), ("material", _material))));
            if (_vegetation != 0)
                foreach (var p in patch.Vegetation)
                    entities.Add(_world.Spawn(SceneComponents.Generated.Init(), CoreComponents.Transform.Init(new Transform { Translation = p }),
                        MeshRendererComponents.MeshRenderer.Init(("mesh", _vegetation))));
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}

public sealed class TerrainMesh : IDisposable
{
    private Action? _release;
    public uint Handle { get; }
    internal TerrainMesh(uint handle, Action release) => (Handle, _release) = (handle, release);
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
