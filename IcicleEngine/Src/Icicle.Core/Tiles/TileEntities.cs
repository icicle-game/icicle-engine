using System.Numerics;

namespace Icicle.Core;

/// <summary>
/// Keeps the Entities of one sort, Sprites or Colliders, for the blocks of every <see cref="TileMapInstance"/> that are in its area.
/// One that the game takes away stays away until its block is made again.
/// </summary>
internal abstract class TileEntities : IGoesBack
{
    private sealed record Block(TileChunk Tiles, Entity[] Entities);

    private readonly record struct Source(TileMap Map, TileSet Set, TileArea Area, Transform At);

    private sealed record Shown(Source Source, Dictionary<TileChunkKey, Block> Blocks);

    // Neither this nor what it holds is changed once it is here, only replaced.
    private Dictionary<Entity, Shown> _shown = [];

    object IGoesBack.Capture() => _shown;

    void IGoesBack.GoBack(object image) => _shown = (Dictionary<Entity, Shown>)image;

    /// <summary>Where the corner of a map is for what <see cref="Spawn"/> makes; null when it makes nothing for this one.</summary>
    protected abstract Transform? PlaceOf(World world, Entity map, in TileMapInstance instance);

    /// <summary>Makes the Entities of a block.</summary>
    protected abstract IEnumerable<Entity> Spawn(World world, Entity map, Transform at, TileChunk chunk, TileSet set);

    protected void Update(World world, Query<TileMapInstance> maps, AssetStore assets, SystemLogger log)
    {
        if (_shown.Count == 0 && !maps.Any()) return;

        // What can be wrong with a map shows before the first tile is made, or an error would leave tiles that nobody takes away.
        var wanted = new List<(Entity Entity, Source Source)>();
        foreach (var (entity, instance) in maps)
        {
            if (PlaceOf(world, entity, instance) is not { } at) continue;
            var map = assets.GetData<TileMap>(instance.Map);
            if (map is { TileSetHandle: 0, IsMissingSetTold: false, Chunks.Count: > 0 })
            {
                map.IsMissingSetTold = true;
                log.Warn($"The Tile Map \"{assets.GetRef(instance.Map)}\" has no Tile Set, so none of its tiles are there. Code that makes a map gives it one with tileSetHandle.");
            }
            if (map is not null && assets.GetData<TileSet>(map.TileSetHandle) is { } set) wanted.Add((entity, new Source(map, set, instance.AreaOf(map), at)));
            else if (_shown.TryGetValue(entity, out var old) && assets.GetState(map?.TileSetHandle ?? instance.Map) == AssetState.Loading) wanted.Add((entity, old.Source));
        }
        var next = new Dictionary<Entity, Shown>();
        foreach (var (entity, source) in wanted)
        {
            var old = _shown.GetValueOrDefault(entity);
            if (old?.Source == source)
            {
                next[entity] = old;
                continue;
            }
            var stays = old is not null && (old.Source.Set, old.Source.At) == (source.Set, source.At);
            var blocks = new Dictionary<TileChunkKey, Block>();
            foreach (var chunk in source.Map.Visible(source.Area))
            {
                blocks[chunk.Key] = stays && old!.Blocks.TryGetValue(chunk.Key, out var block) && block.Tiles == chunk
                    ? block
                    : new Block(chunk, [.. Spawn(world, entity, source.At, chunk, source.Set)]);
            }
            next[entity] = new Shown(source, blocks);
        }
        foreach (var (entity, old) in _shown)
        {
            var now = next.GetValueOrDefault(entity);
            if (ReferenceEquals(now, old)) continue;
            foreach (var (key, block) in old.Blocks)
            {
                if (ReferenceEquals(now?.Blocks.GetValueOrDefault(key), block)) continue;
                foreach (var gone in block.Entities)
                {
                    if (world.Alive(gone)) world.Despawn(gone);
                }
            }
        }
        _shown = next;
    }
}
