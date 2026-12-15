using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Per-entity component overrides targeting a relative <c>Scene Id</c> path within a Scene Instance or Scene Variant.</summary>
public sealed class SceneEntityOverride
{
    public static SceneEntityOverride Empty { get; } = new(null, null, null);

    public IReadOnlyDictionary<string, JsonNode?> Set { get; }
    public IReadOnlyDictionary<string, JsonNode?> Add { get; }
    public IReadOnlyList<string> Remove { get; }
    public bool IsEmpty => Set.Count == 0 && Add.Count == 0 && Remove.Count == 0;

    public SceneEntityOverride(
        IReadOnlyDictionary<string, JsonNode?>? set = null,
        IReadOnlyDictionary<string, JsonNode?>? add = null,
        IReadOnlyList<string>? remove = null)
    {
        var setMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (set is not null)
        {
            foreach (var (k, v) in set.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(k)) continue;
                var cloned = SceneOverrides.CanonicalCloneNonNull(v);
                if (cloned is JsonObject obj && obj.Count == 0) continue;
                setMap[k] = cloned;
            }
        }
        Set = setMap;

        var addMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (add is not null)
        {
            foreach (var (k, v) in add.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(k)) continue;
                addMap[k] = SceneOverrides.CanonicalCloneNonNull(v ?? new JsonObject());
            }
        }
        Add = addMap;

        var remSet = new SortedSet<string>(StringComparer.Ordinal);
        if (remove is not null)
        {
            foreach (var cid in remove)
            {
                if (!string.IsNullOrEmpty(cid)) remSet.Add(cid);
            }
        }
        Remove = remSet.Count == 0 ? [] : [.. remSet];
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        if (Set.Count > 0)
        {
            var setObj = new JsonObject();
            foreach (var (k, v) in Set.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                setObj[k] = SceneOverrides.CanonicalCloneNonNull(v);
            obj["set"] = setObj;
        }
        if (Add.Count > 0)
        {
            var addObj = new JsonObject();
            foreach (var (k, v) in Add.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                addObj[k] = SceneOverrides.CanonicalCloneNonNull(v);
            obj["add"] = addObj;
        }
        if (Remove.Count > 0)
            obj["remove"] = JsonUtil.StringArray(Remove);
        return obj;
    }

    public static SceneEntityOverride FromJson(JsonNode? json, string path = "overrides.entities")
    {
        if (json is not JsonObject obj)
            throw new SceneError(path, "must be an object");

        foreach (var (k, _) in obj)
        {
            if (k is not ("set" or "add" or "remove"))
                throw new SceneError($"{path}.{k}", "is not a valid entity override section");
        }

        Dictionary<string, JsonNode?>? set = null;
        if (obj.TryGetPropertyValue("set", out var setNode) && setNode is not null)
        {
            if (setNode is not JsonObject setObj)
                throw new SceneError($"{path}.set", "must be an object");
            set = new Dictionary<string, JsonNode?>(setObj.Count, StringComparer.Ordinal);
            foreach (var (cid, val) in setObj)
                set[cid] = val?.DeepClone();
        }

        Dictionary<string, JsonNode?>? add = null;
        if (obj.TryGetPropertyValue("add", out var addNode) && addNode is not null)
        {
            if (addNode is not JsonObject addObj)
                throw new SceneError($"{path}.add", "must be an object");
            add = new Dictionary<string, JsonNode?>(addObj.Count, StringComparer.Ordinal);
            foreach (var (cid, val) in addObj)
                add[cid] = val?.DeepClone() ?? new JsonObject();
        }

        List<string>? remove = null;
        if (obj.TryGetPropertyValue("remove", out var remNode) && remNode is not null)
        {
            if (remNode is not JsonArray remArr)
                throw new SceneError($"{path}.remove", "must be an array of Component ids");
            remove = new List<string>(remArr.Count);
            for (var i = 0; i < remArr.Count; i++)
            {
                if (!JsonSchemaValidator.TryGetString(remArr[i], out var cid) || cid.Length == 0)
                    throw new SceneError($"{path}.remove[{i}]", "must be a Component id");
                remove.Add(cid);
            }
        }

        return new SceneEntityOverride(set, add, remove);
    }
}

/// <summary>An extra Entity added by <see cref="SceneOverrideSet"/> under a Scene Instance or Scene Variant.</summary>
public sealed class SceneAddedEntity
{
    public string Id { get; }
    public string? Parent { get; }
    public JsonObject Components { get; }

    public SceneAddedEntity(string id, string? parent = null, JsonObject? components = null)
    {
        Id = id ?? string.Empty;
        Parent = string.IsNullOrEmpty(parent) ? null : parent;
        Components = components is null
            ? new JsonObject()
            : (JsonObject)SceneOverrides.CanonicalCloneNonNull(components)!;
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["id"] = Id };
        if (!string.IsNullOrEmpty(Parent))
            obj["parent"] = Parent;
        if (Components.Count > 0)
            obj["components"] = SceneOverrides.CanonicalCloneNonNull(Components);
        return obj;
    }

    public static SceneAddedEntity FromJson(JsonNode? json, string path = "overrides.addedEntities")
    {
        if (json is not JsonObject obj)
            throw new SceneError(path, "must be an object");
        foreach (var (k, _) in obj)
        {
            if (k is not ("id" or "parent" or "components"))
                throw new SceneError($"{path}.{k}", "is not a valid added entity field");
        }
        if (!JsonSchemaValidator.TryGetString(obj["id"], out var id) || id.Length == 0)
            throw new SceneError($"{path}.id", "must be a Scene Id");
        string? parent = null;
        if (obj.TryGetPropertyValue("parent", out var pNode) && pNode is not null)
        {
            if (!JsonSchemaValidator.TryGetString(pNode, out var ps))
                throw new SceneError($"{path}.parent", "must be a relative Scene Id");
            if (ps.Length > 0) parent = ps;
        }
        JsonObject? comps = null;
        if (obj.TryGetPropertyValue("components", out var cNode) && cNode is not null)
        {
            comps = cNode as JsonObject
                ?? throw new SceneError($"{path}.components", "must be an object");
        }
        return new SceneAddedEntity(id, parent, comps);
    }
}

/// <summary>
/// Immutable, canonical set of overrides recorded on a Scene Instance (<c>icicle.SceneOverrides</c>)
/// or a Scene Variant (<c>overrides</c>), caching a deterministic FNV-1a 32-bit <see cref="ContentHash"/>.
/// </summary>
public sealed class SceneOverrideSet
{
    public static SceneOverrideSet Empty { get; } = new(null, null, null, null);

    public static IValueSerializer Serializer { get; } = new ValueSerializer<SceneOverrideSet>(
        static v => v.ToJson(),
        static j => FromJson(j));

    public IReadOnlyDictionary<string, int> Versions { get; }
    public IReadOnlyDictionary<string, SceneEntityOverride> Entities { get; }
    public IReadOnlyList<string> RemovedEntities { get; }
    public IReadOnlyList<SceneAddedEntity> AddedEntities { get; }
    public bool IsEmpty { get; }
    public uint ContentHash { get; }

    public SceneOverrideSet(
        IReadOnlyDictionary<string, int>? versions = null,
        IReadOnlyDictionary<string, SceneEntityOverride>? entities = null,
        IReadOnlyList<string>? removedEntities = null,
        IReadOnlyList<SceneAddedEntity>? addedEntities = null)
    {
        var entMap = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var referencedComps = new HashSet<string>(StringComparer.Ordinal);
        if (entities is not null)
        {
            foreach (var (path, ov) in entities.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (ov is null || ov.IsEmpty) continue;
                entMap[path] = ov;
                foreach (var cid in ov.Set.Keys) referencedComps.Add(cid);
                foreach (var cid in ov.Add.Keys) referencedComps.Add(cid);
            }
        }
        Entities = entMap;

        var remSet = new SortedSet<string>(StringComparer.Ordinal);
        if (removedEntities is not null)
        {
            foreach (var path in removedEntities)
            {
                if (!string.IsNullOrEmpty(path)) remSet.Add(path);
            }
        }
        RemovedEntities = remSet.Count == 0 ? [] : [.. remSet];

        var addedList = new List<SceneAddedEntity>();
        if (addedEntities is not null)
        {
            foreach (var added in addedEntities)
            {
                if (added is null) continue;
                addedList.Add(added);
                foreach (var (cid, _) in added.Components) referencedComps.Add(cid);
            }
        }
        AddedEntities = addedList.Count == 0 ? [] : [.. addedList];

        var verMap = new Dictionary<string, int>(StringComparer.Ordinal);
        if (versions is not null)
        {
            foreach (var (cid, ver) in versions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (referencedComps.Contains(cid))
                    verMap[cid] = ver;
            }
        }
        Versions = verMap;

        IsEmpty = Entities.Count == 0 && RemovedEntities.Count == 0 && AddedEntities.Count == 0;
        if (IsEmpty)
        {
            ContentHash = 0u;
        }
        else
        {
            var h = Fnv1a.Hash32Value(JsonUtil.ToCompactJson(ToJson()));
            ContentHash = h == 0u ? 1u : h;
        }
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        if (Versions.Count > 0)
        {
            var vObj = new JsonObject();
            foreach (var (k, v) in Versions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                vObj[k] = v;
            obj["versions"] = vObj;
        }
        if (Entities.Count > 0)
        {
            var eObj = new JsonObject();
            foreach (var (k, v) in Entities.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                eObj[k] = v.ToJson();
            obj["entities"] = eObj;
        }
        if (RemovedEntities.Count > 0)
            obj["removedEntities"] = JsonUtil.StringArray(RemovedEntities);
        if (AddedEntities.Count > 0)
        {
            var aArr = new JsonArray();
            foreach (var added in AddedEntities)
                aArr.Add((JsonNode?)added.ToJson());
            obj["addedEntities"] = aArr;
        }
        return obj;
    }

    public static SceneOverrideSet FromJson(JsonNode? json, string path = "overrides")
    {
        if (json is null) return Empty;
        if (json is not JsonObject obj)
            throw new SceneError(path, "must be an object");

        foreach (var (k, _) in obj)
        {
            if (k is not ("versions" or "entities" or "removedEntities" or "addedEntities"))
                throw new SceneError($"{path}.{k}", "is not a valid Scene Overrides field");
        }

        Dictionary<string, int>? versions = null;
        if (obj.TryGetPropertyValue("versions", out var verNode) && verNode is not null)
        {
            if (verNode is not JsonObject verObj)
                throw new SceneError($"{path}.versions", "must be an object");
            versions = new Dictionary<string, int>(verObj.Count, StringComparer.Ordinal);
            foreach (var (cid, v) in verObj)
            {
                if (!JsonSchemaValidator.TryGetInt64(v, out var iv) || iv < 1)
                    throw new SceneError($"{path}.versions.{cid}", "must be a positive integer");
                versions[cid] = (int)iv;
            }
        }

        Dictionary<string, SceneEntityOverride>? entities = null;
        if (obj.TryGetPropertyValue("entities", out var entNode) && entNode is not null)
        {
            if (entNode is not JsonObject entObj)
                throw new SceneError($"{path}.entities", "must be an object");
            entities = new Dictionary<string, SceneEntityOverride>(entObj.Count, StringComparer.Ordinal);
            foreach (var (targetPath, ovNode) in entObj)
            {
                entities[targetPath] = SceneEntityOverride.FromJson(ovNode, $"{path}.entities.{targetPath}");
            }
        }

        List<string>? removed = null;
        if (obj.TryGetPropertyValue("removedEntities", out var remNode) && remNode is not null)
        {
            if (remNode is not JsonArray remArr)
                throw new SceneError($"{path}.removedEntities", "must be an array of relative Scene Ids");
            removed = new List<string>(remArr.Count);
            for (var i = 0; i < remArr.Count; i++)
            {
                if (!JsonSchemaValidator.TryGetString(remArr[i], out var rp) || rp.Length == 0)
                    throw new SceneError($"{path}.removedEntities[{i}]", "must be a relative Scene Id");
                removed.Add(rp);
            }
        }

        List<SceneAddedEntity>? added = null;
        if (obj.TryGetPropertyValue("addedEntities", out var addNode) && addNode is not null)
        {
            if (addNode is not JsonArray addArr)
                throw new SceneError($"{path}.addedEntities", "must be an array");
            added = new List<SceneAddedEntity>(addArr.Count);
            for (var i = 0; i < addArr.Count; i++)
            {
                added.Add(SceneAddedEntity.FromJson(addArr[i], $"{path}.addedEntities[{i}]"));
            }
        }

        return new SceneOverrideSet(versions, entities, removed, added);
    }
}

/// <summary>Derived membership metadata linking a spawned Entity inside a Scene Instance subtree to its owner and relative path.</summary>
public readonly record struct SceneMemberRecord(
    Entity DirectOwner,
    Entity RootOwner,
    string RelativePath,
    string LocalEntityId);

/// <summary>Non-state derived O(1) lookup mapping spawned Scene Instance subtree entities to their <see cref="SceneMemberRecord"/>.</summary>
public sealed class SceneInstanceLedger
{
    private readonly Dictionary<Entity, SceneMemberRecord> _members = [];

    public static SceneInstanceLedger For(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        return world._sceneLedger ??= new SceneInstanceLedger();
    }

    public static bool TryGet(World world, Entity entity, out SceneMemberRecord record)
    {
        if (world._sceneLedger is { } ledger &&
            ledger._members.TryGetValue(entity, out record) &&
            world.Alive(entity) &&
            world.Alive(record.RootOwner))
        {
            return true;
        }
        record = default;
        return false;
    }

    public void Set(Entity entity, SceneMemberRecord record) => _members[entity] = record;

    public void Remove(Entity entity) => _members.Remove(entity);

    public void Clear() => _members.Clear();

    internal int Count => _members.Count;

    public Entity? FindMember(World world, Entity rootOwner, string relativePath)
    {
        foreach (var (e, rec) in _members)
        {
            if (rec.RootOwner == rootOwner &&
                string.Equals(rec.RelativePath, relativePath, StringComparison.Ordinal) &&
                world.Alive(e))
            {
                return e;
            }
        }
        return null;
    }
}

/// <summary>Validation, canonicalization, merging, preloading, and application engine for <see cref="SceneOverrideSet"/>.</summary>
public static class SceneOverrides
{
    /// <summary>Returns whether <paramref name="path"/> is a valid stable relative <c>Scene Id</c> path (no <c>~&lt;n&gt;</c> transient segments).</summary>
    public static bool IsValidRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path[0] == '/' || path[^1] == '/') return false;
        if (!ValueCodec.IsValidSceneId(path)) return false;
        var start = 0;
        for (var i = 0; i <= path.Length; i++)
        {
            if (i != path.Length && path[i] != '/') continue;
            var len = i - start;
            if (len == 0) return false;
            if (path[start] == '~') return false;
            start = i + 1;
        }
        return true;
    }

    /// <summary>Returns whether <paramref name="c"/> is forbidden in Scene Overrides.</summary>
    public static bool IsForbiddenComponent(ComponentDefinition c) =>
        ReferenceEquals(c, CoreComponents.ChildOf) ||
        ReferenceEquals(c, CoreComponents.SceneId) ||
        c.IsDerived ||
        (c.IsObject && c.Serializer is null);

    /// <summary>Deep-clones <paramref name="node"/> with Ordinal-sorted object keys and no <see langword="null"/> leaves.</summary>
    internal static JsonNode CanonicalCloneNonNull(JsonNode? node)
    {
        if (node is null) return JsonValue.Create(string.Empty)!;
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (k, v) in obj.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                copy[k] = CanonicalCloneNonNull(v);
            }
            return copy;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add((JsonNode?)CanonicalCloneNonNull(item));
            return copy;
        }
        return node.DeepClone();
    }

    /// <summary>Applies a JSON Merge Patch supporting indexed object patches for fixed-length arrays.</summary>
    public static JsonNode? MergePatchWithIndexedArrays(JsonNode? current, JsonNode? patch)
    {
        if (patch is not JsonObject patchObj) return patch?.DeepClone();
        if (current is JsonArray curArr)
        {
            var next = (JsonArray)curArr.DeepClone();
            foreach (var (k, v) in patchObj)
            {
                if (int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < next.Count)
                    next[idx] = MergePatchWithIndexedArrays(next[idx], v);
            }
            return next;
        }
        var target = current as JsonObject ?? new JsonObject();
        foreach (var (k, v) in patchObj)
        {
            if (v is null) target[k] = null;
            else if (v is JsonObject) target[k] = MergePatchWithIndexedArrays(target[k], v);
            else target[k] = v.DeepClone();
        }
        return target;
    }

    /// <summary>Produces a full default JSON representation of a POD Component (respecting XOR default masks).</summary>
    internal static JsonObject EncodeDefaultComponent(World world, ComponentDefinition component)
    {
        var obj = new JsonObject();
        if (component.IsObject || component.IsTag) return obj;
        var zero = new uint[Math.Max(1, component.Schema.StrideWords)];
        component.Schema.ClearRecord(zero);
        foreach (var sf in component.Schema.Fields)
        {
            var defVal = sf.Field.Read(zero, sf.WordOffset);
            obj[sf.Name] = ValueCodec.EncodeField(
                world,
                sf.Field,
                defVal,
                static (_, _) => JsonValue.Create(string.Empty),
                static (_, _) => JsonValue.Create(string.Empty));
        }
        return obj;
    }

    /// <summary>Canonicalizes all <c>AssetRef</c> leaves inside <paramref name="overrides"/> via <see cref="AssetStore.CanonicalRef"/>.</summary>
    public static SceneOverrideSet Canonicalize(World world, SceneOverrideSet overrides, string path = "overrides") =>
        Canonicalize(world.Registry, AssetStore.Of(world), overrides, path);

    internal static SceneOverrideSet Canonicalize(IRegistry registry, AssetStore? assets, SceneOverrideSet overrides, string path = "overrides")
    {
        if (overrides.IsEmpty) return SceneOverrideSet.Empty;
        var compById = BuildComponentMap(registry);
        ValidateSyntax(compById, overrides, path);

        if (assets is null) return overrides;

        var newEntities = new Dictionary<string, SceneEntityOverride>(overrides.Entities.Count, StringComparer.Ordinal);
        foreach (var (targetPath, ov) in overrides.Entities)
        {
            Dictionary<string, JsonNode?>? newSet = null;
            if (ov.Set.Count > 0)
            {
                newSet = new Dictionary<string, JsonNode?>(ov.Set.Count, StringComparer.Ordinal);
                foreach (var (cid, val) in ov.Set)
                    newSet[cid] = CanonicalizeComponentJson(registry, assets, compById, cid, val, $"{path}.entities.{targetPath}.set.{cid}");
            }
            Dictionary<string, JsonNode?>? newAdd = null;
            if (ov.Add.Count > 0)
            {
                newAdd = new Dictionary<string, JsonNode?>(ov.Add.Count, StringComparer.Ordinal);
                foreach (var (cid, val) in ov.Add)
                    newAdd[cid] = CanonicalizeComponentJson(registry, assets, compById, cid, val, $"{path}.entities.{targetPath}.add.{cid}");
            }
            newEntities[targetPath] = new SceneEntityOverride(newSet, newAdd, ov.Remove);
        }

        List<SceneAddedEntity>? newAdded = null;
        if (overrides.AddedEntities.Count > 0)
        {
            newAdded = new List<SceneAddedEntity>(overrides.AddedEntities.Count);
            for (var i = 0; i < overrides.AddedEntities.Count; i++)
            {
                var added = overrides.AddedEntities[i];
                var comps = new JsonObject();
                foreach (var (cid, val) in added.Components)
                    comps[cid] = CanonicalizeComponentJson(registry, assets, compById, cid, val, $"{path}.addedEntities[{i}].components.{cid}");
                newAdded.Add(new SceneAddedEntity(added.Id, added.Parent, comps));
            }
        }

        return new SceneOverrideSet(overrides.Versions, newEntities, overrides.RemovedEntities, newAdded);
    }

    internal static JsonObject ToCanonicalJsonForHash(SceneOverrideSet overrides, AssetStore? store)
    {
        if (overrides.IsEmpty) return new JsonObject();
        if (store is null) return overrides.ToJson();
        return BuildCanonicalJsonForHash(overrides, BuildComponentMap(store.Registry), store);
    }

    private static JsonObject BuildCanonicalJsonForHash(
        SceneOverrideSet overrides,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        AssetStore assets,
        bool sortKeys = false)
    {
        HashSet<string>? referencedComps = overrides.Versions.Count > 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;

        JsonObject? entitiesObj = null;
        if (overrides.Entities.Count > 0)
        {
            entitiesObj = new JsonObject();
            foreach (var (targetPath, ov) in overrides.Entities.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                JsonObject? setObj = null;
                if (ov.Set.Count > 0)
                {
                    setObj = new JsonObject();
                    foreach (var (cid, val) in ov.Set.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    {
                        var canon = CanonicalizeComponentJsonForHash(compById, assets, cid, val);
                        if (canon is JsonObject co && co.Count == 0) continue;
                        setObj[cid] = canon;
                        referencedComps?.Add(cid);
                    }
                    if (setObj.Count == 0) setObj = null;
                }
                JsonObject? addObj = null;
                if (ov.Add.Count > 0)
                {
                    addObj = new JsonObject();
                    foreach (var (cid, val) in ov.Add.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    {
                        addObj[cid] = CanonicalizeComponentJsonForHash(compById, assets, cid, val ?? new JsonObject());
                        referencedComps?.Add(cid);
                    }
                }
                var remArr = ov.Remove.Count > 0 ? JsonUtil.StringArray(ov.Remove) : null;

                var entObj = new JsonObject();
                if (sortKeys)
                {
                    if (addObj is not null) entObj["add"] = addObj;
                    if (remArr is not null) entObj["remove"] = remArr;
                    if (setObj is not null) entObj["set"] = setObj;
                }
                else
                {
                    if (setObj is not null) entObj["set"] = setObj;
                    if (addObj is not null) entObj["add"] = addObj;
                    if (remArr is not null) entObj["remove"] = remArr;
                }
                if (entObj.Count > 0) entitiesObj[targetPath] = entObj;
            }
            if (entitiesObj.Count == 0) entitiesObj = null;
        }

        var removedArr = overrides.RemovedEntities.Count > 0 ? JsonUtil.StringArray(overrides.RemovedEntities) : null;

        JsonArray? addedArr = null;
        if (overrides.AddedEntities.Count > 0)
        {
            addedArr = new JsonArray();
            for (var i = 0; i < overrides.AddedEntities.Count; i++)
            {
                var added = overrides.AddedEntities[i];
                JsonObject? compsObj = null;
                if (added.Components.Count > 0)
                {
                    compsObj = new JsonObject();
                    foreach (var (cid, val) in added.Components.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    {
                        compsObj[cid] = CanonicalizeComponentJsonForHash(compById, assets, cid, val);
                        referencedComps?.Add(cid);
                    }
                }
                var aObj = new JsonObject();
                if (sortKeys)
                {
                    if (compsObj is not null) aObj["components"] = compsObj;
                    aObj["id"] = added.Id;
                    if (!string.IsNullOrEmpty(added.Parent)) aObj["parent"] = added.Parent;
                }
                else
                {
                    aObj["id"] = added.Id;
                    if (!string.IsNullOrEmpty(added.Parent)) aObj["parent"] = added.Parent;
                    if (compsObj is not null) aObj["components"] = compsObj;
                }
                addedArr.Add((JsonNode?)aObj);
            }
        }

        JsonObject? versionsObj = null;
        if (referencedComps is { Count: > 0 })
        {
            versionsObj = new JsonObject();
            foreach (var (k, v) in overrides.Versions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (referencedComps.Contains(k)) versionsObj[k] = v;
            }
            if (versionsObj.Count == 0) versionsObj = null;
        }

        var obj = new JsonObject();
        if (sortKeys)
        {
            if (addedArr is not null) obj["addedEntities"] = addedArr;
            if (entitiesObj is not null) obj["entities"] = entitiesObj;
            if (removedArr is not null) obj["removedEntities"] = removedArr;
            if (versionsObj is not null) obj["versions"] = versionsObj;
        }
        else
        {
            if (versionsObj is not null) obj["versions"] = versionsObj;
            if (entitiesObj is not null) obj["entities"] = entitiesObj;
            if (removedArr is not null) obj["removedEntities"] = removedArr;
            if (addedArr is not null) obj["addedEntities"] = addedArr;
        }
        return obj;
    }

    private static JsonNode CanonicalizeComponentJsonForHash(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        AssetStore assets,
        string cid,
        JsonNode? value)
    {
        if (value is null) return JsonValue.Create(string.Empty)!;
        if (string.Equals(cid, SceneComponents.SceneOverrides.Id, StringComparison.Ordinal) && value is JsonObject nestedOvObj)
        {
            try
            {
                var nested = SceneOverrideSet.FromJson(nestedOvObj);
                return BuildCanonicalJsonForHash(nested, compById, assets, sortKeys: true);
            }
            catch (SceneError)
            {
                return CanonicalCloneNonNull(value);
            }
        }
        if (!compById.TryGetValue(cid, out var c) || c.IsObject || value is not JsonObject fObj)
            return CanonicalCloneNonNull(value);

        var copy = new JsonObject();
        foreach (var (fname, fval) in fObj.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            copy[fname] = c.Schema.TryGetField(fname, out var sf)
                ? CanonicalizeFieldJson(assets, sf.Field, fval)
                : CanonicalCloneNonNull(fval);
        }
        return copy;
    }

    private static JsonNode? CanonicalizeComponentJson(
        IRegistry registry,
        AssetStore assets,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        string cid,
        JsonNode? value,
        string path)
    {
        if (value is null) return JsonValue.Create(string.Empty);
        if (string.Equals(cid, SceneComponents.SceneOverrides.Id, StringComparison.Ordinal) && value is JsonObject nestedOvObj)
        {
            var nested = SceneOverrideSet.FromJson(nestedOvObj, path);
            return Canonicalize(registry, assets, nested, path).ToJson();
        }
        if (!compById.TryGetValue(cid, out var c) || c.IsObject || value is not JsonObject fObj)
            return CanonicalCloneNonNull(value);

        var copy = new JsonObject();
        foreach (var (fname, fval) in fObj.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (c.Schema.TryGetField(fname, out var sf))
                copy[fname] = CanonicalizeFieldJson(assets, sf.Field, fval);
            else
                copy[fname] = CanonicalCloneNonNull(fval);
        }
        return copy;
    }

    private static JsonNode CanonicalizeFieldJson(AssetStore assets, FieldSchema field, JsonNode? value)
    {
        if (value is null) return JsonValue.Create(string.Empty)!;
        if (field.Element is not null)
        {
            if (value is JsonArray arr)
            {
                var next = new JsonArray();
                foreach (var item in arr)
                    next.Add((JsonNode?)CanonicalizeFieldJson(assets, field.Element, item));
                return next;
            }
            if (value is JsonObject idxObj)
            {
                var next = new JsonObject();
                foreach (var (k, v) in idxObj.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    next[k] = CanonicalizeFieldJson(assets, field.Element, v);
                return next;
            }
            return CanonicalCloneNonNull(value);
        }
        if (field.AssetKind is not null || field.LazyAssetKind is not null)
        {
            if (JsonSchemaValidator.TryGetString(value, out var s) && s.Length > 0)
            {
                try { return JsonValue.Create(assets.CanonicalRef(s))!; }
                catch { return JsonValue.Create(s)!; }
            }
            if (value is JsonObject inlineObj)
                return CanonicalCloneNonNull(AssetReference.WithCanonicalRefs(inlineObj, assets.CanonicalRef));
            return JsonValue.Create(string.Empty)!;
        }
        return CanonicalCloneNonNull(value);
    }

    internal static void ValidateSyntax(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        SceneOverrideSet overrides,
        string path = "overrides")
    {
        void ValidateComp(string cid, string at, bool requireVersion)
        {
            if (!compById.TryGetValue(cid, out var c))
                throw new SceneError(at, "is not a registered Component", RegistryRules.Closest(cid, compById.Keys));
            if (IsForbiddenComponent(c))
                throw new SceneError(at, $"Component \"{cid}\" cannot be overridden");
            if (requireVersion && overrides.Versions.TryGetValue(cid, out var ver))
            {
                if (ver < 1 || ver > c.Version)
                    throw new SceneError($"{path}.versions.{cid}", $"must be a version from 1 to {c.Version}");
                for (var v = ver; v < c.Version; v++)
                {
                    if (!c.Migrations.ContainsKey(v))
                        throw new SceneError($"{path}.versions.{cid}", $"has no migration from version {v}");
                }
            }
        }

        foreach (var (cid, _) in overrides.Versions)
            ValidateComp(cid, $"{path}.versions.{cid}", requireVersion: true);

        for (var i = 0; i < overrides.RemovedEntities.Count; i++)
        {
            var rp = overrides.RemovedEntities[i];
            if (!IsValidRelativePath(rp))
                throw new SceneError($"{path}.removedEntities[{i}]", $"\"{rp}\" must be a stable relative Scene Id path");
        }

        foreach (var (targetPath, ov) in overrides.Entities)
        {
            var entPath = $"{path}.entities.{targetPath}";
            if (!IsValidRelativePath(targetPath))
                throw new SceneError(entPath, $"\"{targetPath}\" must be a stable relative Scene Id path");

            var remSet = new HashSet<string>(ov.Remove, StringComparer.Ordinal);
            foreach (var cid in ov.Remove)
                ValidateComp(cid, $"{entPath}.remove", requireVersion: false);

            foreach (var (cid, _) in ov.Set)
            {
                ValidateComp(cid, $"{entPath}.set.{cid}", requireVersion: true);
                if (remSet.Contains(cid))
                    throw new SceneError($"{entPath}.set.{cid}", "cannot both set and remove the same Component");
                if (ov.Add.ContainsKey(cid))
                    throw new SceneError($"{entPath}.set.{cid}", "cannot both set and add the same Component");
            }
            foreach (var (cid, _) in ov.Add)
            {
                ValidateComp(cid, $"{entPath}.add.{cid}", requireVersion: true);
                if (remSet.Contains(cid))
                    throw new SceneError($"{entPath}.add.{cid}", "cannot both add and remove the same Component");
            }
        }

        var addedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < overrides.AddedEntities.Count; i++)
        {
            var added = overrides.AddedEntities[i];
            var aPath = $"{path}.addedEntities[{i}]";
            if (!IsValidRelativePath(added.Id))
                throw new SceneError($"{aPath}.id", $"\"{added.Id}\" must be a stable Scene Id");
            if (!addedIds.Add(added.Id))
                throw new SceneError($"{aPath}.id", $"repeats \"{added.Id}\"");
            if (added.Parent is not null && !IsValidRelativePath(added.Parent))
                throw new SceneError($"{aPath}.parent", $"\"{added.Parent}\" must be a stable relative Scene Id path");
            foreach (var (cid, _) in added.Components)
                ValidateComp(cid, $"{aPath}.components.{cid}", requireVersion: true);
        }
    }

    /// <summary>Merges <paramref name="outer"/> on top of <paramref name="inner"/> deterministically (outer wins).</summary>
    public static SceneOverrideSet Merge(IRegistry registry, SceneOverrideSet inner, SceneOverrideSet outer) =>
        Merge(registry, inner, outer, innerEffectiveAddedPaths: null);

    internal static SceneOverrideSet Merge(
        IRegistry registry,
        SceneOverrideSet inner,
        SceneOverrideSet outer,
        IReadOnlyList<string?>? innerEffectiveAddedPaths)
    {
        if (inner.IsEmpty) return outer;
        if (outer.IsEmpty) return inner;

        var compById = BuildComponentMap(registry);
        var versions = new Dictionary<string, int>(StringComparer.Ordinal);

        JsonNode? MigrateToCurrent(string cid, JsonNode? value, IReadOnlyDictionary<string, int> sourceVers)
        {
            if (!compById.TryGetValue(cid, out var c)) return value?.DeepClone();
            var from = sourceVers.TryGetValue(cid, out var v) ? v : c.Version;
            versions[cid] = c.Version;
            return ValueCodec.Migrate(from, c.Version, c.Migrations, value);
        }

        // Removed entities = union of inner + outer (excluding inner-only added entities cancelled by outer).
        var innerRemovedSet = new HashSet<string>(inner.RemovedEntities, StringComparer.Ordinal);
        var outerRemovedSet = new HashSet<string>(outer.RemovedEntities, StringComparer.Ordinal);
        var removed = new SortedSet<string>(inner.RemovedEntities, StringComparer.Ordinal);
        foreach (var rp in outer.RemovedEntities) removed.Add(rp);

        bool IsRemovedByOuter(string entityPath)
        {
            foreach (var rp in outer.RemovedEntities)
            {
                if (string.Equals(entityPath, rp, StringComparison.Ordinal) ||
                    (entityPath.Length > rp.Length && entityPath[rp.Length] == '/' && entityPath.StartsWith(rp, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            return false;
        }

        // Build candidate outer lookup paths for each inner added entity so folded nested added entities
        // (e.g. `{ id: "sight", parent: "gun/mount" }`) match outer overrides/removals keyed by `"gun/sight"`.
        var innerAddedPaths = new List<string>[inner.AddedEntities.Count];
        if (inner.AddedEntities.Count > 0)
        {
            string?[]? anchorParents = null;
            for (var i = 0; i < inner.AddedEntities.Count; i++)
            {
                var paths = new List<string>(2);
                if (innerEffectiveAddedPaths is not null && innerEffectiveAddedPaths[i] is { } exactPath)
                {
                    paths.Add(exactPath);
                }
                else
                {
                    anchorParents ??= ComputeAddedEntityAnchors(inner.AddedEntities).AnchorParents;
                    var ia = inner.AddedEntities[i];
                    var anchor = anchorParents[i];
                    if (anchor is not null)
                    {
                        var localFull = StripOwnerChainPrefixes(ia.Id, anchor.Split('/'));
                        paths.Add($"{anchor}/{localFull}");
                        var slash = anchor.LastIndexOf('/');
                        while (slash > 0)
                        {
                            var prefix = anchor[..slash];
                            var localId = StripOwnerChainPrefixes(ia.Id, prefix.Split('/'));
                            var candidate = $"{prefix}/{localId}";
                            if (!paths.Contains(candidate, StringComparer.Ordinal)) paths.Add(candidate);
                            slash = anchor.LastIndexOf('/', slash - 1);
                        }
                        if (!paths.Contains(ia.Id, StringComparer.Ordinal)) paths.Add(ia.Id);
                    }
                    else
                    {
                        paths.Add(ia.Id);
                    }
                }
                innerAddedPaths[i] = paths;
            }
        }

        // Merge addedEntities: keep inner added entities not removed or replaced by outer (applying any outer entity overrides targeting them),
        // then append outer added entities.
        var consumedOuterEntities = new HashSet<string>(StringComparer.Ordinal);
        var addedList = new List<SceneAddedEntity>();
        var removedInnerAdded = new HashSet<string>(StringComparer.Ordinal);
        var cancelledOuterRemoved = new HashSet<string>(StringComparer.Ordinal);

        // Cascade removal across inner addedEntities if outer removes an added entity or its parent.
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < inner.AddedEntities.Count; i++)
            {
                var ia = inner.AddedEntities[i];
                if (removedInnerAdded.Contains(ia.Id)) continue;
                var candidatePaths = innerAddedPaths[i];
                var directlyRemoved = false;
                for (var p = 0; p < candidatePaths.Count; p++)
                {
                    if (IsRemovedByOuter(candidatePaths[p]))
                    {
                        directlyRemoved = true;
                        break;
                    }
                }
                if (directlyRemoved || (ia.Parent is not null && (IsRemovedByOuter(ia.Parent) || removedInnerAdded.Contains(ia.Parent))))
                {
                    removedInnerAdded.Add(ia.Id);
                    for (var p = 0; p < candidatePaths.Count; p++)
                    {
                        var cp = candidatePaths[p];
                        if (outerRemovedSet.Contains(cp)) cancelledOuterRemoved.Add(cp);
                        if (outer.Entities.ContainsKey(cp)) consumedOuterEntities.Add(cp);
                    }
                    changed = true;
                }
            }
        }

        foreach (var pathToCancel in cancelledOuterRemoved)
        {
            if (!innerRemovedSet.Contains(pathToCancel)) removed.Remove(pathToCancel);
        }

        var outerAddedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var oa in outer.AddedEntities) outerAddedIds.Add(oa.Id);

        for (var i = 0; i < inner.AddedEntities.Count; i++)
        {
            var ia = inner.AddedEntities[i];
            if (removedInnerAdded.Contains(ia.Id) || outerAddedIds.Contains(ia.Id)) continue;
            var comps = new JsonObject();
            foreach (var (cid, val) in ia.Components)
                comps[cid] = MigrateToCurrent(cid, val, inner.Versions);

            var candidatePaths = innerAddedPaths[i];
            for (var p = 0; p < candidatePaths.Count; p++)
            {
                var cp = candidatePaths[p];
                if (!outer.Entities.TryGetValue(cp, out var outerOnAdded)) continue;
                consumedOuterEntities.Add(cp);
                foreach (var cid in outerOnAdded.Remove) comps.Remove(cid);
                foreach (var (cid, val) in outerOnAdded.Add)
                    comps[cid] = MigrateToCurrent(cid, val, outer.Versions);
                foreach (var (cid, patch) in outerOnAdded.Set)
                {
                    var migratedPatch = MigrateToCurrent(cid, patch, outer.Versions);
                    comps[cid] = MergePatchWithIndexedArrays(comps[cid], migratedPatch);
                }
                break;
            }
            addedList.Add(new SceneAddedEntity(ia.Id, ia.Parent, comps));
        }

        foreach (var oa in outer.AddedEntities)
        {
            var comps = new JsonObject();
            foreach (var (cid, val) in oa.Components)
                comps[cid] = MigrateToCurrent(cid, val, outer.Versions);
            addedList.Add(new SceneAddedEntity(oa.Id, oa.Parent, comps));
        }

        // Merge per-entity overrides.
        var entities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var allPaths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var p in inner.Entities.Keys)
        {
            if (!IsRemovedByOuter(p)) allPaths.Add(p);
        }
        foreach (var p in outer.Entities.Keys)
        {
            if (!consumedOuterEntities.Contains(p)) allPaths.Add(p);
        }

        foreach (var targetPath in allPaths)
        {
            SceneEntityOverride? inOv = null;
            SceneEntityOverride? outOv = null;
            var hasIn = !IsRemovedByOuter(targetPath) && inner.Entities.TryGetValue(targetPath, out inOv);
            var hasOut = !consumedOuterEntities.Contains(targetPath) && outer.Entities.TryGetValue(targetPath, out outOv);

            if (!hasOut)
            {
                var migratedSet = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (cid, val) in inOv!.Set) migratedSet[cid] = MigrateToCurrent(cid, val, inner.Versions);
                var migratedAdd = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (cid, val) in inOv.Add) migratedAdd[cid] = MigrateToCurrent(cid, val, inner.Versions);
                entities[targetPath] = new SceneEntityOverride(migratedSet, migratedAdd, inOv.Remove);
                continue;
            }
            if (!hasIn)
            {
                var migratedSet = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (cid, val) in outOv!.Set) migratedSet[cid] = MigrateToCurrent(cid, val, outer.Versions);
                var migratedAdd = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var (cid, val) in outOv.Add) migratedAdd[cid] = MigrateToCurrent(cid, val, outer.Versions);
                entities[targetPath] = new SceneEntityOverride(migratedSet, migratedAdd, outOv.Remove);
                continue;
            }

            var outRem = new HashSet<string>(outOv!.Remove, StringComparer.Ordinal);
            var mergedRem = new SortedSet<string>(inOv!.Remove, StringComparer.Ordinal);
            foreach (var cid in outOv.Add.Keys) mergedRem.Remove(cid);
            foreach (var cid in outOv.Remove) mergedRem.Add(cid);

            var mergedAdd = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var (cid, val) in inOv.Add)
            {
                if (outRem.Contains(cid))
                {
                    mergedRem.Remove(cid); // inner added it, outer removed it -> net no-op on base
                    continue;
                }
                mergedAdd[cid] = MigrateToCurrent(cid, val, inner.Versions);
            }
            foreach (var (cid, val) in outOv.Add)
                mergedAdd[cid] = MigrateToCurrent(cid, val, outer.Versions);

            var mergedSet = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var (cid, val) in inOv.Set)
            {
                if (outRem.Contains(cid) || outOv.Add.ContainsKey(cid)) continue;
                mergedSet[cid] = MigrateToCurrent(cid, val, inner.Versions);
            }
            foreach (var (cid, patch) in outOv.Set)
            {
                var migratedPatch = MigrateToCurrent(cid, patch, outer.Versions);
                if (mergedAdd.TryGetValue(cid, out var addedBase))
                {
                    mergedAdd[cid] = MergePatchWithIndexedArrays(addedBase, migratedPatch);
                }
                else if (mergedSet.TryGetValue(cid, out var innerPatch))
                {
                    mergedSet[cid] = MergePatchWithIndexedArrays(innerPatch, migratedPatch);
                }
                else
                {
                    mergedSet[cid] = migratedPatch;
                }
            }

            var combined = new SceneEntityOverride(mergedSet, mergedAdd, [.. mergedRem]);
            if (!combined.IsEmpty) entities[targetPath] = combined;
        }

        return new SceneOverrideSet(versions, entities, [.. removed], addedList);
    }

    private static bool IsOverrideableSceneInstance(ComponentDefinition c) =>
        ReferenceEquals(c, SceneComponents.SceneInstance) ||
        ValueCodec.RequiredBy(c).Any(static r => ReferenceEquals(r, SceneComponents.SceneInstance));

    /// <summary>Returns true iff every owner along <paramref name="member"/>'s ledger chain carries <c>icicle.SceneInstance</c> (excluding <c>icicle.SubScene</c>).</summary>
    internal static bool HasSceneInstanceOwnerChain(World world, SceneMemberRecord member)
    {
        static bool HasSi(World w, Entity e) =>
            w.Alive(e) && w.TryLocate(e, out var a, out _, out _) && a.Has(SceneComponents.SceneInstance);

        if (!HasSi(world, member.RootOwner)) return false;
        var cur = member.DirectOwner;
        var guard = 0;
        while (cur != member.RootOwner && guard++ < 64)
        {
            if (!HasSi(world, cur)) return false;
            if (!SceneInstanceLedger.TryGet(world, cur, out var parentRec)) return false;
            cur = parentRec.DirectOwner;
        }
        return cur == member.RootOwner;
    }

    /// <summary>
    /// Returns the ledger record of <paramref name="target"/> when it is a Scene Instance member whose edits can be
    /// recorded as Scene Overrides, or <see langword="null"/> when it is outside every Scene Instance.
    /// Throws for Sub-Scene members and for members without a stable Scene Id path.
    /// </summary>
    internal static SceneMemberRecord? RequireDerivedMember(World world, Entity target, string path)
    {
        if (!ValueCodec.IsInsideSceneInstance(world, target)) return null;
        if (!SceneInstanceLedger.TryGet(world, target, out var member))
        {
            throw IcicleError.InvalidParams(
                path,
                $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
        }
        if (!HasSceneInstanceOwnerChain(world, member))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot edit Entity {target} inside a Sub-Scene subtree.", path: path);
        if (!IsValidRelativePath(member.RelativePath))
        {
            throw IcicleError.InvalidParams(
                path,
                $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
        }
        return member;
    }

    /// <summary>
    /// Validates and applies <paramref name="overrides"/> onto a cloned copy of <paramref name="baseDoc"/>,
    /// returning a resolved <c>icicle.scene@1</c> <see cref="JsonObject"/> ready for <see cref="SceneCodec.LoadScene"/>.
    /// </summary>
    public static JsonObject ApplyToDocument(
        World world,
        JsonObject baseDoc,
        SceneOverrideSet overrides,
        List<string>? staleTargets = null,
        string path = "overrides")
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(baseDoc);
        ArgumentNullException.ThrowIfNull(overrides);

        if (overrides.IsEmpty) return (JsonObject)baseDoc.DeepClone();

        var compById = BuildComponentMap(world.Registry);
        var cov = WorldHasher.GetCoverage(world.Registry);
        ValidateSyntax(compById, overrides, path);

        var doc = (JsonObject)baseDoc.DeepClone();
        var baseCompVersions = ValueCodec.ValidateComponentVersions(doc["components"], "components", cov.Components);

        var eArr = doc["entities"] as JsonArray ?? new JsonArray();
        var baseIds = new List<string>(eArr.Count);
        var baseComps = new List<JsonObject>(eArr.Count);
        var baseIndexById = new Dictionary<string, int>(eArr.Count, StringComparer.Ordinal);
        var baseParentById = new Dictionary<string, string>(StringComparer.Ordinal);
        var baseIsInstance = new HashSet<string>(StringComparer.Ordinal);

        // Step 1: Migrate all base entities to current component schema versions so override merging is uniform.
        var outVersions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < eArr.Count; i++)
        {
            if (eArr[i] is not JsonObject eo)
                throw new SceneError($"entities[{i}]", "must be an object");
            var id = JsonSchemaValidator.TryGetString(eo["id"], out var sid) ? sid : string.Empty;
            var rawComps = eo["components"] as JsonObject ?? new JsonObject();
            var migratedComps = new JsonObject();
            foreach (var (cid, rawVal) in rawComps)
            {
                if (!baseCompVersions.TryGetValue(cid, out var info))
                    throw new SceneError($"entities[{i}].components.{cid}", "is not in the components table");
                var (c, ver) = info;
                var mig = ValueCodec.Migrate(ver, c.Version, c.Migrations, rawVal);
                migratedComps[cid] = mig;
                outVersions[cid] = c.Version;
                if (IsOverrideableSceneInstance(c))
                    baseIsInstance.Add(id);
                if (ReferenceEquals(c, CoreComponents.ChildOf) && mig is JsonObject co &&
                    JsonSchemaValidator.TryGetString(co["parent"], out var parentId) && parentId.Length > 0)
                {
                    baseParentById[id] = parentId;
                }
            }
            baseIds.Add(id);
            baseComps.Add(migratedComps);
            baseIndexById[id] = i;
        }

        // Helper: find if a relative path targets inside a live base SceneInstance (longest matching prefix).
        bool TrySplitNestedInstance(string relPath, HashSet<string> removedSet, out string instanceId, out string subPath)
        {
            var slash = relPath.LastIndexOf('/');
            while (slash > 0)
            {
                var candidate = relPath[..slash];
                if (baseIsInstance.Contains(candidate) && !removedSet.Contains(candidate))
                {
                    instanceId = candidate;
                    subPath = relPath[(slash + 1)..];
                    return true;
                }
                slash = relPath.LastIndexOf('/', slash - 1);
            }
            instanceId = string.Empty;
            subPath = string.Empty;
            return false;
        }

        // Step 2: Resolve removedEntities (direct + cascade descendants + folded into nested SceneInstances).
        var removedSet = new HashSet<string>(StringComparer.Ordinal);
        var nestedRemoved = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var rp in overrides.RemovedEntities)
        {
            if (baseIndexById.ContainsKey(rp))
            {
                removedSet.Add(rp);
            }
            else if (TrySplitNestedInstance(rp, removedSet, out var instId, out var subPath))
            {
                if (!nestedRemoved.TryGetValue(instId, out var list))
                {
                    list = [];
                    nestedRemoved[instId] = list;
                }
                list.Add(subPath);
            }
            else
            {
                staleTargets?.Add(rp);
            }
        }

        // Cascade-skip all descendants of removed entities in O(N).
        ExpandRemovedDescendants(baseParentById, removedSet);

        // Prune any nested folds whose owning instance itself was cascade-removed.
        foreach (var instId in removedSet) nestedRemoved.Remove(instId);

        JsonNode? MigrateOverrideValue(string cid, JsonNode? rawVal)
        {
            var c = compById[cid];
            var fromVer = overrides.Versions.TryGetValue(cid, out var v) ? v : c.Version;
            outVersions[cid] = c.Version;
            return ValueCodec.Migrate(fromVer, c.Version, c.Migrations, rawVal);
        }

        // Step 3: Apply per-entity overrides (direct onto base entities, or fold into nested SceneInstances).
        var nestedEntityOverrides = new Dictionary<string, Dictionary<string, SceneEntityOverride>>(StringComparer.Ordinal);
        var nestedVersions = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        foreach (var (targetPath, ov) in overrides.Entities)
        {
            if (removedSet.Contains(targetPath)) continue;
            if (baseIndexById.TryGetValue(targetPath, out var idx))
            {
                var comps = baseComps[idx];
                ApplyEntityOverrideInPlace(world, compById, comps, ov, MigrateOverrideValue, outVersions, $"{path}.entities.{targetPath}");
                // Re-check if target became a SceneInstance via add/set.
                foreach (var (cid, _) in comps)
                {
                    if (compById.TryGetValue(cid, out var c) && IsOverrideableSceneInstance(c))
                        baseIsInstance.Add(targetPath);
                }
            }
            else if (TrySplitNestedInstance(targetPath, removedSet, out var instId, out var subPath))
            {
                if (!nestedEntityOverrides.TryGetValue(instId, out var map))
                {
                    map = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
                    nestedEntityOverrides[instId] = map;
                }
                if (!nestedVersions.TryGetValue(instId, out var vMap))
                {
                    vMap = new Dictionary<string, int>(StringComparer.Ordinal);
                    nestedVersions[instId] = vMap;
                }
                map[subPath] = ov;
                foreach (var cid in ov.Set.Keys)
                    vMap[cid] = overrides.Versions.TryGetValue(cid, out var v) ? v : compById[cid].Version;
                foreach (var cid in ov.Add.Keys)
                    vMap[cid] = overrides.Versions.TryGetValue(cid, out var v) ? v : compById[cid].Version;
            }
            else
            {
                staleTargets?.Add(targetPath);
            }
        }

        // Step 4: Validate and materialize addedEntities (or fold into nested SceneInstances).
        var liveBaseIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < baseIds.Count; i++)
        {
            if (!removedSet.Contains(baseIds[i])) liveBaseIds.Add(baseIds[i]);
        }

        var localAdded = new List<(SceneAddedEntity Added, int SourceIndex)>();
        var localAddedById = new Dictionary<string, (SceneAddedEntity Added, int SourceIndex)>(StringComparer.Ordinal);
        var nestedAdded = new Dictionary<string, List<SceneAddedEntity>>(StringComparer.Ordinal);

        void AddNestedAdded(string instId, SceneAddedEntity nested)
        {
            if (!nestedAdded.TryGetValue(instId, out var list))
            {
                list = [];
                nestedAdded[instId] = list;
            }
            list.Add(nested);
            if (!nestedVersions.TryGetValue(instId, out var vMap))
            {
                vMap = new Dictionary<string, int>(StringComparer.Ordinal);
                nestedVersions[instId] = vMap;
            }
            foreach (var (cid, _) in nested.Components)
                vMap[cid] = overrides.Versions.TryGetValue(cid, out var v) ? v : compById[cid].Version;
        }

        static string StripInstancePrefix(string id, string instId) =>
            id.StartsWith(instId + "/", StringComparison.Ordinal) ? id[(instId.Length + 1)..] : id;

        // Transitively fold addedEntities whose parent is a live nested SceneInstance, inside one, or another folded added entity.
        var foldedIndices = new HashSet<int>();
        var foldedTargets = new Dictionary<string, (string InstId, string LocalId)>(StringComparer.Ordinal);
        var foldChanged = true;
        while (foldChanged)
        {
            foldChanged = false;
            for (var i = 0; i < overrides.AddedEntities.Count; i++)
            {
                if (foldedIndices.Contains(i)) continue;
                var added = overrides.AddedEntities[i];
                if (added.Parent is null) continue;

                if (baseIsInstance.Contains(added.Parent) && !removedSet.Contains(added.Parent))
                {
                    var instId = added.Parent;
                    var localId = StripInstancePrefix(added.Id, instId);
                    AddNestedAdded(instId, new SceneAddedEntity(localId, null, added.Components));
                    foldedIndices.Add(i);
                    foldedTargets[added.Id] = (instId, localId);
                    foldChanged = true;
                }
                else if (TrySplitNestedInstance(added.Parent, removedSet, out var parentInstId, out var parentSubPath))
                {
                    var localId = StripInstancePrefix(added.Id, parentInstId);
                    AddNestedAdded(parentInstId, new SceneAddedEntity(localId, parentSubPath, added.Components));
                    foldedIndices.Add(i);
                    foldedTargets[added.Id] = (parentInstId, localId);
                    foldChanged = true;
                }
                else if (foldedTargets.TryGetValue(added.Parent, out var foldedParent))
                {
                    var localId = StripInstancePrefix(added.Id, foldedParent.InstId);
                    AddNestedAdded(foldedParent.InstId, new SceneAddedEntity(localId, foldedParent.LocalId, added.Components));
                    foldedIndices.Add(i);
                    foldedTargets[added.Id] = (foldedParent.InstId, localId);
                    foldChanged = true;
                }
            }
        }

        for (var i = 0; i < overrides.AddedEntities.Count; i++)
        {
            if (foldedIndices.Contains(i)) continue;
            var added = overrides.AddedEntities[i];
            var aPath = $"{path}.addedEntities[{i}]";

            if (liveBaseIds.Contains(added.Id))
                throw new SceneError($"{aPath}.id", $"duplicates existing entity \"{added.Id}\"");

            localAdded.Add((added, i));
            localAddedById[added.Id] = (added, i);
        }

        // Validate parents and detect cycles among local addedEntities.
        foreach (var (added, i) in localAdded)
        {
            var aPath = $"{path}.addedEntities[{i}].parent";
            if (added.Parent is null) continue;
            if (removedSet.Contains(added.Parent))
                throw new SceneError(aPath, $"refers to removed entity \"{added.Parent}\"");
            if (!liveBaseIds.Contains(added.Parent) && !localAddedById.ContainsKey(added.Parent))
                throw new SceneError(aPath, $"refers to missing entity \"{added.Parent}\"");

            var seen = new HashSet<string>(StringComparer.Ordinal) { added.Id };
            var cur = added.Parent;
            while (cur is not null)
            {
                if (!seen.Add(cur))
                    throw new SceneError(aPath, "forms a cycle");
                if (localAddedById.TryGetValue(cur, out var pEntry))
                    cur = pEntry.Added.Parent;
                else
                    cur = baseParentById.GetValueOrDefault(cur);
            }
        }

        // Fold nested overrides into each nested SceneInstance entity's icicle.SceneOverrides component.
        var nestedTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in nestedEntityOverrides.Keys) nestedTargets.Add(k);
        foreach (var k in nestedRemoved.Keys) nestedTargets.Add(k);
        foreach (var k in nestedAdded.Keys) nestedTargets.Add(k);

        foreach (var instId in nestedTargets)
        {
            var idx = baseIndexById[instId];
            var comps = baseComps[idx];
            var existingInner = comps.TryGetPropertyValue(SceneComponents.SceneOverrides.Id, out var innerNode) && innerNode is not null
                ? SceneOverrideSet.FromJson(innerNode, $"entities[{idx}].components.{SceneComponents.SceneOverrides.Id}")
                : SceneOverrideSet.Empty;

            var outerSlice = new SceneOverrideSet(
                versions: nestedVersions.GetValueOrDefault(instId),
                entities: nestedEntityOverrides.GetValueOrDefault(instId),
                removedEntities: nestedRemoved.GetValueOrDefault(instId),
                addedEntities: nestedAdded.GetValueOrDefault(instId));

            string?[]? innerEffPaths = null;
            if (existingInner.AddedEntities.Count > 0 &&
                comps.TryGetPropertyValue(SceneComponents.SceneInstance.Id, out var nestedSiNode) &&
                nestedSiNode is JsonObject nestedSiObj &&
                JsonSchemaValidator.TryGetString(nestedSiObj["scene"], out var nestedSceneRef) &&
                nestedSceneRef.Length > 0 &&
                AssetStore.Of(world)?.Lookup(nestedSceneRef) is uint nestedSceneHandle)
            {
                innerEffPaths = ComputeEffectiveAddedPathsForScene(world, nestedSceneHandle, existingInner.AddedEntities);
            }
            var merged = Merge(world.Registry, existingInner, outerSlice, innerEffPaths);
            if (!merged.IsEmpty)
            {
                comps[SceneComponents.SceneOverrides.Id] = merged.ToJson();
                outVersions[SceneComponents.SceneOverrides.Id] = SceneComponents.SceneOverrides.Version;
            }
            else
            {
                comps.Remove(SceneComponents.SceneOverrides.Id);
            }
        }

        // Step 5: Assemble final entities list, rewriting dangling EntityRefs pointing to removed entities -> "".
        var outEntities = new JsonArray();
        for (var i = 0; i < baseIds.Count; i++)
        {
            var id = baseIds[i];
            if (removedSet.Contains(id)) continue;
            var comps = baseComps[i];
            if (removedSet.Count > 0)
                ClearRemovedEntityRefs(compById, comps, removedSet);
            outEntities.Add((JsonNode?)new JsonObject
            {
                ["id"] = id,
                ["components"] = comps,
            });
        }

        foreach (var (added, _) in localAdded)
        {
            var comps = new JsonObject();
            foreach (var (cid, rawVal) in added.Components)
            {
                var c = compById[cid];
                var migrated = MigrateOverrideValue(cid, rawVal);
                comps[cid] = c.IsObject || c.IsTag
                    ? migrated
                    : MergePatchWithIndexedArrays(EncodeDefaultComponent(world, c), migrated);
            }
            if (!string.IsNullOrEmpty(added.Parent))
            {
                comps[CoreComponents.ChildOf.Id] = new JsonObject { ["parent"] = added.Parent };
                outVersions[CoreComponents.ChildOf.Id] = CoreComponents.ChildOf.Version;
            }
            if (removedSet.Count > 0)
                ClearRemovedEntityRefs(compById, comps, removedSet);
            outEntities.Add((JsonNode?)new JsonObject
            {
                ["id"] = added.Id,
                ["components"] = comps,
            });
        }

        var outCompVers = new JsonObject();
        foreach (var (k, v) in outVersions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            outCompVers[k] = v;

        doc["components"] = outCompVers;
        doc["entities"] = outEntities;
        return doc;
    }

    private static void ApplyEntityOverrideInPlace(
        World world,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        JsonObject comps,
        SceneEntityOverride ov,
        Func<string, JsonNode?, JsonNode?> migrateOverride,
        Dictionary<string, int> outVersions,
        string path)
    {
        var removeSet = new HashSet<string>(ov.Remove, StringComparer.Ordinal);

        // Compute final kept component set to validate RequiredBy constraints fail-closed.
        var keptIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cid, _) in comps)
        {
            if (!removeSet.Contains(cid)) keptIds.Add(cid);
        }
        foreach (var cid in ov.Add.Keys) keptIds.Add(cid);

        if (removeSet.Count > 0)
        {
            foreach (var keptId in keptIds)
            {
                if (!compById.TryGetValue(keptId, out var keptComp)) continue;
                foreach (var req in ValueCodec.RequiredBy(keptComp))
                {
                    if (removeSet.Contains(req.Id))
                    {
                        throw new SceneError(
                            $"{path}.remove",
                            $"cannot remove \"{req.Id}\" because \"{keptComp.Id}\" requires it");
                    }
                }
            }
            foreach (var cid in ov.Remove) comps.Remove(cid);
        }

        // Compute implicitly present required components (which SaveScene omits when all-default).
        var implicitRequired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var keptId in keptIds)
        {
            if (!compById.TryGetValue(keptId, out var keptComp)) continue;
            foreach (var req in ValueCodec.RequiredBy(keptComp)) implicitRequired.Add(req.Id);
        }

        foreach (var (cid, patchNode) in ov.Set)
        {
            var c = compById[cid];
            var hasExplicit = comps.TryGetPropertyValue(cid, out var baseNode);
            if (!hasExplicit && !implicitRequired.Contains(cid))
                throw new SceneError($"{path}.set.{cid}", $"target does not have Component \"{cid}\"");

            var migratedPatch = migrateOverride(cid, patchNode);
            if (c.IsObject)
            {
                comps[cid] = migratedPatch;
            }
            else if (c.IsTag)
            {
                comps[cid] = new JsonObject();
            }
            else
            {
                // Expand schema defaults before merging so indexed array patches work on default-omitted fields.
                var fullBase = MergePatchWithIndexedArrays(EncodeDefaultComponent(world, c), baseNode);
                var merged = MergePatchWithIndexedArrays(fullBase, migratedPatch);
                comps[cid] = merged;
            }
            outVersions[cid] = c.Version;
        }

        foreach (var (cid, addNode) in ov.Add)
        {
            var c = compById[cid];
            var migrated = migrateOverride(cid, addNode);
            comps[cid] = c.IsObject || c.IsTag
                ? migrated
                : MergePatchWithIndexedArrays(EncodeDefaultComponent(world, c), migrated);
            outVersions[cid] = c.Version;
        }
    }

    private static void ClearRemovedEntityRefs(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        JsonObject comps,
        HashSet<string> removedSet)
    {
        foreach (var (cid, cVal) in comps)
        {
            if (!compById.TryGetValue(cid, out var c) || c.IsObject || cVal is not JsonObject fObj) continue;
            foreach (var sf in c.Schema.Fields)
            {
                if (!ValueCodec.RefersToEntities(sf.Field)) continue;
                if (fObj.TryGetPropertyValue(sf.Name, out var fv))
                    fObj[sf.Name] = RewriteRemovedEntityField(sf.Field, fv, removedSet);
            }
        }
    }

    private static JsonNode? RewriteRemovedEntityField(FieldSchema field, JsonNode? value, HashSet<string> removedSet)
    {
        if (value is null) return null;
        if (field.Element is not null)
        {
            if (value is JsonArray arr)
            {
                var next = new JsonArray();
                foreach (var item in arr)
                    next.Add(RewriteRemovedEntityField(field.Element, item, removedSet));
                return next;
            }
            return value.DeepClone();
        }
        if (field.IsEntity && JsonSchemaValidator.TryGetString(value, out var s) && removedSet.Contains(s))
            return JsonValue.Create(string.Empty);
        return value.DeepClone();
    }

    /// <summary>Recursively preloads all <c>AssetRef</c> leaves inside a raw override JSON object.</summary>
    internal static void PreloadAssets(
        JsonObject? ovObj,
        IReadOnlyDictionary<string, ComponentDefinition> comps,
        Action<FieldSchema, JsonNode?> preloadField)
    {
        if (ovObj is null) return;

        void PreloadCompMap(JsonObject? map)
        {
            if (map is null) return;
            foreach (var (cid, cval) in map)
            {
                if (string.Equals(cid, SceneComponents.SceneOverrides.Id, StringComparison.Ordinal) && cval is JsonObject nestedOv)
                {
                    PreloadAssets(nestedOv, comps, preloadField);
                    continue;
                }
                if (!comps.TryGetValue(cid, out var c) || c.IsObject || cval is not JsonObject fobj) continue;
                foreach (var sf in c.Schema.Fields)
                {
                    if (!fobj.TryGetPropertyValue(sf.Name, out var fv)) continue;
                    PreloadFieldOrIndexedPatch(sf.Field, fv, preloadField);
                }
            }
        }

        if (ovObj["entities"] is JsonObject entObj)
        {
            foreach (var (_, eov) in entObj)
            {
                if (eov is not JsonObject eo) continue;
                PreloadCompMap(eo["set"] as JsonObject);
                PreloadCompMap(eo["add"] as JsonObject);
            }
        }

        if (ovObj["addedEntities"] is JsonArray addArr)
        {
            foreach (var item in addArr)
            {
                if (item is JsonObject ao)
                    PreloadCompMap(ao["components"] as JsonObject);
            }
        }
    }

    private static void PreloadFieldOrIndexedPatch(FieldSchema field, JsonNode? value, Action<FieldSchema, JsonNode?> preloadField)
    {
        if (field.Element is not null && value is JsonObject idxObj)
        {
            foreach (var (_, elemVal) in idxObj)
                PreloadFieldOrIndexedPatch(field.Element, elemVal, preloadField);
            return;
        }
        preloadField(field, value);
    }

    /// <summary>Collects all loaded <see cref="AssetHandle"/>s referenced by a live <see cref="SceneOverrideSet"/>.</summary>
    internal static void CollectAssetHandles(World world, SceneOverrideSet overrides, Action<uint, string> onHandle)
    {
        var assets = AssetStore.Of(world);
        if (assets is null || overrides.IsEmpty) return;
        var comps = BuildComponentMap(world.Registry);

        void WalkField(FieldSchema field, JsonNode? value, string fieldPath)
        {
            if (value is null) return;
            if (field.Element is not null)
            {
                if (value is JsonArray arr)
                {
                    for (var i = 0; i < arr.Count; i++) WalkField(field.Element, arr[i], $"{fieldPath}[{i}]");
                }
                else if (value is JsonObject idxObj)
                {
                    foreach (var (k, v) in idxObj) WalkField(field.Element, v, $"{fieldPath}[{k}]");
                }
                return;
            }
            if (field.AssetKind is { } ak && JsonSchemaValidator.TryGetString(value, out var s) && s.Length > 0)
            {
                if (s.StartsWith(ak + ":", StringComparison.Ordinal) && assets.Lookup(s) is uint h && h != 0u)
                    onHandle(h, fieldPath);
            }
        }

        void WalkCompMap(IReadOnlyDictionary<string, JsonNode?> map, string prefix)
        {
            foreach (var (cid, cval) in map)
            {
                if (string.Equals(cid, SceneComponents.SceneOverrides.Id, StringComparison.Ordinal) && cval is JsonObject nested)
                {
                    try { CollectAssetHandles(world, SceneOverrideSet.FromJson(nested), onHandle); }
                    catch { }
                    continue;
                }
                if (!comps.TryGetValue(cid, out var c) || c.IsObject || cval is not JsonObject fobj) continue;
                foreach (var sf in c.Schema.Fields)
                {
                    if (fobj.TryGetPropertyValue(sf.Name, out var fv))
                        WalkField(sf.Field, fv, $"{prefix}.{cid}.{sf.Name}");
                }
            }
        }

        foreach (var (targetPath, ov) in overrides.Entities)
        {
            WalkCompMap(ov.Set, $"entities.{targetPath}.set");
            WalkCompMap(ov.Add, $"entities.{targetPath}.add");
        }
        for (var i = 0; i < overrides.AddedEntities.Count; i++)
        {
            var dict = new Dictionary<string, JsonNode?>(overrides.AddedEntities[i].Components.Count, StringComparer.Ordinal);
            foreach (var (k, v) in overrides.AddedEntities[i].Components) dict[k] = v;
            WalkCompMap(dict, $"addedEntities[{i}].components");
        }
    }

    /// <summary>Produces the JSON Schema 2020-12 fragment for a <see cref="SceneOverrideSet"/>.</summary>
    internal static JsonObject JsonSchema(JsonObject compVers, JsonObject compVals)
    {
        var entityOverrideSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["set"] = compVals.DeepClone(),
                ["add"] = compVals.DeepClone(),
                ["remove"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
            },
            ["additionalProperties"] = false,
        };

        var addedEntitySchema = new JsonObject
        {
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["id"]),
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^[A-Za-z0-9_.:/-]+$" },
                ["parent"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^[A-Za-z0-9_.:/-]+$" },
                ["components"] = compVals.DeepClone(),
            },
            ["additionalProperties"] = false,
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["versions"] = compVers.DeepClone(),
                ["entities"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = entityOverrideSchema,
                },
                ["removedEntities"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["addedEntities"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = addedEntitySchema,
                },
            },
            ["additionalProperties"] = false,
        };
    }

    private static readonly ConditionalWeakTable<IRegistry, FrozenDictionary<string, ComponentDefinition>> ComponentMapCache = new();

    internal static FrozenDictionary<string, ComponentDefinition> BuildComponentMap(IRegistry registry) =>
        ComponentMapCache.GetValue(registry, static reg =>
            reg.GetEntries(ComponentDefinition.Kind).ToFrozenDictionary(
                static e => e.Id, static e => e.Value, StringComparer.Ordinal));

    private static void ExpandRemovedDescendants(
        Dictionary<string, string> parentByChild,
        HashSet<string> removedSet,
        HashSet<string>? extraParentSeeds = null,
        List<string>? newlyAdded = null)
    {
        if (parentByChild.Count == 0 || (removedSet.Count == 0 && (extraParentSeeds is null || extraParentSeeds.Count == 0)))
            return;
        var childrenByParent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (childId, parentId) in parentByChild)
        {
            if (!childrenByParent.TryGetValue(parentId, out var kids))
            {
                kids = [];
                childrenByParent[parentId] = kids;
            }
            kids.Add(childId);
        }
        var queue = new Queue<string>(removedSet);
        if (extraParentSeeds is not null)
        {
            foreach (var seed in extraParentSeeds) queue.Enqueue(seed);
        }
        while (queue.Count > 0)
        {
            if (!childrenByParent.TryGetValue(queue.Dequeue(), out var kids)) continue;
            for (var i = 0; i < kids.Count; i++)
            {
                var child = kids[i];
                if (!removedSet.Add(child)) continue;
                newlyAdded?.Add(child);
                queue.Enqueue(child);
            }
        }
    }

    internal sealed record ResolvedBaseEntity(
        bool Found,
        JsonObject? Components,
        IReadOnlySet<string> ImplicitRequired,
        bool IsAddedEntity = false,
        string? AddedEntityId = null,
        int AddedEntityIndex = -1);

    private static (Dictionary<string, int> IndexById, string?[] AnchorParents) ComputeAddedEntityAnchors(
        IReadOnlyList<SceneAddedEntity> addedEntities)
    {
        var indexById = new Dictionary<string, int>(addedEntities.Count, StringComparer.Ordinal);
        for (var i = 0; i < addedEntities.Count; i++)
            indexById.TryAdd(addedEntities[i].Id, i);

        var anchors = new string?[addedEntities.Count];
        for (var i = 0; i < addedEntities.Count; i++)
        {
            var cur = addedEntities[i].Parent;
            HashSet<string>? visited = null;
            while (cur is not null && indexById.TryGetValue(cur, out var parentIdx))
            {
                if (!(visited ??= new HashSet<string>(StringComparer.Ordinal) { addedEntities[i].Id }).Add(cur))
                {
                    cur = null;
                    break;
                }
                cur = addedEntities[parentIdx].Parent;
            }
            anchors[i] = cur;
        }
        return (indexById, anchors);
    }

    private static List<string> CollectOwnerLocalIds(World world, Entity rootOwner, string ownerRelPath)
    {
        var ledger = SceneInstanceLedger.For(world);
        var cur = ledger.FindMember(world, rootOwner, ownerRelPath);
        if (cur.HasValue)
        {
            var chain = new List<string>();
            var guard = 0;
            while (cur.HasValue && cur.Value != rootOwner && guard++ < 64 && SceneInstanceLedger.TryGet(world, cur.Value, out var rec))
            {
                chain.Add(rec.LocalEntityId);
                cur = rec.DirectOwner;
            }
            chain.Reverse();
            if (chain.Count > 0) return chain;
        }
        return [ownerRelPath];
    }

    private static string StripOwnerChainPrefixes(string id, IReadOnlyList<string> ownerLocalIds)
    {
        var cur = id;
        for (var i = 0; i < ownerLocalIds.Count; i++)
        {
            var seg = ownerLocalIds[i];
            if (cur.Length > seg.Length && cur[seg.Length] == '/' && cur.StartsWith(seg, StringComparison.Ordinal))
                cur = cur[(seg.Length + 1)..];
        }
        return cur;
    }

    private static (string? OwnerRelPath, List<string>? OwnerLocalIds) ResolveNestedOwnerForAnchor(
        World world,
        Entity rootOwner,
        string anchorParent)
    {
        var ledger = SceneInstanceLedger.For(world);
        var anchorEnt = ledger.FindMember(world, rootOwner, anchorParent);
        if (anchorEnt.HasValue)
        {
            if (world.TryLocate(anchorEnt.Value, out var arch, out _, out _) && arch.Has(SceneComponents.SceneInstance))
                return (anchorParent, CollectOwnerLocalIds(world, rootOwner, anchorParent));
            if (SceneInstanceLedger.TryGet(world, anchorEnt.Value, out var rec))
            {
                if (rec.DirectOwner == rootOwner) return (null, null);
                if (SceneInstanceLedger.TryGet(world, rec.DirectOwner, out var ownerRec))
                    return (ownerRec.RelativePath, CollectOwnerLocalIds(world, rootOwner, ownerRec.RelativePath));
            }
        }

        // Fallback when anchor is not currently materialized in the ledger: resolve nested SceneInstance prefixes from scene data.
        var assets = AssetStore.Of(world);
        var si = world.Get(rootOwner, SceneComponents.SceneInstance);
        if (assets is null || si is null) return (null, null);
        var sceneHandle = (uint)si["scene"]!;
        if (sceneHandle == 0u) return (null, null);

        var chain = new List<string>();
        ResolveNestedOwnerChainFromScene(world, assets, sceneHandle, anchorParent, appliedInnerOverrides: null, chain, depth: 0);
        if (chain.Count == 0) return (null, null);
        return (string.Join('/', chain), chain);
    }

    private static bool ResolveNestedOwnerChainFromScene(
        World world,
        AssetStore assets,
        uint sceneHandle,
        string relativePath,
        SceneOverrideSet? appliedInnerOverrides,
        List<string> ownerLocalIds,
        int depth)
    {
        if (depth > SceneCodec.MaxVariantDepth) return false;
        var sceneData = assets.GetData(sceneHandle);
        var raw = sceneData as JsonObject ?? (sceneData as SceneDocument)?.ToJson();
        if (raw is null) return false;

        ResolvedSceneDocument resolved;
        try { resolved = SceneCodec.ResolveSceneDocument(world, raw, sceneHandle); }
        catch { return false; }
        if (resolved.Status != SceneResolveStatus.Ready || resolved.Document is null) return false;

        var doc = resolved.Document;
        if (appliedInnerOverrides is { IsEmpty: false })
        {
            try { doc = ApplyToDocument(world, doc, appliedInnerOverrides); }
            catch { return false; }
        }
        if (doc["entities"] is not JsonArray eArr) return true;

        // Exact match: check if relativePath itself is a SceneInstance in this scene.
        foreach (var item in eArr)
        {
            if (item is not JsonObject eo || !JsonSchemaValidator.TryGetString(eo["id"], out var eid)) continue;
            if (!string.Equals(eid, relativePath, StringComparison.Ordinal)) continue;
            if (eo["components"] is JsonObject comps && comps.ContainsKey(SceneComponents.SceneInstance.Id))
                ownerLocalIds.Add(eid);
            return true;
        }

        // Prefix match: longest nested SceneInstance prefix.
        var slash = relativePath.LastIndexOf('/');
        while (slash > 0)
        {
            var prefix = relativePath[..slash];
            var subPath = relativePath[(slash + 1)..];
            foreach (var item in eArr)
            {
                if (item is not JsonObject eo || !JsonSchemaValidator.TryGetString(eo["id"], out var eid)) continue;
                if (!string.Equals(eid, prefix, StringComparison.Ordinal)) continue;
                var comps = eo["components"] as JsonObject;
                if (comps is null || !comps.TryGetPropertyValue(SceneComponents.SceneInstance.Id, out var siNode) || siNode is not JsonObject siObj)
                    break;
                if (!JsonSchemaValidator.TryGetString(siObj["scene"], out var nestedRef) || nestedRef.Length == 0)
                    break;
                ownerLocalIds.Add(eid);
                var nestedHandle = assets.Lookup(nestedRef);
                if (!nestedHandle.HasValue || nestedHandle.Value == 0u) return false;

                SceneOverrideSet? nestedInner = null;
                if (comps.TryGetPropertyValue(SceneComponents.SceneOverrides.Id, out var ovNode) && ovNode is JsonObject ovObj)
                {
                    try { nestedInner = SceneOverrideSet.FromJson(ovObj); }
                    catch { nestedInner = null; }
                }
                return ResolveNestedOwnerChainFromScene(world, assets, nestedHandle.Value, subPath, nestedInner, ownerLocalIds, depth + 1);
            }
            slash = relativePath.LastIndexOf('/', slash - 1);
        }
        return true;
    }

    private static string?[]? ComputeEffectiveAddedPathsForScene(
        World world,
        uint sceneHandle,
        IReadOnlyList<SceneAddedEntity> addedEntities)
    {
        if (addedEntities.Count == 0 || sceneHandle == 0u) return null;
        var assets = AssetStore.Of(world);
        if (assets is null) return null;
        var (_, anchorParents) = ComputeAddedEntityAnchors(addedEntities);
        var effective = new string?[addedEntities.Count];
        Dictionary<string, List<string>?>? ownerCache = null;
        for (var i = 0; i < addedEntities.Count; i++)
        {
            var added = addedEntities[i];
            var anchor = anchorParents[i];
            if (anchor is null)
            {
                effective[i] = added.Id;
                continue;
            }
            ownerCache ??= new Dictionary<string, List<string>?>(StringComparer.Ordinal);
            if (!ownerCache.TryGetValue(anchor, out var chain))
            {
                var candidate = new List<string>();
                chain = ResolveNestedOwnerChainFromScene(world, assets, sceneHandle, anchor, appliedInnerOverrides: null, candidate, depth: 0)
                    ? candidate
                    : null;
                ownerCache[anchor] = chain;
            }
            if (chain is null)
            {
                effective[i] = null;
            }
            else if (chain.Count > 0)
            {
                var localId = StripOwnerChainPrefixes(added.Id, chain);
                effective[i] = $"{string.Join('/', chain)}/{localId}";
            }
            else
            {
                effective[i] = added.Id;
            }
        }
        return effective;
    }

    private static string[] ComputeEffectiveAddedPaths(
        World world,
        Entity rootOwner,
        IReadOnlyList<SceneAddedEntity> addedEntities,
        string?[] anchorParents)
    {
        var effective = new string[addedEntities.Count];
        Dictionary<string, (string? OwnerRelPath, List<string>? OwnerLocalIds)>? ownerCache = null;
        for (var i = 0; i < addedEntities.Count; i++)
        {
            var added = addedEntities[i];
            var anchor = anchorParents[i];
            if (anchor is null)
            {
                effective[i] = added.Id;
                continue;
            }
            ownerCache ??= new Dictionary<string, (string?, List<string>?)>(StringComparer.Ordinal);
            if (!ownerCache.TryGetValue(anchor, out var owner))
            {
                owner = ResolveNestedOwnerForAnchor(world, rootOwner, anchor);
                ownerCache[anchor] = owner;
            }
            if (owner.OwnerRelPath is not null && owner.OwnerLocalIds is not null)
            {
                var localId = StripOwnerChainPrefixes(added.Id, owner.OwnerLocalIds);
                effective[i] = $"{owner.OwnerRelPath}/{localId}";
            }
            else
            {
                effective[i] = added.Id;
            }
        }
        return effective;
    }

    /// <summary>
    /// Resolves the base entity definition for <paramref name="relativePath"/> under <paramref name="rootOwner"/>'s
    /// Scene (following Variant inheritance and nested Scene Instances, excluding <paramref name="rootOwner"/>'s own <c>icicle.SceneOverrides</c>).
    /// </summary>
    internal static ResolvedBaseEntity ResolveBaseEntityInInstance(World world, Entity rootOwner, string relativePath)
    {
        var assets = AssetStore.Of(world);
        var si = world.Get(rootOwner, SceneComponents.SceneInstance);
        if (assets is null || si is null) return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));
        var sceneHandle = (uint)si["scene"]!;
        if (sceneHandle == 0u) return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));

        var compById = BuildComponentMap(world.Registry);
        var found = ResolveBaseEntityFromSceneHandle(world, assets, compById, sceneHandle, relativePath, appliedInnerOverrides: null, depth: 0);
        if (found.Found) return found;

        // Check if relativePath refers to a direct or folded added entity on rootOwner's SceneOverrides.
        var rootOv = world.GetObject<SceneOverrideSet>(rootOwner, SceneComponents.SceneOverrides);
        if (rootOv is { AddedEntities.Count: > 0 })
        {
            var (_, anchorParents) = ComputeAddedEntityAnchors(rootOv.AddedEntities);
            var effectivePaths = ComputeEffectiveAddedPaths(world, rootOwner, rootOv.AddedEntities, anchorParents);
            for (var i = 0; i < rootOv.AddedEntities.Count; i++)
            {
                var added = rootOv.AddedEntities[i];
                if (string.Equals(effectivePaths[i], relativePath, StringComparison.Ordinal))
                {
                    return new ResolvedBaseEntity(
                        false,
                        (JsonObject)added.Components.DeepClone(),
                        new HashSet<string>(StringComparer.Ordinal),
                        IsAddedEntity: true,
                        AddedEntityId: added.Id,
                        AddedEntityIndex: i);
                }
            }
        }
        return found;
    }

    private static ResolvedBaseEntity ResolveBaseEntityFromSceneHandle(
        World world,
        AssetStore assets,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        uint sceneHandle,
        string relativePath,
        SceneOverrideSet? appliedInnerOverrides,
        int depth)
    {
        if (depth > SceneCodec.MaxVariantDepth)
            return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));

        var sceneData = assets.GetData(sceneHandle);
        var raw = sceneData as JsonObject ?? (sceneData as SceneDocument)?.ToJson();
        if (raw is null) return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));

        ResolvedSceneDocument resolved;
        try { resolved = SceneCodec.ResolveSceneDocument(world, raw, sceneHandle); }
        catch { return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal)); }
        if (resolved.Status != SceneResolveStatus.Ready || resolved.Document is null)
            return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));

        var doc = resolved.Document;
        if (appliedInnerOverrides is { IsEmpty: false })
        {
            try { doc = ApplyToDocument(world, doc, appliedInnerOverrides); }
            catch { return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal)); }
        }

        var cov = WorldHasher.GetCoverage(world.Registry);
        Dictionary<string, (ComponentDefinition Component, int Version)> compVers;
        try { compVers = ValueCodec.ValidateComponentVersions(doc["components"], "components", cov.Components); }
        catch { return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal)); }

        var eArr = doc["entities"] as JsonArray;
        if (eArr is null) return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));

        // First look for an exact entity id match in this scene.
        foreach (var item in eArr)
        {
            if (item is not JsonObject eo || !JsonSchemaValidator.TryGetString(eo["id"], out var eid)) continue;
            if (!string.Equals(eid, relativePath, StringComparison.Ordinal)) continue;
            var migrated = MigrateEntityComponents(eo["components"] as JsonObject, compVers, out var implicitReq);
            return new ResolvedBaseEntity(true, migrated, implicitReq);
        }

        // Otherwise check if a prefix matches a nested SceneInstance entity in this scene (longest matching prefix).
        var slash = relativePath.LastIndexOf('/');
        while (slash > 0)
        {
            var prefix = relativePath[..slash];
            var subPath = relativePath[(slash + 1)..];
            foreach (var item in eArr)
            {
                if (item is not JsonObject eo || !JsonSchemaValidator.TryGetString(eo["id"], out var eid)) continue;
                if (!string.Equals(eid, prefix, StringComparison.Ordinal)) continue;
                var comps = eo["components"] as JsonObject;
                if (comps is null || !comps.TryGetPropertyValue(SceneComponents.SceneInstance.Id, out var siNode) || siNode is not JsonObject siObj)
                    break;
                if (!JsonSchemaValidator.TryGetString(siObj["scene"], out var nestedRef) || nestedRef.Length == 0)
                    break;
                var nestedHandle = assets.Lookup(nestedRef);
                if (!nestedHandle.HasValue || nestedHandle.Value == 0u) break;

                SceneOverrideSet? nestedInner = null;
                if (comps.TryGetPropertyValue(SceneComponents.SceneOverrides.Id, out var ovNode) && ovNode is JsonObject ovObj)
                {
                    try { nestedInner = SceneOverrideSet.FromJson(ovObj); }
                    catch { nestedInner = null; }
                }
                return ResolveBaseEntityFromSceneHandle(world, assets, compById, nestedHandle.Value, subPath, nestedInner, depth + 1);
            }
            slash = relativePath.LastIndexOf('/', slash - 1);
        }

        return new ResolvedBaseEntity(false, null, new HashSet<string>(StringComparer.Ordinal));
    }

    internal static JsonObject MigrateEntityComponents(
        JsonObject? rawComps,
        IReadOnlyDictionary<string, (ComponentDefinition Component, int Version)> compVers,
        out HashSet<string> implicitRequired)
    {
        var result = new JsonObject();
        implicitRequired = new HashSet<string>(StringComparer.Ordinal);
        if (rawComps is null) return result;
        foreach (var (cid, rawVal) in rawComps)
        {
            if (!compVers.TryGetValue(cid, out var info)) continue;
            var (c, ver) = info;
            result[cid] = ValueCodec.Migrate(ver, c.Version, c.Migrations, rawVal);
            foreach (var req in ValueCodec.RequiredBy(c))
                implicitRequired.Add(req.Id);
        }
        return result;
    }

    /// <summary>Validates that removing <paramref name="removing"/> from <paramref name="entity"/> will not leave a kept component missing a required dependency.</summary>
    internal static void ValidateDerivedRemoveRequired(
        World world,
        Entity entity,
        IReadOnlyList<ComponentDefinition> removing,
        string path)
    {
        if (removing.Count == 0 || !world.TryLocate(entity, out var arch, out _, out _)) return;
        var remSet = new HashSet<ComponentDefinition>(removing, ReferenceEqualityComparer.Instance);
        foreach (var kept in arch.Components)
        {
            if (remSet.Contains(kept)) continue;
            foreach (var req in ValueCodec.RequiredBy(kept))
            {
                if (remSet.Contains(req))
                {
                    throw IcicleError.InvalidParams(
                        path,
                        $"cannot remove \"{req.Id}\" because \"{kept.Id}\" requires it");
                }
            }
        }
    }

    /// <summary>
    /// Computes minimal field-level diffs for <paramref name="touchedComponents"/> on a derived entity,
    /// updates <paramref name="member"/>.<see cref="SceneMemberRecord.RootOwner"/>'s <c>icicle.SceneOverrides</c>
    /// (removing it when empty), and synchronizes <c>icicle.SpawnedScene.overrideHash</c> so no respawn occurs.
    /// </summary>
    internal static void RecordDerivedComponentOverrides(
        World world,
        SceneMemberRecord member,
        Entity entity,
        IReadOnlyList<ComponentDefinition> touchedComponents,
        string errorPath)
    {
        if (touchedComponents.Count == 0) return;

        var rootOwner = member.RootOwner;
        var relPath = member.RelativePath;
        var baseEntity = ResolveBaseEntityInInstance(world, rootOwner, relPath);
        var currentRootOv = world.GetObject<SceneOverrideSet>(rootOwner, SceneComponents.SceneOverrides) ?? SceneOverrideSet.Empty;
        var assets = AssetStore.Of(world);
        var compById = BuildComponentMap(world.Registry);

        if (baseEntity.IsAddedEntity)
        {
            var addedTargetId = baseEntity.AddedEntityId ?? relPath;
            var addedTargetIndex = baseEntity.AddedEntityIndex;
            var nextAdded = new List<SceneAddedEntity>(currentRootOv.AddedEntities.Count);
            var versions = new Dictionary<string, int>(currentRootOv.Versions, StringComparer.Ordinal);
            for (var i = 0; i < currentRootOv.AddedEntities.Count; i++)
            {
                var added = currentRootOv.AddedEntities[i];
                var isTarget = addedTargetIndex >= 0
                    ? i == addedTargetIndex
                    : string.Equals(added.Id, addedTargetId, StringComparison.Ordinal);
                if (!isTarget)
                {
                    nextAdded.Add(added);
                    continue;
                }
                var comps = (JsonObject)added.Components.DeepClone();
                foreach (var c in touchedComponents)
                {
                    if (IsForbiddenComponent(c)) continue;
                    var hasNow = world.TryLocate(entity, out var arch, out _, out _) && arch.Has(c);
                    if (!hasNow)
                    {
                        comps.Remove(c.Id);
                    }
                    else
                    {
                        comps[c.Id] = EncodeComponentForSceneOverrideAdd(world, c, world.GetRaw(entity, c), member.DirectOwner, $"{errorPath}.{c.Id}");
                        versions[c.Id] = c.Version;
                    }
                }
                nextAdded.Add(new SceneAddedEntity(added.Id, added.Parent, comps));
            }
            var updated = new SceneOverrideSet(versions, currentRootOv.Entities, currentRootOv.RemovedEntities, nextAdded);
            ApplyUpdatedOverrideSetToRoot(world, rootOwner, member, updated);
            return;
        }

        var nextVersions = new Dictionary<string, int>(currentRootOv.Versions, StringComparer.Ordinal);
        var nextEntities = new Dictionary<string, SceneEntityOverride>(currentRootOv.Entities, StringComparer.Ordinal);
        var existingEntOv = nextEntities.GetValueOrDefault(relPath) ?? SceneEntityOverride.Empty;
        var setMap = new Dictionary<string, JsonNode?>(existingEntOv.Set, StringComparer.Ordinal);
        var addMap = new Dictionary<string, JsonNode?>(existingEntOv.Add, StringComparer.Ordinal);
        var remSet = new SortedSet<string>(existingEntOv.Remove, StringComparer.Ordinal);

        var hasArch = world.TryLocate(entity, out var entityArch, out _, out _);
        foreach (var c in touchedComponents)
        {
            if (IsForbiddenComponent(c)) continue;
            var hasNow = hasArch && entityArch!.Has(c);
            var inBaseExplicit = baseEntity.Found && baseEntity.Components is not null && baseEntity.Components.ContainsKey(c.Id);
            var inBaseImplicit = baseEntity.Found && baseEntity.ImplicitRequired.Contains(c.Id);
            var inBase = inBaseExplicit || inBaseImplicit;

            if (hasNow && inBase)
            {
                remSet.Remove(c.Id);
                addMap.Remove(c.Id);
                var rawNow = world.GetRaw(entity, c);
                if (c.IsTag)
                {
                    setMap.Remove(c.Id);
                }
                else if (c.IsObject)
                {
                    var nowJson = CanonicalCloneNonNull(c.Serializer!.Save(rawNow!));
                    if (assets is not null)
                        nowJson = CanonicalizeComponentJson(world.Registry, assets, compById, c.Id, nowJson, $"{errorPath}.{c.Id}") ?? nowJson;
                    var baseNode = inBaseExplicit ? baseEntity.Components![c.Id] : null;
                    var baseCanon = baseNode is null ? null : CanonicalCloneNonNull(baseNode);
                    if (assets is not null && baseCanon is not null)
                        baseCanon = CanonicalizeComponentJson(world.Registry, assets, compById, c.Id, baseCanon, $"{errorPath}.{c.Id}") ?? baseCanon;
                    if (JsonSchemaValidator.NodesEqual(baseCanon, nowJson))
                        setMap.Remove(c.Id);
                    else
                    {
                        setMap[c.Id] = nowJson;
                        nextVersions[c.Id] = c.Version;
                    }
                }
                else
                {
                    var curFull = EncodePodComponentFull(world, c, rawNow, member.DirectOwner, $"{errorPath}.{c.Id}");
                    var baseRawNode = inBaseExplicit ? baseEntity.Components![c.Id] : null;
                    var baseFull = BuildCanonicalFullBasePod(world, assets, compById, c, baseRawNode, $"{errorPath}.{c.Id}");
                    var diff = ComputeMinimalFieldDiff(c, baseFull, curFull);
                    if (diff.Count == 0)
                    {
                        setMap.Remove(c.Id);
                    }
                    else
                    {
                        setMap[c.Id] = diff;
                        nextVersions[c.Id] = c.Version;
                    }
                }
            }
            else if (hasNow && !inBase)
            {
                remSet.Remove(c.Id);
                setMap.Remove(c.Id);
                addMap[c.Id] = EncodeComponentForSceneOverrideAdd(world, c, world.GetRaw(entity, c), member.DirectOwner, $"{errorPath}.{c.Id}");
                nextVersions[c.Id] = c.Version;
            }
            else if (!hasNow && inBase)
            {
                setMap.Remove(c.Id);
                addMap.Remove(c.Id);
                remSet.Add(c.Id);
            }
            else
            {
                setMap.Remove(c.Id);
                addMap.Remove(c.Id);
                remSet.Remove(c.Id);
            }
        }

        var nextEntOv = new SceneEntityOverride(setMap, addMap, [.. remSet]);
        if (nextEntOv.IsEmpty) nextEntities.Remove(relPath);
        else nextEntities[relPath] = nextEntOv;

        var nextRootOv = new SceneOverrideSet(nextVersions, nextEntities, currentRootOv.RemovedEntities, currentRootOv.AddedEntities);
        ApplyUpdatedOverrideSetToRoot(world, rootOwner, member, nextRootOv);
    }

    internal static void ApplyUpdatedOverrideSetToRoot(World world, Entity rootOwner, SceneMemberRecord? member, SceneOverrideSet nextRootOv)
    {
        UpdateRootOverrides(world, rootOwner, nextRootOv);
        if (member.HasValue && member.Value.DirectOwner != rootOwner)
            SyncIntermediateOwners(world, rootOwner, member.Value.DirectOwner, nextRootOv, synced: null);
    }

    internal static void ApplyUpdatedOverrideSetToRoot(
        World world,
        Entity rootOwner,
        IReadOnlyList<SceneMemberRecord> members,
        SceneOverrideSet nextRootOv)
    {
        UpdateRootOverrides(world, rootOwner, nextRootOv);
        HashSet<Entity>? synced = null;
        for (var i = 0; i < members.Count; i++)
        {
            var direct = members[i].DirectOwner;
            if (direct == rootOwner) continue;
            synced ??= [];
            SyncIntermediateOwners(world, rootOwner, direct, nextRootOv, synced);
        }
    }

    private static void UpdateRootOverrides(World world, Entity rootOwner, SceneOverrideSet nextRootOv)
    {
        if (nextRootOv.IsEmpty)
        {
            world.Remove(rootOwner, SceneComponents.SceneOverrides);
            SceneCodec.SyncSpawnedOverrideHash(world, rootOwner, 0u);
        }
        else
        {
            world.Insert(rootOwner, SceneComponents.SceneOverrides.Init(nextRootOv));
            SceneCodec.SyncSpawnedOverrideHash(world, rootOwner, nextRootOv.ContentHash);
        }
    }

    private static void SyncIntermediateOwners(
        World world,
        Entity rootOwner,
        Entity startOwner,
        SceneOverrideSet nextRootOv,
        HashSet<Entity>? synced)
    {
        // Keep intermediate nested SceneInstance owners synced with their folded slice so independent inner reloads keep outer overrides.
        var curOwner = startOwner;
        while (curOwner != rootOwner && world.Alive(curOwner) && SceneInstanceLedger.TryGet(world, curOwner, out var ownerRec))
        {
            if (synced is not null && !synced.Add(curOwner)) break;
            var slice = ExtractNestedSlice(world, rootOwner, ownerRec.RelativePath, nextRootOv);
            if (slice.IsEmpty)
            {
                world.Remove(curOwner, SceneComponents.SceneOverrides);
                SceneCodec.SyncSpawnedOverrideHash(world, curOwner, 0u);
            }
            else
            {
                world.Insert(curOwner, SceneComponents.SceneOverrides.Init(slice));
                SceneCodec.SyncSpawnedOverrideHash(world, curOwner, slice.ContentHash);
            }
            curOwner = ownerRec.DirectOwner;
        }
    }

    private static SceneOverrideSet ExtractNestedSlice(World world, Entity rootOwner, string ownerRelPath, SceneOverrideSet rootOv)
    {
        // Start with the inner SceneOverrides authored on the nested instance in its parent scene, then merge outer slice on top.
        var baseNested = ResolveBaseEntityInInstance(world, rootOwner, ownerRelPath);
        var innerOv = SceneOverrideSet.Empty;
        if (baseNested.Found && baseNested.Components is not null &&
            baseNested.Components.TryGetPropertyValue(SceneComponents.SceneOverrides.Id, out var innerNode) &&
            innerNode is JsonObject innerObj)
        {
            try { innerOv = SceneOverrideSet.FromJson(innerObj); }
            catch { innerOv = SceneOverrideSet.Empty; }
        }

        var prefix = ownerRelPath + "/";
        var subEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        foreach (var (p, ov) in rootOv.Entities)
        {
            if (p.StartsWith(prefix, StringComparison.Ordinal))
                subEntities[p[prefix.Length..]] = ov;
        }
        var subRemoved = new List<string>();
        foreach (var rp in rootOv.RemovedEntities)
        {
            if (rp.StartsWith(prefix, StringComparison.Ordinal))
                subRemoved.Add(rp[prefix.Length..]);
        }
        var subAdded = new List<SceneAddedEntity>();
        if (rootOv.AddedEntities.Count > 0)
        {
            var (indexById, anchorParents) = ComputeAddedEntityAnchors(rootOv.AddedEntities);
            var ownerLocalIds = CollectOwnerLocalIds(world, rootOwner, ownerRelPath);
            for (var i = 0; i < rootOv.AddedEntities.Count; i++)
            {
                var anchor = anchorParents[i];
                if (anchor is null) continue;
                var inOwner = string.Equals(anchor, ownerRelPath, StringComparison.Ordinal) ||
                              anchor.StartsWith(prefix, StringComparison.Ordinal);
                if (!inOwner) continue;

                var added = rootOv.AddedEntities[i];
                var localId = StripOwnerChainPrefixes(added.Id, ownerLocalIds);
                string? localParent;
                if (added.Parent is not null && indexById.ContainsKey(added.Parent))
                {
                    localParent = StripOwnerChainPrefixes(added.Parent, ownerLocalIds);
                }
                else if (string.Equals(added.Parent, ownerRelPath, StringComparison.Ordinal))
                {
                    localParent = null;
                }
                else if (added.Parent is not null && added.Parent.StartsWith(prefix, StringComparison.Ordinal))
                {
                    localParent = added.Parent[prefix.Length..];
                }
                else
                {
                    localParent = added.Parent;
                }
                subAdded.Add(new SceneAddedEntity(localId, localParent, added.Components));
            }
        }

        string?[]? innerEffPaths = null;
        if (innerOv.AddedEntities.Count > 0 &&
            baseNested.Found && baseNested.Components is not null &&
            baseNested.Components.TryGetPropertyValue(SceneComponents.SceneInstance.Id, out var nestedSiNode) &&
            nestedSiNode is JsonObject nestedSiObj &&
            JsonSchemaValidator.TryGetString(nestedSiObj["scene"], out var nestedSceneRef) &&
            nestedSceneRef.Length > 0 &&
            AssetStore.Of(world)?.Lookup(nestedSceneRef) is uint nestedSceneHandle)
        {
            innerEffPaths = ComputeEffectiveAddedPathsForScene(world, nestedSceneHandle, innerOv.AddedEntities);
        }
        var outerSlice = new SceneOverrideSet(rootOv.Versions, subEntities, subRemoved, subAdded);
        return Merge(world.Registry, innerOv, outerSlice, innerEffPaths);
    }

    internal static JsonObject BuildCanonicalFullBasePod(
        World world,
        AssetStore? assets,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        ComponentDefinition c,
        JsonNode? baseRawNode,
        string path)
    {
        var defaults = EncodeDefaultComponent(world, c);
        var merged = baseRawNode is null
            ? defaults
            : (JsonObject)(MergePatchWithIndexedArrays(defaults, baseRawNode) ?? defaults);
        var canonical = assets is not null
            ? (JsonObject)(CanonicalizeComponentJson(world.Registry, assets, compById, c.Id, merged, path) ?? merged)
            : (JsonObject)CanonicalCloneNonNull(merged);
        return canonical;
    }

    internal static JsonObject EncodePodComponentFull(
        World world,
        ComponentDefinition c,
        object? rawVal,
        Entity directOwner,
        string path)
    {
        var assets = AssetStore.Of(world);
        var record = rawVal as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        var obj = new JsonObject();
        foreach (var sf in c.Schema.Fields)
        {
            if (!record.TryGetValue(sf.Name, out var fieldVal) || fieldVal is null) continue;
            var at = $"{path}.{sf.Name}";
            obj[sf.Name] = ValueCodec.EncodeField(
                world,
                sf.Field,
                fieldVal,
                (target, idx) => EncodeRelativeEntityRef(world, target, directOwner, at + idx),
                (h, idx) => EncodeOverrideAssetRef(world, assets, h, at + idx));
        }
        return obj;
    }

    internal static JsonNode EncodeComponentForSceneOverrideAdd(
        World world,
        ComponentDefinition c,
        object? rawVal,
        Entity directOwner,
        string path)
    {
        if (c.IsTag) return new JsonObject();
        if (c.IsObject)
        {
            var saved = CanonicalCloneNonNull(c.Serializer!.Save(rawVal!));
            var assets = AssetStore.Of(world);
            if (assets is not null)
                saved = CanonicalizeComponentJson(world.Registry, assets, BuildComponentMap(world.Registry), c.Id, saved, path) ?? saved;
            return saved;
        }
        var full = EncodePodComponentFull(world, c, rawVal, directOwner, path);
        var defaults = EncodeDefaultComponent(world, c);
        return ComputeMinimalFieldDiff(c, defaults, full);
    }

    private static JsonNode EncodeRelativeEntityRef(World world, Entity target, Entity directOwner, string at)
    {
        if (target.IsNone || !world.Alive(target)) return JsonValue.Create(string.Empty)!;
        if (SceneInstanceLedger.TryGet(world, target, out var targetRec) &&
            targetRec.DirectOwner == directOwner &&
            IsValidRelativePath(targetRec.LocalEntityId))
        {
            return JsonValue.Create(targetRec.LocalEntityId)!;
        }
        throw IcicleError.InvalidParams(at, $"cannot reference Entity {target} outside the Scene Instance in a Scene Override");
    }

    private static JsonNode EncodeOverrideAssetRef(World world, AssetStore? assets, uint handle, string at)
    {
        if (handle == 0u) return JsonValue.Create(string.Empty)!;
        if (assets is null)
            throw IcicleError.InvalidParams(at, "cannot resolve Asset handle without an AssetStore");
        var info = assets.GetInfo(handle)
            ?? throw IcicleError.InvalidParams(at, $"refers to unknown Asset handle {handle}");
        if (!info.Path.StartsWith('#'))
            return JsonValue.Create(assets.CanonicalRef(info.Ref))!;
        var kind = assets.FindKind(info.Kind);
        var data = assets.GetData(handle);
        if (kind?.Inline is not null && data is not null)
            return CanonicalCloneNonNull(AssetReference.WithCanonicalRefs(kind.Inline(data, world.Registry), assets.CanonicalRef));
        throw IcicleError.InvalidParams(at, $"refers to anonymous Asset \"{info.Ref}\" which cannot be serialized in Scene Overrides");
    }

    internal static JsonObject ComputeMinimalFieldDiff(ComponentDefinition c, JsonObject baseFull, JsonObject currentFull)
    {
        var diff = new JsonObject();
        foreach (var sf in c.Schema.Fields)
        {
            baseFull.TryGetPropertyValue(sf.Name, out var bVal);
            currentFull.TryGetPropertyValue(sf.Name, out var cVal);
            var bNorm = CanonicalCloneNonNull(bVal);
            var cNorm = CanonicalCloneNonNull(cVal);
            if (!JsonSchemaValidator.NodesEqual(bNorm, cNorm))
                diff[sf.Name] = cNorm;
        }
        return diff;
    }

    /// <summary>Returns sorted relative paths in <paramref name="overrides"/> that no longer match any base entity.</summary>
    internal static List<string> FindStaleTargets(World world, Entity instance, SceneOverrideSet overrides)
    {
        var stale = new SortedSet<string>(StringComparer.Ordinal);
        if (overrides.IsEmpty) return [];

        foreach (var targetPath in overrides.Entities.Keys)
        {
            var resolved = ResolveBaseEntityInInstance(world, instance, targetPath);
            if (!resolved.Found && !resolved.IsAddedEntity)
                stale.Add(targetPath);
        }
        foreach (var rp in overrides.RemovedEntities)
        {
            var resolved = ResolveBaseEntityInInstance(world, instance, rp);
            if (!resolved.Found && !resolved.IsAddedEntity)
                stale.Add(rp);
        }
        return [.. stale];
    }

    /// <summary>Splits <paramref name="overrides"/> into the subset matching <paramref name="target"/>/<paramref name="component"/>/<paramref name="field"/> and the remainder.</summary>
    internal static (SceneOverrideSet Extracted, SceneOverrideSet Remaining) SplitOverrides(
        SceneOverrideSet overrides,
        string? target,
        string? component,
        string? field,
        World? world = null,
        Entity? rootOwner = null)
    {
        if (overrides.IsEmpty) return (SceneOverrideSet.Empty, SceneOverrideSet.Empty);
        if (target is null) return (overrides, SceneOverrideSet.Empty);

        var exEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var remEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var exRemoved = new List<string>();
        var remRemoved = new List<string>();
        var exAdded = new List<SceneAddedEntity>();
        var remAdded = new List<SceneAddedEntity>();

        var targetPrefix = target + "/";
        bool MatchesTargetOrDescendant(string path) =>
            string.Equals(path, target, StringComparison.Ordinal) ||
            path.StartsWith(targetPrefix, StringComparison.Ordinal);

        if (component is null)
        {
            foreach (var (p, ov) in overrides.Entities)
            {
                if (MatchesTargetOrDescendant(p)) exEntities[p] = ov;
                else remEntities[p] = ov;
            }
            foreach (var rp in overrides.RemovedEntities)
            {
                if (MatchesTargetOrDescendant(rp)) exRemoved.Add(rp);
                else remRemoved.Add(rp);
            }
            if (overrides.AddedEntities.Count > 0)
            {
                var (_, anchorParents) = ComputeAddedEntityAnchors(overrides.AddedEntities);
                var effectivePaths = world is not null && rootOwner.HasValue
                    ? ComputeEffectiveAddedPaths(world, rootOwner.Value, overrides.AddedEntities, anchorParents)
                    : null;

                var extractedAdded = new bool[overrides.AddedEntities.Count];
                var extractedIds = new HashSet<string>(StringComparer.Ordinal);
                var childrenByParent = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                var queue = new Queue<string>();

                for (var i = 0; i < overrides.AddedEntities.Count; i++)
                {
                    var added = overrides.AddedEntities[i];
                    if (added.Parent is not null)
                    {
                        if (!childrenByParent.TryGetValue(added.Parent, out var kids))
                        {
                            kids = [];
                            childrenByParent[added.Parent] = kids;
                        }
                        kids.Add(i);
                    }
                    var matched = effectivePaths is not null
                        ? MatchesTargetOrDescendant(effectivePaths[i]) ||
                          (anchorParents[i] is { } anchor && MatchesTargetOrDescendant(anchor))
                        : MatchesTargetOrDescendant(added.Id) ||
                          (added.Parent is not null && MatchesTargetOrDescendant(added.Parent)) ||
                          (anchorParents[i] is { } fallbackAnchor && MatchesTargetOrDescendant(fallbackAnchor));
                    if (matched)
                    {
                        extractedAdded[i] = true;
                        if (extractedIds.Add(added.Id)) queue.Enqueue(added.Id);
                    }
                }

                // Transitively extract added descendants whose parent is already being extracted.
                while (queue.Count > 0)
                {
                    if (!childrenByParent.TryGetValue(queue.Dequeue(), out var kids)) continue;
                    for (var k = 0; k < kids.Count; k++)
                    {
                        var childIdx = kids[k];
                        if (extractedAdded[childIdx]) continue;
                        extractedAdded[childIdx] = true;
                        var childId = overrides.AddedEntities[childIdx].Id;
                        if (extractedIds.Add(childId)) queue.Enqueue(childId);
                    }
                }

                for (var i = 0; i < overrides.AddedEntities.Count; i++)
                {
                    if (extractedAdded[i]) exAdded.Add(overrides.AddedEntities[i]);
                    else remAdded.Add(overrides.AddedEntities[i]);
                }
            }
        }
        else
        {
            remRemoved.AddRange(overrides.RemovedEntities);
            remAdded.AddRange(overrides.AddedEntities);

            foreach (var (p, ov) in overrides.Entities)
            {
                if (!string.Equals(p, target, StringComparison.Ordinal))
                {
                    remEntities[p] = ov;
                    continue;
                }

                var exSet = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                var remSet = new Dictionary<string, JsonNode?>(ov.Set, StringComparer.Ordinal);
                var exAdd = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                var remAdd = new Dictionary<string, JsonNode?>(ov.Add, StringComparer.Ordinal);
                var exRem = new List<string>();
                var remRem = new List<string>(ov.Remove);

                if (field is null)
                {
                    if (remSet.Remove(component, out var sv)) exSet[component] = sv;
                    if (remAdd.Remove(component, out var av)) exAdd[component] = av;
                    if (remRem.Remove(component)) exRem.Add(component);
                }
                else
                {
                    if (remSet.TryGetValue(component, out var sv) && sv is JsonObject sObj &&
                        sObj.TryGetPropertyValue(field, out var sfv))
                    {
                        exSet[component] = new JsonObject { [field] = sfv?.DeepClone() };
                        var nextSObj = (JsonObject)sObj.DeepClone();
                        nextSObj.Remove(field);
                        if (nextSObj.Count == 0) remSet.Remove(component);
                        else remSet[component] = nextSObj;
                    }
                    else if (remAdd.TryGetValue(component, out var av) && av is JsonObject aObj &&
                             aObj.TryGetPropertyValue(field, out var afv))
                    {
                        exAdd[component] = new JsonObject { [field] = afv?.DeepClone() };
                        var nextAObj = (JsonObject)aObj.DeepClone();
                        nextAObj.Remove(field);
                        remAdd[component] = nextAObj;
                    }
                }

                var exOv = new SceneEntityOverride(exSet, exAdd, exRem);
                var remOv = new SceneEntityOverride(remSet, remAdd, remRem);
                if (!exOv.IsEmpty) exEntities[p] = exOv;
                if (!remOv.IsEmpty) remEntities[p] = remOv;
            }
        }

        return (
            new SceneOverrideSet(overrides.Versions, exEntities, exRemoved, exAdded),
            new SceneOverrideSet(overrides.Versions, remEntities, remRemoved, remAdded));
    }

    internal static bool IsImplicitlyRequiredByAdd(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        SceneEntityOverride? entityOv,
        string componentId)
    {
        if (entityOv is not { Add.Count: > 0 }) return false;
        foreach (var addCid in entityOv.Add.Keys)
        {
            if (!compById.TryGetValue(addCid, out var addedComp)) continue;
            foreach (var req in ValueCodec.RequiredBy(addedComp))
            {
                if (string.Equals(req.Id, componentId, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Restores <paramref name="c"/> on a live derived entity to match base + <paramref name="remainingEntityOv"/> in-place.</summary>
    internal static void RestoreDerivedComponentInPlace(
        World world,
        Entity targetEntity,
        SceneMemberRecord member,
        ComponentDefinition c,
        ResolvedBaseEntity baseEntity,
        SceneEntityOverride? remainingEntityOv,
        string path)
    {
        var assets = AssetStore.Of(world);
        var compById = BuildComponentMap(world.Registry);
        var inBaseExplicit = baseEntity.Found && baseEntity.Components is not null && baseEntity.Components.ContainsKey(c.Id);
        var inBaseImplicit = baseEntity.Found && baseEntity.ImplicitRequired.Contains(c.Id);
        var inRemAddImplicit = IsImplicitlyRequiredByAdd(compById, remainingEntityOv, c.Id);
        var inBase = inBaseExplicit || inBaseImplicit || inRemAddImplicit;

        var ledger = SceneInstanceLedger.For(world);
        object ResolveSceneEntity(JsonNode? raw, string at)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var empty) && empty.Length == 0))
                return Entity.None;
            if (!JsonSchemaValidator.TryGetString(raw, out var localId))
                throw new SceneError(at, "must be a relative Scene Id");
            var ownerPrefix = SceneInstanceLedger.TryGet(world, member.DirectOwner, out var ownerRec)
                ? ownerRec.RelativePath + "/"
                : string.Empty;
            var found = ledger.FindMember(world, member.RootOwner, ownerPrefix + localId);
            return found ?? Entity.None;
        }

        if (remainingEntityOv is not null && remainingEntityOv.Remove.Contains(c.Id, StringComparer.Ordinal))
        {
            world.Remove(targetEntity, c);
            return;
        }

        JsonNode? targetJson = null;
        if (remainingEntityOv is not null && remainingEntityOv.Add.TryGetValue(c.Id, out var remAddVal))
        {
            targetJson = c.IsObject || c.IsTag
                ? remAddVal
                : MergePatchWithIndexedArrays(EncodeDefaultComponent(world, c), remAddVal);
        }
        else if (inBase)
        {
            var baseNode = inBaseExplicit ? baseEntity.Components![c.Id] : null;
            if (c.IsTag)
            {
                targetJson = new JsonObject();
            }
            else if (c.IsObject)
            {
                targetJson = remainingEntityOv is not null && remainingEntityOv.Set.TryGetValue(c.Id, out var remSetObj)
                    ? remSetObj
                    : baseNode;
            }
            else
            {
                var baseFull = BuildCanonicalFullBasePod(world, assets, compById, c, baseNode, path);
                targetJson = remainingEntityOv is not null && remainingEntityOv.Set.TryGetValue(c.Id, out var remSetPod)
                    ? MergePatchWithIndexedArrays(baseFull, remSetPod)
                    : baseFull;
            }
        }
        else
        {
            world.Remove(targetEntity, c);
            return;
        }

        if (c.IsTag)
        {
            world.Insert(targetEntity, c.Init());
        }
        else if (c.IsObject)
        {
            world.Insert(targetEntity, c, c.Serializer!.Load(targetJson));
        }
        else
        {
            var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
            var decoded = ValueCodec.DecodeFields(
                c.Schema,
                targetJson,
                path,
                ResolveSceneEntity,
                (aNode, at, kind) =>
                {
                    ValueCodec.ValidateAssetLeaf(world, aNode, at, kind, allowInline: true);
                    return aNode ?? (object)DBNull.Value;
                },
                lazyCanonical);
            var full = ValueCodec.MaterializeRecord(world, c.Schema, decoded, path);
            c.Schema.FillDefaults(full);
            world.Insert(targetEntity, c, full);
        }
    }

    /// <summary>Merges <paramref name="toApply"/> into a source <c>.scene</c> document (folding into <c>overrides</c> when the source is a Scene Variant).</summary>
    internal static JsonObject ApplyToSourceDocument(World world, JsonObject sourceDoc, SceneOverrideSet toApply)
    {
        if (toApply.IsEmpty) return (JsonObject)sourceDoc.DeepClone();

        var doc = (JsonObject)sourceDoc.DeepClone();
        if (doc.ContainsKey("base"))
        {
            // Source is a Scene Variant: apply entries targeting Variant's own entities (including nested own
            // SceneInstances and transitively added descendants) directly, and fold inherited entries into `overrides`.
            var compById = BuildComponentMap(world.Registry);
            var ownEntityIds = new HashSet<string>(StringComparer.Ordinal);
            var ownInstanceIds = new HashSet<string>(StringComparer.Ordinal);
            if (doc["entities"] is JsonArray varEnts)
            {
                foreach (var item in varEnts)
                {
                    if (item is not JsonObject eo || !JsonSchemaValidator.TryGetString(eo["id"], out var eid)) continue;
                    ownEntityIds.Add(eid);
                    if (eo["components"] is JsonObject ec)
                    {
                        foreach (var (cid, _) in ec)
                        {
                            if (compById.TryGetValue(cid, out var c) && IsOverrideableSceneInstance(c))
                            {
                                ownInstanceIds.Add(eid);
                                break;
                            }
                        }
                    }
                }
            }
            foreach (var (p, ov) in toApply.Entities)
            {
                if (!ownEntityIds.Contains(p)) continue;
                foreach (var cid in ov.Add.Keys.Concat(ov.Set.Keys))
                {
                    if (compById.TryGetValue(cid, out var c) && IsOverrideableSceneInstance(c))
                    {
                        ownInstanceIds.Add(p);
                        break;
                    }
                }
            }

            bool MatchesOwnInstancePrefix(string relPath)
            {
                var slash = relPath.LastIndexOf('/');
                while (slash > 0)
                {
                    if (ownInstanceIds.Contains(relPath[..slash])) return true;
                    slash = relPath.LastIndexOf('/', slash - 1);
                }
                return false;
            }

            var ownEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
            var inheritedEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
            foreach (var (p, ov) in toApply.Entities)
            {
                if (ownEntityIds.Contains(p) || MatchesOwnInstancePrefix(p)) ownEntities[p] = ov;
                else inheritedEntities[p] = ov;
            }
            var ownRemoved = new List<string>();
            var inheritedRemoved = new List<string>();
            foreach (var rp in toApply.RemovedEntities)
            {
                if (ownEntityIds.Contains(rp) || MatchesOwnInstancePrefix(rp)) ownRemoved.Add(rp);
                else inheritedRemoved.Add(rp);
            }

            var ownAddedSet = new HashSet<int>();
            var ownAddedIds = new HashSet<string>(StringComparer.Ordinal);
            var addedChanged = true;
            while (addedChanged)
            {
                addedChanged = false;
                for (var i = 0; i < toApply.AddedEntities.Count; i++)
                {
                    if (ownAddedSet.Contains(i)) continue;
                    var ae = toApply.AddedEntities[i];
                    if (ae.Parent is not null &&
                        (ownEntityIds.Contains(ae.Parent) ||
                         MatchesOwnInstancePrefix(ae.Parent) ||
                         ownAddedIds.Contains(ae.Parent)))
                    {
                        ownAddedSet.Add(i);
                        ownAddedIds.Add(ae.Id);
                        addedChanged = true;
                    }
                }
            }
            var ownAdded = new List<SceneAddedEntity>();
            var inheritedAdded = new List<SceneAddedEntity>();
            for (var i = 0; i < toApply.AddedEntities.Count; i++)
            {
                if (ownAddedSet.Contains(i)) ownAdded.Add(toApply.AddedEntities[i]);
                else inheritedAdded.Add(toApply.AddedEntities[i]);
            }

            // Expand inheritedRemoved across base-chain descendants so Variant own entities whose ChildOf.parent
            // or EntityRefs point into removed base subtrees are pruned/cleared cleanly.
            var removedBaseIds = new HashSet<string>(inheritedRemoved, StringComparer.Ordinal);
            if (removedBaseIds.Count > 0 && doc.TryGetPropertyValue("base", out var baseRefNode) && baseRefNode is not null)
            {
                try
                {
                    var baseProbe = new JsonObject
                    {
                        ["format"] = SceneDocument.CurrentFormat,
                        ["base"] = baseRefNode.DeepClone(),
                    };
                    var resolvedBase = SceneCodec.ResolveSceneDocument(world, baseProbe, selfHandle: null);
                    if (resolvedBase.Status == SceneResolveStatus.Ready && resolvedBase.Document?["entities"] is JsonArray baseEnts)
                    {
                        var baseParents = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var item in baseEnts)
                        {
                            if (item is JsonObject eo &&
                                JsonSchemaValidator.TryGetString(eo["id"], out var bid) &&
                                eo["components"] is JsonObject bc &&
                                bc[CoreComponents.ChildOf.Id] is JsonObject co &&
                                JsonSchemaValidator.TryGetString(co["parent"], out var bp) && bp.Length > 0)
                            {
                                baseParents[bid] = bp;
                            }
                        }
                        ExpandRemovedDescendants(baseParents, removedBaseIds);
                    }
                }
                catch (SceneError)
                {
                    // Fall back to direct inheritedRemoved when base cannot be resolved here.
                }
            }

            if (removedBaseIds.Count > 0 && doc["entities"] is JsonArray varEntsForPrune)
            {
                var ownParents = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in varEntsForPrune)
                {
                    if (item is JsonObject eo &&
                        JsonSchemaValidator.TryGetString(eo["id"], out var eid) &&
                        eo["components"] is JsonObject ec &&
                        ec[CoreComponents.ChildOf.Id] is JsonObject co &&
                        JsonSchemaValidator.TryGetString(co["parent"], out var ep) && ep.Length > 0)
                    {
                        ownParents[eid] = ep;
                    }
                }
                var prunedOwn = new HashSet<string>(ownRemoved, StringComparer.Ordinal);
                ExpandRemovedDescendants(ownParents, prunedOwn, extraParentSeeds: removedBaseIds, newlyAdded: ownRemoved);
            }

            if (ownEntities.Count > 0 || ownRemoved.Count > 0 || ownAdded.Count > 0)
            {
                var ownSlice = new SceneOverrideSet(toApply.Versions, ownEntities, ownRemoved, ownAdded);
                var updatedOwn = ApplyToDocument(world, doc, ownSlice);
                doc["components"] = updatedOwn["components"]?.DeepClone();
                doc["entities"] = updatedOwn["entities"]?.DeepClone();
                TrimDefaultPodFieldsInScene(world, doc);
            }

            if (removedBaseIds.Count > 0 && doc["entities"] is JsonArray finalOwnEnts)
            {
                foreach (var item in finalOwnEnts)
                {
                    if (item is JsonObject eo && eo["components"] is JsonObject comps)
                        ClearRemovedEntityRefs(compById, comps, removedBaseIds);
                }
            }

            var inheritedSlice = new SceneOverrideSet(toApply.Versions, inheritedEntities, inheritedRemoved, inheritedAdded);
            if (!inheritedSlice.IsEmpty)
            {
                var existingVariantOv = doc.TryGetPropertyValue("overrides", out var evo) && evo is not null
                    ? SceneOverrideSet.FromJson(evo, "overrides")
                    : SceneOverrideSet.Empty;
                string?[]? variantInnerEffPaths = null;
                if (existingVariantOv.AddedEntities.Count > 0 &&
                    doc.TryGetPropertyValue("base", out var variantBaseNode) &&
                    JsonSchemaValidator.TryGetString(variantBaseNode, out var variantBaseRef) &&
                    variantBaseRef.Length > 0 &&
                    AssetStore.Of(world)?.Lookup(variantBaseRef) is uint variantBaseHandle)
                {
                    variantInnerEffPaths = ComputeEffectiveAddedPathsForScene(world, variantBaseHandle, existingVariantOv.AddedEntities);
                }
                var mergedVariantOv = Merge(world.Registry, existingVariantOv, inheritedSlice, variantInnerEffPaths);
                mergedVariantOv = Canonicalize(world, mergedVariantOv, "overrides");
                if (mergedVariantOv.IsEmpty) doc.Remove("overrides");
                else doc["overrides"] = mergedVariantOv.ToJson();
            }
            return doc;
        }

        var applied = ApplyToDocument(world, doc, toApply);
        TrimDefaultPodFieldsInScene(world, applied);
        return applied;
    }

    private static void TrimDefaultPodFieldsInScene(World world, JsonObject sceneDoc)
    {
        if (sceneDoc["entities"] is not JsonArray eArr) return;
        var compById = BuildComponentMap(world.Registry);
        foreach (var item in eArr)
        {
            if (item is not JsonObject eo || eo["components"] is not JsonObject comps) continue;
            foreach (var (cid, cVal) in comps.ToArray())
            {
                if (!compById.TryGetValue(cid, out var c) || c.IsObject || c.IsTag || cVal is not JsonObject fObj) continue;
                var defaults = EncodeDefaultComponent(world, c);
                var trimmed = new JsonObject();
                foreach (var sf in c.Schema.Fields)
                {
                    if (!fObj.TryGetPropertyValue(sf.Name, out var v) || v is null) continue;
                    defaults.TryGetPropertyValue(sf.Name, out var defV);
                    if (!ValueCodec.RefersToEntities(sf.Field) && JsonSchemaValidator.NodesEqual(CanonicalCloneNonNull(defV), CanonicalCloneNonNull(v)))
                        continue;
                    trimmed[sf.Name] = v.DeepClone();
                }
                comps[cid] = trimmed;
            }
        }
    }
}
