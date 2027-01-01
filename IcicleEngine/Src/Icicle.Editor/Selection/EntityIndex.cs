using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Selection;

/// <summary>Snapshot of entities, parent/child hierarchy, Scene Ids, and sorted component names for one App.</summary>
public sealed class EntityIndex
{
    private readonly HashSet<ulong> _instances;
    // The tiles of a ground or a Tile Map and the trees on it: thousands that nobody wants to scroll past. They are not listed.
    private readonly HashSet<ulong> _pieces = [];
    private readonly Dictionary<ulong, ulong> _parent;
    private readonly Dictionary<ulong, ImmutableArray<ulong>> _children;
    private readonly Dictionary<ulong, string> _sceneIds;
    private readonly Dictionary<string, ulong> _entities;
    private readonly Dictionary<ulong, ImmutableArray<string>> _components;

    public ImmutableArray<ulong> Order { get; }
    public ImmutableArray<string> Selectable { get; }

    public EntityIndex(
        ImmutableArray<ulong> order,
        HashSet<ulong> instances,
        Dictionary<ulong, ulong> parent,
        Dictionary<ulong, ImmutableArray<ulong>> children,
        Dictionary<ulong, string> sceneIds,
        Dictionary<string, ulong> entities,
        Dictionary<ulong, ImmutableArray<string>> components)
    {
        _instances = instances;
        _parent = parent;
        _children = children;
        _sceneIds = sceneIds;
        _entities = entities;
        _components = components;
        foreach (var e in order)
        {
            if (ComponentsOf(e) is var names && (names.Contains("icicle.TerrainTile") || names.Contains("icicle.PlantTrunk") || names.Contains("icicle.TileMapPiece"))) _pieces.Add(e);
        }
        Order = _pieces.Count == 0 ? order : order.RemoveAll(_pieces.Contains);

        var selectable = ImmutableArray.CreateBuilder<string>();
        foreach (var e in Order)
        {
            if (_sceneIds.TryGetValue(e, out var id) && Promoted(e) == e)
                selectable.Add(id);
        }
        Selectable = selectable.ToImmutable();
    }

    public string? SceneIdOf(ulong entity) =>
        _sceneIds.TryGetValue(entity, out var id) ? id : null;

    public ulong? EntityOf(string id)
    {
        if (SelectionIds.TryParseEntityNumber(id, out var num))
            return _components.ContainsKey(num) ? num : null;
        return _entities.TryGetValue(id, out var entity) ? entity : null;
    }

    public string IdOf(ulong entity) =>
        SelectionIds.ForEntity(entity, SceneIdOf(entity));

    /// <summary>Whether it is a tile of a ground or a tree on it, which are in no list.</summary>
    public bool IsPiece(ulong entity) => _pieces.Contains(entity);

    /// <summary>
    /// Returns the outermost <c>icicle.SceneInstance</c> ancestor, or <paramref name="entity"/> itself. A tile stands for
    /// the ground it is below.
    /// </summary>
    public ulong Promoted(ulong entity)
    {
        while (_pieces.Contains(entity) && _parent.TryGetValue(entity, out var up)) entity = up;
        var root = entity;
        var current = entity;
        while (_parent.TryGetValue(current, out var ancestor))
        {
            if (_instances.Contains(ancestor)) root = ancestor;
            current = ancestor;
        }
        return root;
    }

    /// <summary>All descendant entities under a <c>icicle.SceneInstance</c>; under a ground its tiles.</summary>
    public ImmutableArray<ulong> Derived(ulong entity)
    {
        var list = ImmutableArray.CreateBuilder<ulong>();
        CollectBelow(entity, list, all: _instances.Contains(entity));
        return list.ToImmutable();
    }

    public ulong? ParentOf(ulong entity) =>
        _parent.TryGetValue(entity, out var p) ? p : null;

    public ImmutableArray<ulong> ChildrenOf(ulong entity) =>
        !_children.TryGetValue(entity, out var kids) ? [] : _pieces.Count == 0 ? kids : kids.RemoveAll(_pieces.Contains);

    public ImmutableArray<string> ComponentsOf(ulong entity) =>
        _components.TryGetValue(entity, out var names) ? names : [];

    /// <summary>Maps selection id <paramref name="id"/> from <paramref name="from"/> to its id in <paramref name="to"/>.</summary>
    public static string IdIn(string id, EntityIndex from, EntityIndex to)
    {
        var entity = from.EntityOf(id);
        if (!entity.HasValue) return id;
        var next = to.IdOf(entity.Value);
        return to.EntityOf(next) == entity.Value ? next : id;
    }

    private void CollectBelow(ulong entity, ImmutableArray<ulong>.Builder list, bool all)
    {
        if (!_children.TryGetValue(entity, out var kids)) return;
        foreach (var child in kids)
        {
            if (!all && !_pieces.Contains(child)) continue;
            list.Add(child);
            CollectBelow(child, list, all);
        }
    }
}

/// <summary>Rebuilds <see cref="EntityIndex"/> from the <c>world.hierarchy</c> reply whenever <see cref="WorldCache.Structure"/> advances.</summary>
public sealed class EntityIndexReader
{
    private readonly AppCall _call;
    private readonly WorldCache _cache;
    private readonly Action<EntityIndex?, EntityIndex>? _changed;

    private (int Structure, Task<EntityIndex> Task)? _read;

    public EntityIndex? Last { get; private set; }

    public EntityIndexReader(AppCall call, WorldCache cache, Action<EntityIndex?, EntityIndex>? changed = null)
    {
        _call = call ?? throw new ArgumentNullException(nameof(call));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _changed = changed;
    }

    public Task<EntityIndex> IndexAsync()
    {
        var structure = _cache.Structure;
        if (_read is not { } current || current.Structure != structure || current.Task.IsFaulted || current.Task.IsCanceled)
        {
            var before = _read?.Task;
            var task = RunSerialAsync(before);
            _read = (structure, task);
            return task;
        }
        return current.Task;
    }

    private async Task<EntityIndex> RunSerialAsync(Task<EntityIndex>? before)
    {
        if (before is not null)
            await EditorAsync.IgnoreForQueueAsync(before);
        var next = BuildIndex(await ReadHierarchyAsync());
        var prev = Last;
        Last = next;
        _changed?.Invoke(prev, next);
        return next;
    }

    private async Task<JsonObject?> ReadHierarchyAsync()
    {
        if (!_cache.HasHierarchy && _cache.ActivePull is { } activePull)
            await EditorAsync.IgnoreForQueueAsync(activePull);
        return _cache.HasHierarchy
            ? _cache.HierarchyRead
            : await _call("world.hierarchy", null) as JsonObject;
    }

    private static EntityIndex BuildIndex(JsonObject? hierarchy)
    {
        var order = ImmutableArray.CreateBuilder<ulong>();
        var instances = new HashSet<ulong>();
        var parent = new Dictionary<ulong, ulong>();
        var childrenLists = new Dictionary<ulong, List<ulong>>();
        var sceneIds = new Dictionary<ulong, string>();
        var entities = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var names = new Dictionary<ulong, ImmutableArray<string>>();

        foreach (var item in hierarchy?["entities"] as JsonArray ?? [])
        {
            if (item is not JsonObject row) continue;
            var entity = WorldCache.ReadEntity(row["entity"]);
            order.Add(entity);
            var comps = ImmutableArray.CreateBuilder<string>();
            foreach (var n in row["components"] as JsonArray ?? [])
            {
                if (JsonNodeHelpers.TryGetString(n, out var c)) comps.Add(c);
            }
            names[entity] = comps.ToImmutable();
            if (JsonNodeHelpers.TryGetBool(row["sceneInstance"], out var inst) && inst)
                instances.Add(entity);
            if (row["parent"] is { } up)
            {
                var p = WorldCache.ReadEntity(up);
                parent[entity] = p;
                if (!childrenLists.TryGetValue(p, out var list))
                {
                    list = [];
                    childrenLists[p] = list;
                }
                list.Add(entity);
            }
            if (JsonNodeHelpers.TryGetString(row["sceneId"], out var sid))
            {
                sceneIds[entity] = sid;
                entities[sid] = entity;
            }
        }

        var children = new Dictionary<ulong, ImmutableArray<ulong>>(childrenLists.Count);
        foreach (var (k, v) in childrenLists)
            children[k] = [.. v];

        return new EntityIndex(order.ToImmutable(), instances, parent, children, sceneIds, entities, names);
    }
}
