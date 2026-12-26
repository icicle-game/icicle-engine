using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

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

    /// <summary>The entry that gives an Entity without Components the ones of this Entity.</summary>
    internal SceneEntityOverride AsEntry() => new(add: Components.ToDictionary(static kv => kv.Key, static kv => kv.Value));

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
public static partial class SceneOverrides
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

    /// <summary>
    /// Canonicalizes all <c>AssetRef</c> leaves inside <paramref name="overrides"/> via <see cref="AssetStore.CanonicalRef"/>;
    /// an invalid set or a malformed reference throws <see cref="SceneError"/>.
    /// </summary>
    public static SceneOverrideSet Canonicalize(World world, SceneOverrideSet overrides, string path = "overrides")
    {
        if (overrides.IsEmpty) return SceneOverrideSet.Empty;
        var compById = BuildComponentMap(world.Registry);
        if (AssetStore.Of(world) is not { } assets)
        {
            ValidateSyntax(compById, overrides, path);
            return overrides;
        }
        return WalkAssetLeaves(overrides, compById, strict: true, path, (_, value, _) => CanonicalAssetLeaf(assets, value));
    }

    /// <summary>The form of <paramref name="overrides"/> the World Hash reads: canonical, and never throwing on an invalid nested set or a malformed reference.</summary>
    internal static JsonObject ToCanonicalJsonForHash(SceneOverrideSet overrides, AssetStore? store)
    {
        if (overrides.IsEmpty) return new JsonObject();
        if (store is null) return overrides.ToJson();
        return WalkAssetLeaves(overrides, BuildComponentMap(store.Registry), strict: false, "overrides", (_, value, _) => CanonicalAssetLeaf(store, value))
            .ToJson();
    }

    /// <summary>
    /// Rebuilds <paramref name="overrides"/> with every Asset field leaf, each element of an Asset list included, replaced by what
    /// <paramref name="leaf"/> returns (<see langword="null"/> keeps the leaf), descending into nested <c>icicle.SceneOverrides</c>
    /// values. <paramref name="leaf"/> gets the leaf's path inside the set that holds it, such as
    /// <c>entities.body.set.game.Render.mat</c>. <paramref name="leaf"/> throws <see cref="ArgumentOutOfRangeException"/> for a
    /// malformed reference. Strict: every set, nested ones included, must be valid and hold no malformed reference, else
    /// <see cref="SceneError"/> at a path under <paramref name="path"/>. Lenient: no set is validated, and a nested value that is
    /// not a set, or a malformed reference at any depth, stays as written.
    /// </summary>
    internal static SceneOverrideSet WalkAssetLeaves(
        SceneOverrideSet overrides,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        bool strict,
        string path,
        Func<FieldSchema, JsonNode, string, JsonNode?> leaf)
    {
        if (strict) ValidateSyntax(compById, overrides, path);

        Dictionary<string, JsonNode?> Walk(IReadOnlyDictionary<string, JsonNode?> comps, string at)
        {
            var next = new Dictionary<string, JsonNode?>(comps.Count, StringComparer.Ordinal);
            foreach (var (cid, value) in comps)
                next[cid] = WalkComponent(compById, cid, value, strict, path, $"{at}.{cid}", leaf);
            return next;
        }

        var entities = new Dictionary<string, SceneEntityOverride>(overrides.Entities.Count, StringComparer.Ordinal);
        foreach (var (target, ov) in overrides.Entities)
            entities[target] = new SceneEntityOverride(Walk(ov.Set, $"entities.{target}.set"), Walk(ov.Add, $"entities.{target}.add"), ov.Remove);

        var added = new List<SceneAddedEntity>(overrides.AddedEntities.Count);
        for (var i = 0; i < overrides.AddedEntities.Count; i++)
        {
            var a = overrides.AddedEntities[i];
            var comps = new JsonObject();
            foreach (var (cid, value) in a.Components)
                comps[cid] = WalkComponent(compById, cid, value, strict, path, $"addedEntities[{i}].components.{cid}", leaf);
            added.Add(new SceneAddedEntity(a.Id, a.Parent, comps));
        }

        return new SceneOverrideSet(overrides.Versions, entities, overrides.RemovedEntities, added);
    }

    /// <summary>Walks one Component value the way the set overload walks each of a set's; <paramref name="path"/> is the value's own path.</summary>
    internal static JsonNode WalkAssetLeaves(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        string cid,
        JsonNode? value,
        bool strict,
        string path,
        Func<FieldSchema, JsonNode, string, JsonNode?> leaf) =>
        WalkComponent(compById, cid, value, strict, string.Empty, path, leaf);

    /// <summary>Walks a Component value at <paramref name="at"/> inside the set at <paramref name="setPath"/>.</summary>
    private static JsonNode WalkComponent(
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        string cid,
        JsonNode? value,
        bool strict,
        string setPath,
        string at,
        Func<FieldSchema, JsonNode, string, JsonNode?> leaf)
    {
        if (value is null) return JsonValue.Create(string.Empty);
        if (string.Equals(cid, SceneComponents.SceneOverrides.Id, StringComparison.Ordinal) && value is JsonObject nestedJson)
        {
            var nestedPath = Under(setPath, at);
            SceneOverrideSet nested;
            if (strict)
            {
                nested = SceneOverrideSet.FromJson(nestedJson, nestedPath);
            }
            else
            {
                try { nested = SceneOverrideSet.FromJson(nestedJson, nestedPath); }
                catch (SceneError) { return CanonicalCloneNonNull(value); }
            }
            return WalkAssetLeaves(nested, compById, strict, nestedPath, leaf).ToJson();
        }
        if (!compById.TryGetValue(cid, out var c) || c.IsObject || value is not JsonObject fields)
            return CanonicalCloneNonNull(value);

        var copy = new JsonObject();
        foreach (var (name, fieldValue) in fields.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            copy[name] = c.Schema.TryGetField(name, out var sf)
                ? WalkField(sf.Field, fieldValue, strict, setPath, $"{at}.{name}", leaf)
                : CanonicalCloneNonNull(fieldValue);
        }
        return copy;
    }

    private static string Under(string setPath, string at) => setPath.Length == 0 ? at : $"{setPath}.{at}";

    private static JsonNode WalkField(
        FieldSchema field,
        JsonNode? value,
        bool strict,
        string setPath,
        string at,
        Func<FieldSchema, JsonNode, string, JsonNode?> leaf)
    {
        if (value is null) return JsonValue.Create(string.Empty);
        if (field.Element is not null)
        {
            if (value is JsonArray arr)
            {
                var next = new JsonArray();
                for (var i = 0; i < arr.Count; i++)
                    next.Add((JsonNode?)WalkField(field.Element, arr[i], strict, setPath, $"{at}[{i}]", leaf));
                return next;
            }
            if (value is JsonObject idxObj)
            {
                var next = new JsonObject();
                foreach (var (k, v) in idxObj.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    next[k] = WalkField(field.Element, v, strict, setPath, $"{at}[{k}]", leaf);
                return next;
            }
            return CanonicalCloneNonNull(value);
        }
        if (field.AssetKind is null && field.LazyAssetKind is null) return CanonicalCloneNonNull(value);
        JsonNode? replaced;
        try { replaced = leaf(field, value, at); }
        catch (ArgumentOutOfRangeException ex) when (strict) { throw new SceneError(Under(setPath, at), ex.Message); }
        catch (ArgumentOutOfRangeException) { replaced = null; } // A malformed reference names no Asset.
        return replaced ?? CanonicalCloneNonNull(value);
    }

    /// <summary>Canonicalizes one override Component value, its nested Scene Overrides included; throws on an invalid nested set or a malformed reference.</summary>
    private static JsonNode CanonicalizeComponentJson(
        AssetStore assets,
        IReadOnlyDictionary<string, ComponentDefinition> compById,
        string cid,
        JsonNode? value,
        string path) =>
        WalkAssetLeaves(compById, cid, value, strict: true, path, (_, leafValue, _) => CanonicalAssetLeaf(assets, leafValue));

    /// <summary>An Asset leaf with its references in canonical form; a malformed reference throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    private static JsonNode CanonicalAssetLeaf(AssetStore assets, JsonNode value)
    {
        if (JsonSchemaValidator.TryGetString(value, out var s) && s.Length > 0)
            return JsonValue.Create(assets.CanonicalRef(s));
        if (value is JsonObject inlineObj)
            return CanonicalCloneNonNull(AssetReference.WithCanonicalRefs(inlineObj, assets.CanonicalRef));
        return JsonValue.Create(string.Empty);
    }

    private static void ValidateSyntax(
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

    /// <summary>
    /// Merges <paramref name="outer"/> on top of <paramref name="inner"/> deterministically (outer wins). An outer entry
    /// reaches an inner added Entity at the path it lands at in <paramref name="innerPaths"/> (the inner set's paths), and
    /// at no other path. An outer entry that its Entity can never take throws <see cref="SceneError"/> at
    /// <paramref name="outerEntities"/> and its path.
    /// </summary>
    internal static SceneOverrideSet Merge(
        IRegistry registry, SceneOverrideSet inner, SceneOverrideSet outer, ScenePathMap innerPaths, string outerEntities = "overrides.entities.")
    {
        if (inner.IsEmpty) return outer;
        if (outer.IsEmpty) return inner;

        var compById = BuildComponentMap(registry);
        var versions = new Dictionary<string, int>(StringComparer.Ordinal);

        SceneEntityOverride Current(SceneEntityOverride entry, SceneOverrideSet of)
        {
            foreach (var id in entry.Set.Keys.Concat(entry.Add.Keys))
            {
                if (compById.TryGetValue(id, out var c)) versions[id] = c.Version;
            }
            return entry.Migrated(compById, of.Versions);
        }

        JsonObject ComponentsOf(SceneAddedEntity added, SceneOverrideSet of)
        {
            var comps = new JsonObject();
            foreach (var (id, value) in Current(added.AsEntry(), of).Add) comps[id] = value?.DeepClone();
            return comps;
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
                if (innerPaths.IsAtOrUnder(entityPath, rp)) return true;
            }
            return false;
        }

        // Where each inner added Entity lands; only outer entities and removals look at it, so it is resolved only for them.
        var lookedUp = outer.Entities.Count > 0 || outer.RemovedEntities.Count > 0;
        var innerAddedPaths = new string[inner.AddedEntities.Count];
        var innerAddedLandsInRemoved = new bool[inner.AddedEntities.Count];
        var innerAddedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < inner.AddedEntities.Count; i++)
        {
            innerAddedIds.Add(inner.AddedEntities[i].Id);
            if (!lookedUp)
            {
                innerAddedPaths[i] = inner.AddedEntities[i].Id;
                continue;
            }
            var landing = innerPaths.Added(i);
            innerAddedPaths[i] = landing.Path;
            innerAddedLandsInRemoved[i] = outer.RemovedEntities.Any(landing.IsAtOrUnder);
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
                var landsAt = innerAddedPaths[i];
                // A parent that names another inner added Entity goes with that Entity; any other parent is a path.
                var parentRemoved = ia.Parent is not null &&
                    (innerAddedIds.Contains(ia.Parent) ? removedInnerAdded.Contains(ia.Parent) : IsRemovedByOuter(ia.Parent));
                if (innerAddedLandsInRemoved[i] || parentRemoved)
                {
                    removedInnerAdded.Add(ia.Id);
                    if (outerRemovedSet.Contains(landsAt)) cancelledOuterRemoved.Add(landsAt);
                    if (outer.Entities.ContainsKey(landsAt)) consumedOuterEntities.Add(landsAt);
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
            var comps = ComponentsOf(ia, inner);
            if (outer.Entities.TryGetValue(innerAddedPaths[i], out var outerOnAdded))
            {
                consumedOuterEntities.Add(innerAddedPaths[i]);
                Current(outerOnAdded, outer).ApplyTo(comps, compById, world: null, outerEntities + innerAddedPaths[i]);
            }
            addedList.Add(new SceneAddedEntity(ia.Id, ia.Parent, comps));
        }

        foreach (var oa in outer.AddedEntities)
            addedList.Add(new SceneAddedEntity(oa.Id, oa.Parent, ComponentsOf(oa, outer)));

        // Merge per-entity overrides.
        var entities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        foreach (var (p, entry) in inner.Entities)
        {
            if (!IsRemovedByOuter(p)) entities[p] = Current(entry, inner);
        }
        foreach (var (p, entry) in outer.Entities)
        {
            if (consumedOuterEntities.Contains(p)) continue;
            var over = Current(entry, outer);
            entities[p] = entities.TryGetValue(p, out var under)
                ? under.Then(over, compById, id => innerPaths.Find(p)?.Components.ContainsKey(id) != false, outerEntities + p)
                : over;
        }

        return new SceneOverrideSet(versions, entities, [.. removed], addedList);
    }

    internal static bool IsOverrideableSceneInstance(ComponentDefinition c) =>
        ReferenceEquals(c, SceneComponents.SceneInstance) ||
        ValueCodec.RequiredBy(c).Any(static r => ReferenceEquals(r, SceneComponents.SceneInstance));

    /// <summary>The Scene reference of the <c>icicle.SceneInstance</c> in document components <paramref name="comps"/>, or null.</summary>
    internal static string? SceneRefOf(JsonObject comps) =>
        comps[SceneComponents.SceneInstance.Id] is JsonObject si && JsonSchemaValidator.TryGetString(si["scene"], out var scene) ? scene : null;

    private sealed record NestedSlice(Dictionary<string, SceneEntityOverride> Entities, List<string> Removed, List<SceneAddedEntity> Added);

    /// <summary>
    /// Validates and applies <paramref name="overrides"/> onto a cloned copy of <paramref name="baseDoc"/>,
    /// returning a resolved <c>icicle.scene@1</c> <see cref="JsonObject"/> ready for <see cref="SceneCodec.LoadScene"/>.
    /// Throws <see cref="SceneNotReadyException"/> when overrides fold into a nested Scene Instance whose added Entities
    /// they target and that Scene is still loading.
    /// </summary>
    internal static JsonObject ApplyToDocument(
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
            }
            baseIds.Add(id);
            baseComps.Add(migratedComps);
            baseIndexById[id] = i;
        }

        var paths = ScenePathMap.OfDocument(world, doc, overrides);

        // The part of the overrides inside each Scene Instance of this document, which the instance folds into its own.
        var slices = new Dictionary<string, NestedSlice>(StringComparer.Ordinal);
        NestedSlice SliceOf(string instance)
        {
            if (!slices.TryGetValue(instance, out var slice))
                slices[instance] = slice = new NestedSlice(new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal), [], []);
            return slice;
        }

        // Step 2: Resolve removedEntities; entries inside a removed Scene Instance go with it.
        var removedSet = paths.Removed();
        foreach (var rp in overrides.RemovedEntities)
        {
            if (removedSet.Contains(rp)) continue;
            if (paths.OuterOwner(rp) is not { } inside) staleTargets?.Add(rp);
            else if (!removedSet.Contains(inside.Owner)) SliceOf(inside.Owner).Removed.Add(inside.Inner);
        }

        // Step 3: Apply per-entity overrides (direct onto base entities, or fold into nested SceneInstances).
        foreach (var (targetPath, ov) in overrides.Entities)
        {
            if (removedSet.Contains(targetPath)) continue;
            if (baseIndexById.TryGetValue(targetPath, out var idx))
                ov.Migrated(compById, overrides.Versions).ApplyTo(baseComps[idx], compById, world, $"{path}.entities.{targetPath}");
            else if (paths.OuterOwner(targetPath) is not { } inside)
                staleTargets?.Add(targetPath);
            else if (!removedSet.Contains(inside.Owner))
                SliceOf(inside.Owner).Entities[inside.Inner] = ov;
        }

        // Step 4: Validate and materialize addedEntities (or fold into nested SceneInstances).
        var liveBaseIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < baseIds.Count; i++)
        {
            if (!removedSet.Contains(baseIds[i])) liveBaseIds.Add(baseIds[i]);
        }

        var localAdded = new List<(SceneAddedEntity Added, int SourceIndex)>();
        var localAddedById = new Dictionary<string, (SceneAddedEntity Added, int SourceIndex)>(StringComparer.Ordinal);
        var addedIndexById = ComputeAddedEntityAnchors(overrides.AddedEntities).IndexById;

        for (var i = 0; i < overrides.AddedEntities.Count; i++)
        {
            var added = overrides.AddedEntities[i];
            if (paths.OuterOwnerOfAdded(i) is { } instance && !removedSet.Contains(instance))
            {
                SliceOf(instance).Added.Add(InOwner(added, addedIndexById, [instance]));
                continue;
            }

            if (liveBaseIds.Contains(added.Id))
                throw new SceneError($"{path}.addedEntities[{i}].id", $"duplicates existing entity \"{added.Id}\"");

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
                    cur = paths.ParentOf(cur);
            }
        }

        var addedComps = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (added, _) in localAdded)
        {
            var comps = new JsonObject();
            added.AsEntry().Migrated(compById, overrides.Versions).ApplyTo(comps, compById, world, path);
            if (!string.IsNullOrEmpty(added.Parent)) comps[CoreComponents.ChildOf.Id] = new JsonObject { ["parent"] = added.Parent };
            addedComps[added.Id] = comps;
        }

        // Fold each slice into its Scene Instance's icicle.SceneOverrides component. A slice keeps only the versions it uses.
        var sliceVersions = new Dictionary<string, int>(overrides.Versions, StringComparer.Ordinal);
        if (slices.Count > 0)
        {
            foreach (var cid in overrides.Entities.Values.SelectMany(static ov => ov.Set.Keys.Concat(ov.Add.Keys))
                .Concat(overrides.AddedEntities.SelectMany(static a => a.Components.Select(static c => c.Key))))
            {
                sliceVersions.TryAdd(cid, compById[cid].Version);
            }
        }

        foreach (var (instId, slice) in slices)
        {
            var (comps, at) = baseIndexById.TryGetValue(instId, out var idx)
                ? (baseComps[idx], $"entities[{idx}].components")
                : (addedComps[instId], $"{path}.addedEntities[{localAddedById[instId].SourceIndex}].components");
            var existingInner = comps.TryGetPropertyValue(SceneComponents.SceneOverrides.Id, out var innerNode) && innerNode is not null
                ? SceneOverrideSet.FromJson(innerNode, $"{at}.{SceneComponents.SceneOverrides.Id}")
                : SceneOverrideSet.Empty;

            var outerSlice = new SceneOverrideSet(sliceVersions, slice.Entities, slice.Removed, slice.Added);
            var innerPaths = ScenePathMap.OfScene(world, SceneRefOf(comps), existingInner, $"{at}.{SceneComponents.SceneInstance.Id}.scene");
            var merged = Merge(world.Registry, existingInner, outerSlice, innerPaths, $"{path}.entities.{instId}/");
            if (merged.IsEmpty) comps.Remove(SceneComponents.SceneOverrides.Id);
            else comps[SceneComponents.SceneOverrides.Id] = merged.ToJson();
        }

        // Step 5: Assemble final entities list, rewriting dangling EntityRefs pointing to removed entities -> "".
        var outEntities = new JsonArray();
        void Emit(string id, JsonObject comps)
        {
            if (removedSet.Count > 0) ClearRemovedEntityRefs(compById, comps, removedSet);
            foreach (var (cid, _) in comps) outVersions[cid] = compById[cid].Version;
            outEntities.Add((JsonNode?)new JsonObject { ["id"] = id, ["components"] = comps });
        }
        for (var i = 0; i < baseIds.Count; i++)
        {
            if (!removedSet.Contains(baseIds[i])) Emit(baseIds[i], baseComps[i]);
        }
        foreach (var (added, _) in localAdded) Emit(added.Id, addedComps[added.Id]);

        var outCompVers = new JsonObject();
        foreach (var (k, v) in outVersions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            outCompVers[k] = v;

        doc["components"] = outCompVers;
        doc["entities"] = outEntities;
        return doc;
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

    internal static FrozenDictionary<string, ComponentDefinition> BuildComponentMap(IRegistry registry) =>
        RegistryMaps.Of(registry).Components;

    /// <summary>Spawns <paramref name="entity"/>'s Scene again with its Scene Overrides when it is a Scene Instance; a Scene that cannot spawn throws <see cref="SceneError"/>.</summary>
    internal static void RespawnInstance(World world, Entity entity)
    {
        if (world.Get(entity, SceneComponents.SceneInstance) is null) return;
        SceneCodec.TryRespawnSceneInstance(world, entity);
    }

    internal static (Dictionary<string, int> IndexById, string?[] AnchorParents) ComputeAddedEntityAnchors(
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

    internal static string StripOwnerChainPrefixes(string id, IReadOnlyList<string> ownerLocalIds)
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

    /// <summary>
    /// <paramref name="added"/> as the overrides of the Scene Instance it lands in hold it, that instance being the last of
    /// <paramref name="owners"/>: its id and its parent are the ones inside that instance.
    /// </summary>
    private static SceneAddedEntity InOwner(SceneAddedEntity added, IReadOnlyDictionary<string, int> addedIndexById, IReadOnlyList<string> owners)
    {
        var owner = owners[^1];
        var ownerLocalIds = ScenePathMap.LocalIds(owners);
        var parent = added.Parent;
        if (parent is not null && addedIndexById.ContainsKey(parent))
            parent = StripOwnerChainPrefixes(parent, ownerLocalIds);
        else if (string.Equals(parent, owner, StringComparison.Ordinal))
            parent = null;
        else if (parent is not null && parent.StartsWith(owner + "/", StringComparison.Ordinal))
            parent = parent[(owner.Length + 1)..];
        return new SceneAddedEntity(StripOwnerChainPrefixes(added.Id, ownerLocalIds), parent, added.Components);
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
    internal static void RecordMemberEdit(
        World world,
        SceneMemberRecord member,
        Entity entity,
        IReadOnlyList<ComponentDefinition> touchedComponents,
        string errorPath)
    {
        if (touchedComponents.Count == 0) return;

        var rootOwner = member.RootOwner;
        var relPath = member.RelativePath;
        var paths = ScenePathMap.Of(world, rootOwner);
        var baseEntity = Resolving(() => paths.Find(relPath));
        var currentRootOv = world.GetObject<SceneOverrideSet>(rootOwner, SceneComponents.SceneOverrides) ?? SceneOverrideSet.Empty;
        var assets = AssetStore.Of(world);
        var compById = BuildComponentMap(world.Registry);

        var hasArch = world.TryLocate(entity, out var entityArch, out _, out _);
        bool HasNow(ComponentDefinition c) => hasArch && entityArch!.Has(c);
        ComponentDefinition[] touched = [.. touchedComponents.Where(static c => !IsForbiddenComponent(c))];

        // The World keeps what a removed Component required, so below, a Component that was only there because of that one is
        // recorded on its own.
        HashSet<string> Implied(IEnumerable<string> listed) => SceneEntityOverride.Implied(compById, listed);

        if (baseEntity is { InBase: false })
        {
            var nextAdded = new List<SceneAddedEntity>(currentRootOv.AddedEntities.Count);
            var versions = new Dictionary<string, int>(currentRootOv.Versions, StringComparer.Ordinal);
            for (var i = 0; i < currentRootOv.AddedEntities.Count; i++)
            {
                var added = currentRootOv.AddedEntities[i];
                if (i != baseEntity.AddedIndex)
                {
                    nextAdded.Add(added);
                    continue;
                }
                var comps = (JsonObject)added.Components.DeepClone();
                string[] given = [.. comps.Select(static kv => kv.Key)];
                var gone = touched.Where(c => !HasNow(c)).Select(static c => c.Id);
                foreach (var id in Implied(given).Except(Implied(given.Except(gone)))) comps[id] = new JsonObject();
                foreach (var c in touched)
                {
                    if (!HasNow(c))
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
            ApplyUpdatedOverrideSetToRoot(world, paths, rootOwner, [member], updated);
            return;
        }

        var nextVersions = new Dictionary<string, int>(currentRootOv.Versions, StringComparer.Ordinal);
        var nextEntities = new Dictionary<string, SceneEntityOverride>(currentRootOv.Entities, StringComparer.Ordinal);
        var existingEntOv = nextEntities.GetValueOrDefault(relPath) ?? SceneEntityOverride.Empty;
        var setMap = new Dictionary<string, JsonNode?>(existingEntOv.Set, StringComparer.Ordinal);
        var addMap = new Dictionary<string, JsonNode?>(existingEntOv.Add, StringComparer.Ordinal);
        var remSet = new SortedSet<string>(existingEntOv.Remove, StringComparer.Ordinal);

        List<string> listed = baseEntity is null ? [] : [.. baseEntity.Components.Select(static kv => kv.Key)];
        var implied = Implied(listed);
        foreach (var c in touched)
        {
            remSet.Remove(c.Id);
            if (HasNow(c)) continue;
            setMap.Remove(c.Id);
            addMap.Remove(c.Id);
            if (listed.Contains(c.Id) || implied.Contains(c.Id)) remSet.Add(c.Id);
        }

        var stillImplied = Implied(listed.Except(remSet));
        foreach (var id in implied.Except(remSet))
        {
            if (stillImplied.Contains(id))
            {
                if (addMap.Remove(id, out var value)) setMap[id] = value;
            }
            else if (!addMap.ContainsKey(id))
            {
                addMap[id] = setMap.Remove(id, out var patch) ? patch : new JsonObject();
                nextVersions.TryAdd(id, compById[id].Version);
            }
        }

        foreach (var c in touched.Where(HasNow))
        {
            var inBaseExplicit = listed.Contains(c.Id);
            if (inBaseExplicit || stillImplied.Contains(c.Id))
            {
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
                        nowJson = CanonicalizeComponentJson(assets, compById, c.Id, nowJson, $"{errorPath}.{c.Id}");
                    var baseNode = inBaseExplicit ? baseEntity!.Components[c.Id] : null;
                    var baseCanon = baseNode is null ? null : CanonicalCloneNonNull(baseNode);
                    if (assets is not null && baseCanon is not null)
                        baseCanon = CanonicalizeComponentJson(assets, compById, c.Id, baseCanon, $"{errorPath}.{c.Id}");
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
                    var baseRawNode = inBaseExplicit ? baseEntity!.Components[c.Id] : null;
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
            else
            {
                setMap.Remove(c.Id);
                addMap[c.Id] = EncodeComponentForSceneOverrideAdd(world, c, world.GetRaw(entity, c), member.DirectOwner, $"{errorPath}.{c.Id}");
                nextVersions[c.Id] = c.Version;
            }
        }

        var nextEntOv = new SceneEntityOverride(setMap, addMap, [.. remSet]);
        if (nextEntOv.IsEmpty) nextEntities.Remove(relPath);
        else nextEntities[relPath] = nextEntOv;

        var nextRootOv = new SceneOverrideSet(nextVersions, nextEntities, currentRootOv.RemovedEntities, currentRootOv.AddedEntities);
        ApplyUpdatedOverrideSetToRoot(world, paths, rootOwner, [member], nextRootOv);
    }

    /// <summary>Writes <paramref name="nextRootOv"/> on the root and the slice of it each nested owner of <paramref name="members"/> folds.</summary>
    private static void ApplyUpdatedOverrideSetToRoot(
        World world,
        ScenePathMap paths,
        Entity rootOwner,
        IReadOnlyList<SceneMemberRecord> members,
        SceneOverrideSet nextRootOv)
    {
        UpdateRootOverrides(world, rootOwner, nextRootOv);
        var nextPaths = paths.WithOverrides(nextRootOv);
        HashSet<Entity> synced = [];
        for (var i = 0; i < members.Count; i++)
        {
            var direct = members[i].DirectOwner;
            if (direct == rootOwner) continue;
            SyncIntermediateOwners(world, nextPaths, rootOwner, direct, nextRootOv, synced);
        }
    }

    private static void UpdateRootOverrides(World world, Entity rootOwner, SceneOverrideSet nextRootOv)
    {
        if (nextRootOv.IsEmpty) world.Remove(rootOwner, SceneComponents.SceneOverrides);
        else world.Insert(rootOwner, SceneComponents.SceneOverrides.Init(nextRootOv));
        SceneSpawn.KeepSpawn(world, rootOwner);
    }

    private static void SyncIntermediateOwners(
        World world,
        ScenePathMap paths,
        Entity rootOwner,
        Entity startOwner,
        SceneOverrideSet nextRootOv,
        HashSet<Entity> synced)
    {
        // Keep intermediate nested SceneInstance owners synced with their folded slice so independent inner reloads keep outer overrides.
        var curOwner = startOwner;
        while (curOwner != rootOwner && world.Alive(curOwner) && SceneInstanceLedger.TryGet(world, curOwner, out var ownerRec))
        {
            if (!synced.Add(curOwner)) break;
            var slice = Resolving(() => ExtractNestedSlice(world, paths, ownerRec.RelativePath, nextRootOv));
            if (slice.IsEmpty) world.Remove(curOwner, SceneComponents.SceneOverrides);
            else world.Insert(curOwner, SceneComponents.SceneOverrides.Init(slice));
            SceneSpawn.KeepSpawn(world, curOwner);
            curOwner = ownerRec.DirectOwner;
        }
    }

    /// <summary>
    /// The Scene Overrides nested owner <paramref name="ownerRelPath"/> spawns with: the ones authored on it, with the part
    /// of <paramref name="rootOv"/> inside it merged on top. <paramref name="paths"/> are the root's, with <paramref name="rootOv"/>.
    /// </summary>
    private static SceneOverrideSet ExtractNestedSlice(World world, ScenePathMap paths, string ownerRelPath, SceneOverrideSet rootOv)
    {
        var owner = paths.Find(ownerRelPath);
        var innerOv = SceneOverrideSet.Empty;
        if (owner?.Components[SceneComponents.SceneOverrides.Id] is { } innerNode)
            innerOv = SceneOverrideSet.FromJson(innerNode, $"{ownerRelPath}.{SceneComponents.SceneOverrides.Id}");

        var prefix = ownerRelPath + "/";
        var subEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        foreach (var (p, ov) in rootOv.Entities)
        {
            if (p != ownerRelPath && paths.IsAtOrUnder(p, ownerRelPath))
                subEntities[p[prefix.Length..]] = ov;
        }
        var subRemoved = new List<string>();
        foreach (var rp in rootOv.RemovedEntities)
        {
            if (rp != ownerRelPath && paths.IsAtOrUnder(rp, ownerRelPath))
                subRemoved.Add(rp[prefix.Length..]);
        }
        var subAdded = new List<SceneAddedEntity>();
        if (rootOv.AddedEntities.Count > 0)
        {
            var (indexById, anchors) = ComputeAddedEntityAnchors(rootOv.AddedEntities);
            string[] owners = [.. paths.OwnersOf(ownerRelPath), ownerRelPath];
            for (var i = 0; i < rootOv.AddedEntities.Count; i++)
            {
                // A path inside the owner starts with the owner's path, so only those anchors are resolved.
                if (anchors[i] is not { } anchor || !(anchor == ownerRelPath || anchor.StartsWith(prefix, StringComparison.Ordinal))) continue;
                if (!paths.Added(i).Owners.Contains(ownerRelPath, StringComparer.Ordinal)) continue;

                subAdded.Add(InOwner(rootOv.AddedEntities[i], indexById, owners));
            }
        }

        var innerPaths = ScenePathMap.OfScene(world, owner is null ? null : SceneRefOf(owner.Components), innerOv, ownerRelPath);
        var outerSlice = new SceneOverrideSet(rootOv.Versions, subEntities, subRemoved, subAdded);
        return Merge(world.Registry, innerOv, outerSlice, innerPaths, $"overrides.entities.{prefix}");
    }

    private static JsonObject BuildCanonicalFullBasePod(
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
            ? (JsonObject)CanonicalizeComponentJson(assets, compById, c.Id, merged, path)
            : (JsonObject)CanonicalCloneNonNull(merged);
        return canonical;
    }

    private static JsonObject EncodePodComponentFull(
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

    private static JsonNode EncodeComponentForSceneOverrideAdd(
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
                saved = CanonicalizeComponentJson(assets, BuildComponentMap(world.Registry), c.Id, saved, path);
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

    private static JsonObject ComputeMinimalFieldDiff(ComponentDefinition c, JsonObject baseFull, JsonObject currentFull)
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
    private static List<string> FindStaleTargets(World world, Entity instance, SceneOverrideSet overrides)
    {
        var stale = new SortedSet<string>(StringComparer.Ordinal);
        if (overrides.IsEmpty) return [];

        var paths = ScenePathMap.Of(world, instance).WithOverrides(overrides);
        foreach (var targetPath in overrides.Entities.Keys)
        {
            if (paths.Find(targetPath) is null) stale.Add(targetPath);
        }
        foreach (var rp in overrides.RemovedEntities)
        {
            if (paths.Find(rp) is null) stale.Add(rp);
        }
        return [.. stale];
    }

    /// <summary>
    /// Splits <paramref name="overrides"/> into the subset matching <paramref name="target"/>/<paramref name="component"/>/<paramref name="field"/>
    /// and the remainder. Without a component, the subset is every entry at <paramref name="target"/> or inside it when it is a Scene
    /// Instance, by <paramref name="paths"/> (the instance's paths with <paramref name="overrides"/>), with the added Entities that land
    /// or anchor there or hang below those.
    /// </summary>
    internal static (SceneOverrideSet Extracted, SceneOverrideSet Remaining) SplitOverrides(
        SceneOverrideSet overrides,
        string? target,
        string? component,
        string? field,
        ScenePathMap paths)
    {
        if (overrides.IsEmpty) return (SceneOverrideSet.Empty, SceneOverrideSet.Empty);
        if (target is null) return (overrides, SceneOverrideSet.Empty);

        var exEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var remEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        var exRemoved = new List<string>();
        var remRemoved = new List<string>();
        var exAdded = new List<SceneAddedEntity>();
        var remAdded = new List<SceneAddedEntity>();

        if (component is null)
        {
            foreach (var (p, ov) in overrides.Entities)
            {
                if (paths.IsAtOrUnder(p, target)) exEntities[p] = ov;
                else remEntities[p] = ov;
            }
            foreach (var rp in overrides.RemovedEntities)
            {
                if (paths.IsAtOrUnder(rp, target)) exRemoved.Add(rp);
                else remRemoved.Add(rp);
            }
            if (overrides.AddedEntities.Count > 0)
            {
                var (_, anchorParents) = ComputeAddedEntityAnchors(overrides.AddedEntities);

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
                    var matched = paths.Added(i).IsAtOrUnder(target) ||
                                  (anchorParents[i] is { } anchor && paths.IsAtOrUnder(anchor, target));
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

    /// <summary>
    /// Gives a live derived Entity the value <paramref name="target"/> lists for <paramref name="c"/>, or takes
    /// <paramref name="c"/> off when it lists none.
    /// </summary>
    private static void RestoreDerivedComponentInPlace(
        World world, Entity targetEntity, SceneMemberRecord member, ComponentDefinition c, JsonObject target, string path)
    {
        if (!target.TryGetPropertyValue(c.Id, out var targetJson))
        {
            world.Remove(targetEntity, c);
            return;
        }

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
                BuildCanonicalFullBasePod(world, AssetStore.Of(world), BuildComponentMap(world.Registry), c, targetJson, path),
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

    /// <summary>
    /// Merges <paramref name="toApply"/> into a source <c>.scene</c> document (folding into <c>overrides</c> when the source
    /// is a Scene Variant).
    /// </summary>
    private static JsonObject ApplyToSourceDocument(World world, JsonObject sourceDoc, SceneOverrideSet toApply)
    {
        if (toApply.IsEmpty) return (JsonObject)sourceDoc.DeepClone();

        var doc = (JsonObject)sourceDoc.DeepClone();
        if (doc.ContainsKey("base"))
        {
            // Source is a Scene Variant: apply entries inside the Variant's own Entities (including its own nested
            // Scene Instances and the added Entities hanging below them) directly, and fold inherited entries into `overrides`.
            var compById = BuildComponentMap(world.Registry);
            var paths = ScenePathMap.OfSource(world, sourceDoc, toApply);
            var (_, anchors) = ComputeAddedEntityAnchors(toApply.AddedEntities);
            bool IsOwn(string relPath)
            {
                var owners = paths.OwnersOf(relPath);
                var declared = paths.Find(owners.Count > 0 ? owners[0] : relPath);
                // An added Entity goes where its parent chain ends, and what is inside it follows.
                if (declared is { InBase: false })
                    declared = anchors[declared.AddedIndex] is { } anchor ? paths.Find(anchor) : null;
                return declared?.Source == ScenePathSource.Variant;
            }

            var ownEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
            var inheritedEntities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
            foreach (var (p, ov) in toApply.Entities)
            {
                if (IsOwn(p)) ownEntities[p] = ov;
                else inheritedEntities[p] = ov;
            }
            var ownRemoved = new List<string>();
            var inheritedRemoved = new List<string>();
            foreach (var rp in toApply.RemovedEntities)
            {
                if (IsOwn(rp)) ownRemoved.Add(rp);
                else inheritedRemoved.Add(rp);
            }

            var ownAdded = new List<SceneAddedEntity>();
            var inheritedAdded = new List<SceneAddedEntity>();
            for (var i = 0; i < toApply.AddedEntities.Count; i++)
            {
                if (anchors[i] is { } anchor && IsOwn(anchor)) ownAdded.Add(toApply.AddedEntities[i]);
                else inheritedAdded.Add(toApply.AddedEntities[i]);
            }

            // A removal takes everything below it along, so an own Entity below an inherited one goes with it.
            var removed = paths.Removed();
            ownRemoved.AddRange(removed.Where(id => paths.Find(id)!.Source == ScenePathSource.Variant));

            if (ownEntities.Count > 0 || ownRemoved.Count > 0 || ownAdded.Count > 0)
            {
                var ownSlice = new SceneOverrideSet(toApply.Versions, ownEntities, ownRemoved, ownAdded);
                var updatedOwn = ApplyToDocument(world, doc, ownSlice);
                doc["components"] = updatedOwn["components"]?.DeepClone();
                doc["entities"] = updatedOwn["entities"]?.DeepClone();
                TrimDefaultPodFieldsInScene(world, doc);
            }

            if (removed.Count > 0 && doc["entities"] is JsonArray finalOwnEnts)
            {
                foreach (var item in finalOwnEnts)
                {
                    if (item is JsonObject eo && eo["components"] is JsonObject comps)
                        ClearRemovedEntityRefs(compById, comps, removed);
                }
            }

            var existingVariantOv = doc.TryGetPropertyValue("overrides", out var evo) && evo is not null
                ? SceneOverrideSet.FromJson(evo, "overrides")
                : SceneOverrideSet.Empty;
            // The merge knows no hierarchy below an inherited Entity, so name what the Variant's overrides added there.
            inheritedRemoved.AddRange(existingVariantOv.AddedEntities.Select(static a => a.Id).Where(removed.Contains));
            var inheritedSlice = new SceneOverrideSet(toApply.Versions, inheritedEntities, inheritedRemoved, inheritedAdded);
            if (!inheritedSlice.IsEmpty)
            {
                var basePaths = ScenePathMap.OfScene(
                    world, JsonSchemaValidator.TryGetString(doc["base"], out var baseRef) ? baseRef : null, existingVariantOv, "base");
                var mergedVariantOv = Merge(world.Registry, existingVariantOv, inheritedSlice, basePaths);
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
