using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Selection;

/// <summary>Snapshot of entities, parent/child hierarchy, Scene Ids, and sorted component names for one App.</summary>
public sealed class EntityIndex
{
    private readonly HashSet<ulong> _instances;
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
        Order = order;
        _instances = instances;
        _parent = parent;
        _children = children;
        _sceneIds = sceneIds;
        _entities = entities;
        _components = components;

        var selectable = ImmutableArray.CreateBuilder<string>();
        foreach (var e in order)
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

    /// <summary>Returns the outermost <c>icicle.SceneInstance</c> ancestor, or <paramref name="entity"/> itself.</summary>
    public ulong Promoted(ulong entity)
    {
        var root = entity;
        var current = entity;
        while (_parent.TryGetValue(current, out var ancestor))
        {
            if (_instances.Contains(ancestor)) root = ancestor;
            current = ancestor;
        }
        return root;
    }

    /// <summary>All descendant entities under a <c>icicle.SceneInstance</c>, or empty when not an instance.</summary>
    public ImmutableArray<ulong> Derived(ulong entity)
    {
        if (!_instances.Contains(entity)) return [];
        var list = ImmutableArray.CreateBuilder<ulong>();
        CollectBelow(entity, list);
        return list.ToImmutable();
    }

    public ulong? ParentOf(ulong entity) =>
        _parent.TryGetValue(entity, out var p) ? p : null;

    public ImmutableArray<ulong> ChildrenOf(ulong entity) =>
        _children.TryGetValue(entity, out var kids) ? kids : [];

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

    private void CollectBelow(ulong entity, ImmutableArray<ulong>.Builder list)
    {
        if (!_children.TryGetValue(entity, out var kids)) return;
        foreach (var child in kids)
        {
            list.Add(child);
            CollectBelow(child, list);
        }
    }
}

/// <summary>Incrementally refreshes <see cref="EntityIndex"/> whenever <see cref="WorldCache.Structure"/> advances.</summary>
public sealed class EntityIndexReader
{
    private const int PageSize = 1000;

    private sealed record Row(ulong Entity, string? SceneId, ulong? Parent, ImmutableArray<string> Names);

    private readonly AppCall _call;
    private readonly WorldCache _cache;
    private readonly Action<EntityIndex?, EntityIndex>? _changed;

    private (int Structure, Task<EntityIndex> Task)? _read;
    private (int Structure, Dictionary<ulong, Row> Map)? _rows;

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
        if (_read is not { } current || current.Structure != structure)
        {
            var before = _read?.Task;
            var task = RunSerialAsync(before, structure);
            _read = (structure, task);
            return task;
        }
        return current.Task;
    }

    private async Task<EntityIndex> RunSerialAsync(Task<EntityIndex>? before, int structure)
    {
        if (before is not null)
            await EditorAsync.IgnoreForQueueAsync(before);
        try
        {
            var next = await RereadAsync(structure);
            var prev = Last;
            Last = next;
            _changed?.Invoke(prev, next);
            return next;
        }
        catch (Exception)
        {
            _rows = null;
            throw;
        }
    }

    private async Task<EntityIndex> RereadAsync(int structure)
    {
        var kept = _rows;
        var touched = kept is { } k ? _cache.TouchedSince(k.Structure) : null;
        Task<Dictionary<ulong, Row>> rowsTask;
        if (kept is { } prev && touched is not null)
        {
            rowsTask = RereadRowsAsync(prev.Map, touched);
        }
        else
        {
            rowsTask = ReadAllRowsAsync();
        }
        Dictionary<ulong, Row> map;
        ImmutableArray<ulong> order;
        if (_cache.HasHierarchy)
        {
            order = _cache.Hierarchy;
            map = await rowsTask;
        }
        else if (_cache.ActivePull is { } activePull)
        {
            await Task.WhenAll(rowsTask, EditorAsync.IgnoreForQueueAsync(activePull));
            map = rowsTask.Result;
            order = _cache.HasHierarchy
                ? _cache.Hierarchy
                : WorldCache.ReadHierarchyOrder(await _call("world.hierarchy", null) as JsonObject);
        }
        else
        {
            var orderTask = _call("world.hierarchy", null);
            await Task.WhenAll(rowsTask, orderTask);
            map = rowsTask.Result;
            order = WorldCache.ReadHierarchyOrder(orderTask.Result as JsonObject);
        }
        _rows = (structure, map);
        return BuildIndex(map, order);
    }

    private async Task<Dictionary<ulong, Row>> ReadAllRowsAsync()
    {
        var map = new Dictionary<ulong, Row>();
        string? cursor = null;
        do
        {
            var p = new JsonObject
            {
                ["with"] = new JsonArray(),
                ["select"] = new JsonArray((JsonNode?)JsonValue.Create("icicle.ChildOf")),
                ["names"] = true,
                ["limit"] = PageSize,
            };
            if (cursor is not null) p["cursor"] = cursor;
            var page = await _call("world.query", p) as JsonObject;
            if (page?["entities"] is JsonArray entities)
            {
                foreach (var item in entities)
                {
                    if (item is not JsonObject ro) continue;
                    var entity = WorldCache.ReadEntity(ro["entity"]);
                    var sceneId = JsonNodeHelpers.TryGetString(ro["sceneId"], out var sid) ? sid : null;
                    ulong? parent = null;
                    if (ro["components"] is JsonObject comps &&
                        comps["icicle.ChildOf"] is JsonObject co &&
                        co["parent"] is not null)
                    {
                        parent = WorldCache.ReadEntity(co["parent"]);
                    }
                    var names = ImmutableArray.CreateBuilder<string>();
                    if (ro["names"] is JsonArray na)
                    {
                        foreach (var n in na)
                        {
                            if (JsonNodeHelpers.TryGetString(n, out var s)) names.Add(s);
                        }
                    }
                    map[entity] = new Row(entity, sceneId, parent, names.ToImmutable());
                }
            }
            cursor = page is not null && JsonNodeHelpers.TryGetString(page["next"], out var nxt) ? nxt : null;
        } while (cursor is not null);
        return map;
    }

    private async Task<Dictionary<ulong, Row>> RereadRowsAsync(Dictionary<ulong, Row> map, IReadOnlySet<ulong> entities)
    {
        var tasks = entities.Select(async entity =>
        {
            JsonObject? read;
            try
            {
                read = await _call("world.get_components", new JsonObject { ["entity"] = entity }) as JsonObject;
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("entity_index.get_components", ex);
                read = null;
            }
            return (entity, read);
        });
        foreach (var (entity, read) in await Task.WhenAll(tasks))
        {
            if (read is null)
            {
                map.Remove(entity);
                continue;
            }
            var comps = read["components"] as JsonObject ?? new JsonObject();
            var sceneId = JsonNodeHelpers.TryGetString(read["sceneId"], out var sid) ? sid : null;
            ulong? parent = comps["icicle.ChildOf"] is JsonObject co && co["parent"] is not null
                ? WorldCache.ReadEntity(co["parent"])
                : null;
            var sorted = comps.Select(static kv => kv.Key).OrderBy(static k => k, StringComparer.Ordinal).ToImmutableArray();
            map[entity] = new Row(entity, sceneId, parent, sorted);
        }
        return map;
    }

    private static EntityIndex BuildIndex(Dictionary<ulong, Row> rows, ImmutableArray<ulong> order)
    {
        var instances = new HashSet<ulong>();
        var parent = new Dictionary<ulong, ulong>();
        var childrenLists = new Dictionary<ulong, List<ulong>>();
        var sceneIds = new Dictionary<ulong, string>();
        var entities = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var names = new Dictionary<ulong, ImmutableArray<string>>(rows.Count);

        foreach (var row in rows.Values)
        {
            names[row.Entity] = row.Names;
            if (row.Names.Contains("icicle.SceneInstance", StringComparer.Ordinal))
                instances.Add(row.Entity);
            if (row.Parent.HasValue)
                parent[row.Entity] = row.Parent.Value;
            if (row.SceneId is not null)
            {
                sceneIds[row.Entity] = row.SceneId;
                entities[row.SceneId] = row.Entity;
            }
        }

        foreach (var e in order)
        {
            if (!parent.TryGetValue(e, out var up)) continue;
            if (!childrenLists.TryGetValue(up, out var list))
            {
                list = [];
                childrenLists[up] = list;
            }
            list.Add(e);
        }

        var children = new Dictionary<ulong, ImmutableArray<ulong>>(childrenLists.Count);
        foreach (var (k, v) in childrenLists)
            children[k] = [.. v];

        return new EntityIndex(order, instances, parent, children, sceneIds, entities, names);
    }
}
