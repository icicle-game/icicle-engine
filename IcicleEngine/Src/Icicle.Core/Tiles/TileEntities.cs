using System.Numerics;

namespace Icicle.Core;

/// <summary>Owns a set of resident blocks. Sync between Steps, once for the union of required views.</summary>
public abstract class TileEntities : IDisposable
{
    private sealed record Block(TileChunk Source, IReadOnlyList<Entity> Entities);
    private readonly Dictionary<TileChunkKey, Block> _live = [];
    private TileSet? _set;
    private uint _texture;
    private bool _disposed;
    protected World World { get; }
    protected float CellSize { get; }
    protected Vector2 Origin { get; }

    protected TileEntities(World world, float cellSize, Vector2 origin)
    {
        if (!float.IsFinite(cellSize) || cellSize <= 0) throw new ArgumentOutOfRangeException(nameof(cellSize));
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y)) throw new ArgumentOutOfRangeException(nameof(origin));
        (World, CellSize, Origin) = (world, cellSize, origin);
    }

    public IReadOnlyList<Entity> Entities(TileChunkKey key) =>
        _live.TryGetValue(key, out var block) ? block.Entities : Array.Empty<Entity>();

    protected abstract IEnumerable<Entity> Spawn(TileChunk chunk, TileSet set, uint texture);

    protected ComponentInit At(float x, float y) =>
        CoreComponents.Transform.Init(TransformData.Identity with { Translation = new(Origin + new Vector2(x, y) * CellSize, 0) });

    protected int SyncBlocks(TileMap map, TileSet set, TileArea area, uint texture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var exiting = new HashSet<TileChunkKey>(_live.Keys);
        var changed = new Dictionary<TileChunkKey, Block>();
        try
        {
            foreach (var chunk in map.Visible(area))
            {
                if (set == _set && texture == _texture && _live.TryGetValue(chunk.Key, out var current)
                    && current.Source == chunk && current.Entities.All(World.Alive))
                {
                    exiting.Remove(chunk.Key);
                    continue;
                }
                var entities = new List<Entity>();
                changed.Add(chunk.Key, new Block(chunk, entities.AsReadOnly()));
                foreach (var e in Spawn(chunk, set, texture)) entities.Add(e);
            }
        }
        catch
        {
            foreach (var block in changed.Values) Release(block);
            throw;
        }
        foreach (var key in exiting)
            if (_live.Remove(key, out var previous)) Release(previous);
        foreach (var (key, block) in changed) _live.Add(key, block);
        (_set, _texture) = (set, texture);
        return changed.Count;
    }

    private void Release(Block block)
    {
        foreach (var entity in block.Entities)
            if (World.Alive(entity)) World.Despawn(entity);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var block in _live.Values) Release(block);
        _live.Clear();
        GC.SuppressFinalize(this);
    }
}
