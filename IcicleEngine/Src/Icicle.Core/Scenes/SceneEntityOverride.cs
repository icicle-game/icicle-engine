using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// What Scene Overrides do to the Components of the one Entity at a relative <c>Scene Id</c> path: <see cref="ApplyTo"/>
/// is the rule, and <see cref="Then"/> folds two entries into one that does the same as both in turn.
/// </summary>
/// <remarks>
/// <c>set</c> patches the fields of a Component the Entity has, listed or required by another, and replaces an Object
/// Component whole. <c>add</c> starts from the defaults, whether or not the Entity has the Component. <c>remove</c> ignores a
/// Component that is not there and refuses one that a remaining Component requires.
/// </remarks>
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
                var value = SceneOverrides.CanonicalCloneNonNull(v);
                // Overrides fold into the nested instance's own, so an empty set of them says nothing.
                if (k == SceneComponents.SceneOverrides.Id && value is JsonObject { Count: 0 }) continue;
                setMap[k] = value;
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

    /// <summary>This entry with its values at the current version of each Component, from <paramref name="versions"/>.</summary>
    internal SceneEntityOverride Migrated(
        IReadOnlyDictionary<string, ComponentDefinition> compById, IReadOnlyDictionary<string, int> versions)
    {
        Dictionary<string, JsonNode?> Current(IReadOnlyDictionary<string, JsonNode?> values) => values.ToDictionary(
            static kv => kv.Key,
            kv => compById.TryGetValue(kv.Key, out var c)
                ? ValueCodec.Migrate(versions.GetValueOrDefault(c.Id, c.Version), c.Version, c.Migrations, kv.Value)
                : kv.Value,
            StringComparer.Ordinal);
        return new SceneEntityOverride(Current(Set), Current(Add), Remove);
    }

    /// <summary>
    /// Applies this migrated entry to <paramref name="components"/>, the Components an Entity lists. A Component it writes
    /// gets every field, or with a null <paramref name="world"/> only those that were given a value.
    /// </summary>
    /// <exception cref="SceneError">The Entity cannot take the entry; <paramref name="path"/> names the entry.</exception>
    internal void ApplyTo(
        JsonObject components, IReadOnlyDictionary<string, ComponentDefinition> compById, World? world, string path)
    {
        var kept = components.Select(static kv => kv.Key).Where(id => !Remove.Contains(id, StringComparer.Ordinal)).Union(Add.Keys).ToList();
        foreach (var id in Remove)
        {
            if (kept.Find(k => Requires(compById, k, id)) is { } requiring)
                throw new SceneError($"{path}.remove", $"cannot remove \"{id}\" because \"{requiring}\" requires it");
            components.Remove(id);
        }

        JsonNode? Full(ComponentDefinition c, JsonNode? value) => world is null || c.IsObject || c.IsTag
            ? value?.DeepClone()
            : SceneOverrides.MergePatchWithIndexedArrays(SceneOverrides.EncodeDefaultComponent(world, c), value ?? new JsonObject());

        foreach (var (id, patch) in Set)
        {
            if (!components.TryGetPropertyValue(id, out var value) && !kept.Exists(k => Requires(compById, k, id)))
                throw NotThere(id, path);
            var c = compById[id];
            components[id] = Patched(c, Full(c, value), patch);
        }
        foreach (var (id, value) in Add) components[id] = Full(compById[id], value);
    }

    /// <summary>
    /// One entry that does what this one and then <paramref name="outer"/> do, both migrated. <paramref name="listed"/> tells
    /// whether the Entity they are for lists a Component itself, rather than having it because another one requires it.
    /// </summary>
    /// <exception cref="SceneError">No Entity can take <paramref name="outer"/> after this one; <paramref name="path"/> names it.</exception>
    internal SceneEntityOverride Then(
        SceneEntityOverride outer, IReadOnlyDictionary<string, ComponentDefinition> compById, Func<string, bool> listed, string path)
    {
        var set = new Dictionary<string, JsonNode?>(Set, StringComparer.Ordinal);
        var add = new Dictionary<string, JsonNode?>(Add, StringComparer.Ordinal);
        var remove = new HashSet<string>(Remove, StringComparer.Ordinal);

        // A Component this entry set, and that is only there because one the outer entry removes requires it, stays on its own.
        foreach (var id in Set.Keys)
        {
            if (outer.Remove.Any(r => Requires(compById, r, id)) && !listed(id) && set.Remove(id, out var value)) add[id] = value;
        }
        // A Component this entry removed comes back with its defaults when one the outer entry adds requires it.
        foreach (var id in Remove)
        {
            if (outer.Add.Keys.Any(a => Requires(compById, a, id)) && remove.Remove(id)) add[id] = new JsonObject();
        }
        foreach (var id in outer.Remove)
        {
            set.Remove(id);
            add.Remove(id);
            remove.Add(id);
        }
        foreach (var (id, value) in outer.Add)
        {
            set.Remove(id);
            remove.Remove(id);
            add[id] = value;
        }
        foreach (var (id, patch) in outer.Set)
        {
            if (remove.Contains(id)) throw NotThere(id, path);
            var target = add.ContainsKey(id) ? add : set;
            target[id] = target.TryGetValue(id, out var value) ? Patched(compById[id], value?.DeepClone(), patch) : patch;
        }
        return new SceneEntityOverride(set, add, [.. remove]);
    }

    /// <summary>The Components an Entity has without listing them, because one of those it lists requires them. Components no entry may name are left out.</summary>
    internal static HashSet<string> Implied(IReadOnlyDictionary<string, ComponentDefinition> compById, IEnumerable<string> listed)
    {
        var ids = listed.ToHashSet(StringComparer.Ordinal);
        return ids.Where(compById.ContainsKey).SelectMany(id => ValueCodec.RequiredBy(compById[id]))
            .Where(static c => !SceneOverrides.IsForbiddenComponent(c)).Select(static c => c.Id)
            .Where(id => !ids.Contains(id)).ToHashSet(StringComparer.Ordinal);
    }

    private static bool Requires(IReadOnlyDictionary<string, ComponentDefinition> compById, string id, string required) =>
        compById.TryGetValue(id, out var c) && ValueCodec.RequiredBy(c).Any(r => string.Equals(r.Id, required, StringComparison.Ordinal));

    private static JsonNode? Patched(ComponentDefinition c, JsonNode? value, JsonNode? patch) =>
        c.IsTag ? new JsonObject() : c.IsObject ? patch?.DeepClone() : SceneOverrides.MergePatchWithIndexedArrays(value, patch);

    private static SceneError NotThere(string id, string path) => new($"{path}.set.{id}", $"target does not have Component \"{id}\"");
}
