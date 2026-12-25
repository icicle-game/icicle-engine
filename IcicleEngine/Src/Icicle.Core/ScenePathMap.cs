using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Where a relative Scene Id path under a Scene Instance comes from.</summary>
internal enum ScenePathSource
{
    /// <summary>An Entity of the Scene; for a Scene Variant, one it inherits from its base chain.</summary>
    Base,
    /// <summary>An Entity a Scene Variant declares itself, on top of its base.</summary>
    Variant,
    /// <summary>An Entity of a nested Scene Instance's Scene, with that instance's own overrides applied.</summary>
    NestedInstance,
    /// <summary>An Entity the overrides add; its definition is its added Components.</summary>
    AddedEntity,
}

/// <summary>
/// What one relative Scene Id path refers to: the nested Scene Instances it is inside (<see cref="Owners"/>, as paths,
/// outermost first), where it comes from, and its definition before the map's overrides: <see cref="Components"/> at
/// current versions, plus the Components they require without listing them.
/// </summary>
internal sealed record ScenePath(string Path, ScenePathSource Source, IReadOnlyList<string> Owners, int AddedIndex = -1)
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.Ordinal);

    public JsonObject Components { get; init; } = [];
    public IReadOnlySet<string> ImplicitRequired { get; init; } = None;

    /// <summary>True unless the overrides add this very Entity; inside an instance they add, that instance's Scene defines it.</summary>
    public bool InBase => Source != ScenePathSource.AddedEntity;

    /// <summary>True when this path is <paramref name="owner"/> or, by its own owner chain, inside it.</summary>
    public bool IsAtOrUnder(string owner) =>
        string.Equals(Path, owner, StringComparison.Ordinal) || Owners.Contains(owner, StringComparer.Ordinal);

    /// <summary>True when the definition holds the Component, listed or required without being listed.</summary>
    public bool Defines(string componentId) => Components.ContainsKey(componentId) || ImplicitRequired.Contains(componentId);
}

/// <summary>
/// The relative Scene Id paths under a Scene with one Scene Overrides set applied: what each path refers to
/// (<see cref="Find"/>), which nested Scene Instances a path is inside (<see cref="OwnersOf"/>), and where each added
/// Entity lands (<see cref="Added"/>). Built from Scene documents only, never from spawned Entities. A path the map does
/// not hold is stale.
/// </summary>
/// <remarks>
/// A path is an Entity id of the Scene, or the longest prefix that names a Scene Instance, a slash, and a path inside
/// that instance's Scene with the instance's own overrides applied. An added Entity lands in the innermost instance its
/// parent chain ends in, under its id with each owner's id prefix dropped in turn. Nested Scenes are resolved on first use.
/// </remarks>
internal sealed class ScenePathMap
{
    private readonly Level? _top;
    private readonly SceneOverrideSet _overrides;
    private readonly Dictionary<string, ScenePath?> _found = new(StringComparer.Ordinal);
    private ScenePath?[]? _added;
    private (Dictionary<string, int> IndexById, string?[] AnchorParents)? _chains;
    private HashSet<string>? _madeInstances;
    private readonly Dictionary<string, Level> _madeLevels = new(StringComparer.Ordinal);

    /// <summary>A map holding exactly <paramref name="paths"/>; added Entities are the rows with an <see cref="ScenePath.AddedIndex"/>.</summary>
    internal ScenePathMap(IEnumerable<ScenePath> paths)
    {
        _overrides = SceneOverrideSet.Empty;
        var added = new List<ScenePath>();
        foreach (var p in paths)
        {
            _found[p.Path] = p;
            if (p.AddedIndex >= 0) added.Add(p);
        }
        _added = [.. added.OrderBy(static p => p.AddedIndex)];
    }

    private ScenePathMap(Level? top, SceneOverrideSet overrides)
    {
        _top = top;
        _overrides = overrides;
    }

    /// <summary>
    /// The paths under Scene Instance <paramref name="instance"/>: its Scene with its own Scene Overrides. An instance whose
    /// Scene is not Ready has no paths, so every override on it is stale.
    /// </summary>
    internal static ScenePathMap Of(World world, Entity instance)
    {
        var scene = world.Get(instance, SceneComponents.SceneInstance) is { } si ? (uint)si["scene"]! : 0u;
        var overrides = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides) ?? SceneOverrideSet.Empty;
        var assets = AssetStore.Of(world);
        if (scene == 0u || assets is null || assets.GetState(new AssetHandle(scene)) != AssetState.Ready)
            return new ScenePathMap(top: null, overrides);
        return new ScenePathMap(new Level(world, () => Load(world, assets, scene, at: "scene"), prefix: "", owners: [], depth: 0), overrides);
    }

    /// <summary>The paths under Scene <paramref name="sceneRef"/> with <paramref name="overrides"/>; nothing is read until a path needs it.</summary>
    internal static ScenePathMap OfScene(World world, string? sceneRef, SceneOverrideSet overrides, string at)
    {
        if (string.IsNullOrEmpty(sceneRef)) return new ScenePathMap(top: null, overrides);
        return new ScenePathMap(new Level(world, () => Load(world, sceneRef, at), prefix: "", owners: [], depth: 0), overrides);
    }

    /// <summary>The paths of the resolved Scene document <paramref name="doc"/> with <paramref name="overrides"/>.</summary>
    internal static ScenePathMap OfDocument(World world, JsonObject doc, SceneOverrideSet overrides) =>
        new(new Level(world, () => (doc, null), prefix: "", owners: [], depth: 0), overrides);

    /// <summary>The paths of the Scene file document <paramref name="source"/>, a Scene Variant with its base, with <paramref name="overrides"/>.</summary>
    internal static ScenePathMap OfSource(World world, JsonObject source, SceneOverrideSet overrides) =>
        new(new Level(world, () => Resolve(world, source, self: null, "The source Scene"), prefix: "", owners: [], depth: 0), overrides);

    /// <summary>The same Scene with <paramref name="overrides"/> in place of this map's overrides; resolved Scenes are shared.</summary>
    internal ScenePathMap WithOverrides(SceneOverrideSet overrides) => new(_top, overrides);

    /// <summary>What <paramref name="path"/> refers to: an Entity of the Scene first, else an added Entity; null when stale.</summary>
    internal ScenePath? Find(string path)
    {
        if (_found.TryGetValue(path, out var hit)) return hit;
        var found = _top?.Resolve(path, Made).Path;
        if (found is null)
        {
            for (var i = 0; i < AddedCount; i++)
            {
                if (!string.Equals(Added(i).Path, path, StringComparison.Ordinal)) continue;
                found = Added(i);
                break;
            }
        }
        _found[path] = found;
        return found;
    }

    /// <summary>The nested Scene Instances <paramref name="path"/> is inside, as paths, outermost first, whether or not it exists.</summary>
    internal IReadOnlyList<string> OwnersOf(string path) =>
        _top is not null ? _top.Resolve(path, Made).Owners : Find(path)?.Owners ?? [];

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="owner"/>, or <paramref name="owner"/> is a Scene Instance the
    /// path is inside, stale paths included. A path that only shares <paramref name="owner"/>'s string prefix is not. Only
    /// the Scenes on <paramref name="owner"/>'s chain are read.
    /// </summary>
    internal bool IsAtOrUnder(string path, string owner)
    {
        if (string.Equals(path, owner, StringComparison.Ordinal)) return true;
        if (!path.StartsWith(owner + "/", StringComparison.Ordinal)) return false;
        return _top is not null ? _top.IsInside(path, owner, Made) : OwnersOf(path).Contains(owner, StringComparer.Ordinal);
    }

    /// <summary>
    /// The outermost Scene Instance <paramref name="path"/> is inside and the path inside it, whether or not that exists; null
    /// for an Entity of the Scene itself and for a path inside no instance. No nested Scene is read.
    /// </summary>
    internal (string Owner, string Inner)? OuterOwner(string path) =>
        _top is not null && _top.TrySplit(path, Made, out var owner, out var rest) ? (owner, rest) : null;

    /// <summary>
    /// The outermost Scene Instance added Entity <paramref name="index"/> lands in, null when it is an Entity of the Scene
    /// itself. No nested Scene is read.
    /// </summary>
    internal string? OuterOwnerOfAdded(int index)
    {
        if (Anchor(index) is not { } anchor || _top is null) return null;
        if (_top.IsOwner(anchor) || MadeInstances.Contains(anchor)) return anchor;
        return _top.TrySplit(anchor, MadeFromBase, out var owner, out _) ? owner : null;
    }

    /// <summary>The parent of Entity <paramref name="id"/> of the Scene itself, or null.</summary>
    internal string? ParentOf(string id) => _top?.ParentOf(id);

    /// <summary>The Entities of the Scene itself that the overrides remove, with everything below them.</summary>
    internal HashSet<string> Removed()
    {
        var removed = new HashSet<string>(StringComparer.Ordinal);
        if (_top is null) return removed;
        var pending = new Stack<string>(_overrides.RemovedEntities.Where(_top.Has));
        while (pending.TryPop(out var id))
        {
            if (!removed.Add(id)) continue;
            foreach (var child in _top.ChildrenOf(id)) pending.Push(child);
        }
        return removed;
    }

    /// <summary>Where added Entity <paramref name="index"/> of the overrides lands; only its own parent chain is resolved.</summary>
    internal ScenePath Added(int index)
    {
        _added ??= new ScenePath?[_overrides.AddedEntities.Count];
        return _added[index] ??= Land(index);
    }

    private int AddedCount => _added?.Length ?? _overrides.AddedEntities.Count;

    /// <summary>The local ids of <paramref name="owners"/>: each owner's path without its parent owner's path.</summary>
    internal static List<string> LocalIds(IReadOnlyList<string> owners)
    {
        var ids = new List<string>(owners.Count);
        for (var i = 0; i < owners.Count; i++)
            ids.Add(i == 0 ? owners[0] : owners[i][(owners[i - 1].Length + 1)..]);
        return ids;
    }

    /// <summary>
    /// Splits <paramref name="path"/> at its longest prefix for which <paramref name="isInstance"/> holds:
    /// the Scene Instance that owns the path and the path inside it.
    /// </summary>
    internal static bool TrySplit(string path, Func<string, bool> isInstance, out string owner, out string rest)
    {
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            if (!isInstance(path[..slash])) continue;
            owner = path[..slash];
            rest = path[(slash + 1)..];
            return true;
        }
        owner = rest = string.Empty;
        return false;
    }

    private (Dictionary<string, int> IndexById, string?[] AnchorParents) Chains =>
        _chains ??= SceneOverrides.ComputeAddedEntityAnchors(_overrides.AddedEntities);

    // The parent that added Entity's chain of added parents ends in, which is a path of the Scene.
    private string? Anchor(int index) => Chains.AnchorParents[index];

    private ScenePath Land(int index)
    {
        var added = _overrides.AddedEntities[index];
        IReadOnlyList<string> owners = [];
        if (Anchor(index) is { } anchor && _top is not null)
        {
            // An anchor below an added Scene Instance never spawns (its parent is missing), so landings skip added owners
            // and never wait on each other.
            var (anchorOwners, anchorPath) = _top.Resolve(anchor, MadeFromBase);
            owners = (anchorPath is not null && _top.IsInstance(anchorPath.Components)) || MadeInstances.Contains(anchor)
                ? [.. anchorOwners, anchor]
                : anchorOwners;
        }
        var path = owners.Count == 0
            ? added.Id
            : $"{owners[^1]}/{SceneOverrides.StripOwnerChainPrefixes(added.Id, LocalIds(owners))}";
        return new ScenePath(path, ScenePathSource.AddedEntity, owners, index) { Components = (JsonObject)added.Components.DeepClone() };
    }

    /// <summary>
    /// The inside of <paramref name="id"/> in <paramref name="level"/> when the overrides make it a Scene Instance that owns the
    /// paths below it, else null: a base Entity of the Scene they give a Scene Instance Component, or an added Entity that is a
    /// Scene Instance, where it lands. Its Scene is read on first use.
    /// </summary>
    private Level? Made(Level level, string id)
    {
        if (MadeFromBase(level, id) is { } fromBase) return fromBase;
        return AddedInstanceAt(level.Owners, id) is { } index
            ? MadeLevel(level, id, () => _overrides.AddedEntities[index].Components)
            : null;
    }

    private Level? MadeFromBase(Level level, string id) =>
        level.Owners.Count == 0 && MadeInstances.Contains(id) ? MadeLevel(level, id, () => level.Overridden(id, _overrides)) : null;

    private Level MadeLevel(Level level, string id, Func<JsonObject> components)
    {
        var path = level.Prefix + id;
        if (!_madeLevels.TryGetValue(path, out var made)) _madeLevels[path] = made = level.Inside(id, components);
        return made;
    }

    private int? AddedInstanceAt(IReadOnlyList<string> owners, string id)
    {
        if (owners.Count == 0)
        {
            // An added Entity that lands in the Scene itself keeps its id.
            return Chains.IndexById.TryGetValue(id, out var index) && _top!.IsInstance(_overrides.AddedEntities[index].Components) &&
                OuterOwnerOfAdded(index) is null
                    ? index
                    : null;
        }
        for (var i = 0; i < _overrides.AddedEntities.Count; i++)
        {
            var added = _overrides.AddedEntities[i];
            // Landing only drops owner prefixes from an id, so only ids ending in this one are resolved.
            if (!(added.Id == id || added.Id.EndsWith("/" + id, StringComparison.Ordinal)) || !_top!.IsInstance(added.Components)) continue;
            var landing = Added(i);
            if (landing.Path == $"{owners[^1]}/{id}" && landing.Owners.SequenceEqual(owners, StringComparer.Ordinal)) return i;
        }
        return null;
    }

    // Entities of the Scene that the overrides themselves turn into Scene Instances; paths below them belong to them.
    private HashSet<string> MadeInstances
    {
        get
        {
            if (_madeInstances is not null) return _madeInstances;
            _madeInstances = new HashSet<string>(StringComparer.Ordinal);
            if (_top is null) return _madeInstances;
            foreach (var (path, ov) in _overrides.Entities)
            {
                if (ov.Add.Keys.Concat(ov.Set.Keys).Any(_top.IsInstanceComponent) && _top.Has(path))
                    _madeInstances.Add(path);
            }
            return _madeInstances;
        }
    }

    private static (JsonObject Doc, IReadOnlySet<string>? VariantOwn) Load(World world, string sceneRef, string at)
    {
        var assets = AssetStore.Of(world) ?? throw new SceneError(at, "cannot resolve a Scene without an AssetStore");
        var handle = assets.Lookup(sceneRef) is { } h and not 0u
            ? h
            : throw new SceneError(at, $"refers to Scene \"{sceneRef}\", which is not loaded");
        return Load(world, assets, handle, at);
    }

    private static (JsonObject Doc, IReadOnlySet<string>? VariantOwn) Load(World world, AssetStore assets, uint scene, string at)
    {
        var info = assets.GetInfo(scene) ?? throw new SceneError(at, $"refers to unknown Scene handle {scene}");
        if (info.State == AssetState.Loading) throw new SceneNotReadyException($"Scene {info.Ref} is still loading.");
        if (info.State == AssetState.Failed) throw new SceneError(at, $"Scene {info.Ref} failed: {info.Error}");
        if (info.State == AssetState.Released) throw new SceneError(at, $"Scene {info.Ref} is released");
        var raw = SceneSpawn.Document(assets, scene) ?? throw new SceneError(at, $"decoded Scene {info.Ref} is invalid");
        return Resolve(world, raw, scene, $"Scene {info.Ref}");
    }

    private static (JsonObject Doc, IReadOnlySet<string>? VariantOwn) Resolve(World world, JsonObject raw, uint? self, string what)
    {
        var resolved = SceneCodec.ResolveSceneDocument(world, raw, self);
        if (resolved.Status == SceneResolveStatus.NotReady) throw new SceneNotReadyException(resolved.Reason ?? $"{what} is not ready.");

        HashSet<string>? own = null;
        if (raw.ContainsKey("base") && raw["entities"] is JsonArray ownEntities)
        {
            own = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in ownEntities)
            {
                if (item is JsonObject eo && JsonSchemaValidator.TryGetString(eo["id"], out var id)) own.Add(id);
            }
        }
        return (resolved.Document!, own);
    }

    /// <summary>One Scene document's Entities, under <c>prefix</c>, with its nested Scene Instances resolved on first use.</summary>
    private sealed class Level(World world, Func<(JsonObject Doc, IReadOnlySet<string>? VariantOwn)> load, string prefix, IReadOnlyList<string> owners, int depth)
    {
        private readonly Dictionary<string, Level> _nested = new(StringComparer.Ordinal);
        private Dictionary<string, JsonObject>? _entities;
        private Dictionary<string, (ComponentDefinition Component, int Version)>? _versions;
        private IReadOnlySet<string>? _variantOwn;
        private ILookup<string, string>? _children;

        internal IReadOnlyList<string> Owners => owners;
        internal string Prefix => prefix;

        /// <summary>The owners of <paramref name="relPath"/> and what it refers to in this document or a nested one.</summary>
        internal (IReadOnlyList<string> Owners, ScenePath? Path) Resolve(string relPath, Func<Level, string, Level?> made)
        {
            if (Entities().TryGetValue(relPath, out var comps)) return (owners, Entry(relPath, comps));
            return TrySplit(relPath, made, out var owner, out var rest) ? NestedIn(owner, made).Resolve(rest, made) : (owners, null);
        }

        /// <summary>
        /// True when <paramref name="relPath"/>, a path in this document, is inside Scene Instance <paramref name="owner"/>, a full
        /// path the full form of <paramref name="relPath"/> starts with. Stops, without reading another Scene, once the chain leaves
        /// <paramref name="owner"/>'s.
        /// </summary>
        internal bool IsInside(string relPath, string owner, Func<Level, string, Level?> made)
        {
            if (!TrySplit(relPath, made, out var instance, out var rest)) return false;
            var at = prefix + instance;
            if (string.Equals(at, owner, StringComparison.Ordinal)) return true;
            // An owner that is an Entity of this document, or not below this instance, is not on the path's chain.
            if (Has(owner[prefix.Length..]) || !owner.StartsWith(at + "/", StringComparison.Ordinal)) return false;
            return NestedIn(instance, made).IsInside(rest, owner, made);
        }

        /// <summary>Splits <paramref name="relPath"/>, unless it is an Entity of this document, at the instance in this document that owns it.</summary>
        internal bool TrySplit(string relPath, Func<Level, string, Level?> made, out string instance, out string rest)
        {
            instance = rest = string.Empty;
            return !Has(relPath) && ScenePathMap.TrySplit(relPath, id => IsOwner(id) || made(this, id) is not null, out instance, out rest);
        }

        internal bool Has(string id) => Entities().ContainsKey(id);

        internal string? ParentOf(string id) =>
            Entities().TryGetValue(id, out var comps) && comps[CoreComponents.ChildOf.Id] is JsonObject childOf &&
            JsonSchemaValidator.TryGetString(childOf["parent"], out var parent) && parent.Length > 0
                ? parent
                : null;

        internal IEnumerable<string> ChildrenOf(string id) =>
            (_children ??= Entities().Keys.Where(k => ParentOf(k) is not null).ToLookup(k => ParentOf(k)!, StringComparer.Ordinal))[id];

        internal bool IsInstanceComponent(string componentId) =>
            SceneOverrides.BuildComponentMap(world.Registry).TryGetValue(componentId, out var c) && SceneOverrides.IsOverrideableSceneInstance(c);

        /// <summary>True when <paramref name="components"/> make an Entity a Scene Instance, which owns the paths below it.</summary>
        internal bool IsInstance(JsonObject components)
        {
            foreach (var (cid, _) in components)
            {
                if (IsInstanceComponent(cid)) return true;
            }
            return false;
        }

        /// <summary>True when Entity <paramref name="id"/> of this document is a Scene Instance.</summary>
        internal bool IsOwner(string id) => Entities().TryGetValue(id, out var comps) && IsInstance(comps);

        private Dictionary<string, JsonObject> Entities()
        {
            if (_entities is not null) return _entities;
            var entities = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var (doc, variantOwn) = load();
            _versions = ValueCodec.ValidateComponentVersions(doc["components"], "components", WorldHasher.GetCoverage(world.Registry).Components);
            _variantOwn = variantOwn;
            if (doc["entities"] is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (item is JsonObject eo && JsonSchemaValidator.TryGetString(eo["id"], out var id))
                        entities.TryAdd(id, eo["components"] as JsonObject ?? []);
                }
            }
            return _entities = entities;
        }

        private ScenePath Entry(string relPath, JsonObject comps)
        {
            var source = owners.Count > 0 ? ScenePathSource.NestedInstance
                : _variantOwn?.Contains(relPath) == true ? ScenePathSource.Variant
                : ScenePathSource.Base;
            var migrated = new JsonObject();
            var implicitRequired = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (cid, raw) in comps)
            {
                if (_versions is null || !_versions.TryGetValue(cid, out var info)) continue;
                var (c, version) = info;
                migrated[cid] = ValueCodec.Migrate(version, c.Version, c.Migrations, raw);
                foreach (var req in ValueCodec.RequiredBy(c)) implicitRequired.Add(req.Id);
            }
            return new ScenePath(prefix + relPath, source, owners) { Components = migrated, ImplicitRequired = implicitRequired };
        }

        // What the overrides make of an instance wins over what this document says it is.
        private Level NestedIn(string id, Func<Level, string, Level?> made)
        {
            if (made(this, id) is { } fromOverrides) return fromOverrides;
            if (!_nested.TryGetValue(id, out var nested)) _nested[id] = nested = Inside(id, () => Entities()[id]);
            return nested;
        }

        /// <summary>The inside of Scene Instance <paramref name="id"/> of this document, whose Components are <paramref name="components"/>.</summary>
        internal Level Inside(string id, Func<JsonObject> components)
        {
            var at = prefix + id;
            return new Level(world, () => LoadNested(components(), at), at + "/", [.. owners, at], depth + 1);
        }

        /// <summary>The Components of Entity <paramref name="id"/> of this document with its entry in <paramref name="overrides"/> applied.</summary>
        internal JsonObject Overridden(string id, SceneOverrideSet overrides)
        {
            var compById = SceneOverrides.BuildComponentMap(world.Registry);
            var comps = Entry(id, Entities()[id]).Components;
            SceneOverrides.ApplyEntityOverrideInPlace(world, compById, comps, overrides.Entities[id], (cid, raw) =>
            {
                var c = compById[cid];
                return ValueCodec.Migrate(overrides.Versions.GetValueOrDefault(cid, c.Version), c.Version, c.Migrations, raw);
            }, [], $"overrides.entities.{id}");
            return comps;
        }

        // An instance without a Scene has nothing inside it.
        private (JsonObject Doc, IReadOnlySet<string>? VariantOwn) LoadNested(JsonObject comps, string at)
        {
            if (depth >= SceneCodec.MaxVariantDepth)
                throw new SceneError(at, $"nests Scene Instances deeper than {SceneCodec.MaxVariantDepth}");
            if (SceneOverrides.SceneRefOf(comps) is not { Length: > 0 } sceneRef) return ([], null);
            var (doc, _) = Load(world, sceneRef, at);
            if (comps[SceneComponents.SceneOverrides.Id] is { } ovNode &&
                SceneOverrideSet.FromJson(ovNode, $"{at}.{SceneComponents.SceneOverrides.Id}") is { IsEmpty: false } own)
            {
                doc = SceneOverrides.ApplyToDocument(world, doc, own, path: $"{at}.{SceneComponents.SceneOverrides.Id}");
            }
            return (doc, null);
        }
    }
}

/// <summary>A Scene a path runs through is still loading, so the path cannot be resolved yet.</summary>
internal sealed class SceneNotReadyException(string message) : Exception(message);
