using System.Globalization;
using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

/// <summary>Composes inverse batches without treating literal text or preconditions as spawn references.</summary>
public static class WorldOpBatch
{
    internal static JsonObject RestorePosition(World world, Entity entity, JsonNode? target = null) => new()
    {
        ["op"] = "reparent",
        ["entity"] = target ?? ValueCodec.EncodeEntityId(entity),
        ["parent"] = ValueCodec.TryGetParent(world, entity) is { } parent ? ValueCodec.EncodeEntityId(parent) : null,
        ["before"] = world.NextSibling(entity) is { } next ? ValueCodec.EncodeEntityId(next) : null,
        ["restore"] = true,
    };

    // An editor composing batches has no access to the World or its schemas.
    private static JsonArray EntityFields(ComponentSchema schema) =>
        JsonUtil.StringArray(schema.Fields.Where(static f => ValueCodec.RefersToEntities(f.Field)).Select(static f => f.Name));

    private static void RecordEntityFields(ref JsonObject? fields, ComponentDefinition component)
    {
        if (!component.Schema.HasEntityLeaves || ReferenceEquals(component, CoreComponents.ChildOf)) return;
        (fields ??= new JsonObject())[component.Id] = EntityFields(component.Schema);
    }

    internal static JsonObject RestoreResource(ResourceDefinition resource, JsonNode? value)
    {
        var op = new JsonObject
        {
            ["op"] = "set_resource", ["resource"] = resource.Id, ["value"] = value?.DeepClone(), ["restore"] = true,
        };
        if (resource.Schema.HasEntityLeaves) op["entityFields"] = EntityFields(resource.Schema);
        return op;
    }

    internal static List<JsonObject> RestoreComponents(
        World world, Entity entity, IEnumerable<ComponentDefinition> components)
    {
        var (arch, _, _) = world.LocateOrThrow(entity);
        var inverse = new List<JsonObject>();
        var present = new JsonObject();
        JsonObject? fields = null;
        var absent = new List<string>();
        HashSet<ComponentDefinition>? seen = null;

        void RecordAddition(ComponentDefinition c)
        {
            if (arch.Has(c) || !(seen ??= []).Add(c)) return;
            foreach (var required in c.Requires) RecordAddition(required);
            absent.Add(c.Id);
        }

        foreach (var c in components)
        {
            if (ReferenceEquals(c, CoreComponents.ChildOf))
                inverse.Add(RestorePosition(world, entity));
            else if (!arch.Has(c))
                RecordAddition(c);
            else if (ValueCodec.IsRestorable(c))
            {
                present[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(entity, c), ValueCodec.EncodeEntityId);
                RecordEntityFields(ref fields, c);
            }
        }
        // Removing a dependency first would leave it required by its dependents.
        absent.Reverse();
        if (absent.Count > 0)
            inverse.Add(new JsonObject
            {
                ["op"] = "remove", ["entity"] = ValueCodec.EncodeEntityId(entity),
                ["components"] = JsonUtil.StringArray(absent), ["restore"] = true,
            });
        if (present.Count > 0)
        {
            var insert = new JsonObject
            {
                ["op"] = "insert", ["entity"] = ValueCodec.EncodeEntityId(entity),
                ["components"] = present, ["restore"] = true,
            };
            if (fields is not null) insert["entityFields"] = fields;
            inverse.Add(insert);
        }
        return inverse;
    }

    internal static List<JsonObject> SpawnSubtree(World world, List<Entity> subtree, bool restore)
    {
        var indexOf = new Dictionary<Entity, int>(subtree.Count);
        for (var i = 0; i < subtree.Count; i++) indexOf[subtree[i]] = i;

        var spawns = new List<JsonObject>(subtree.Count);
        var inserts = new List<JsonObject>();

        for (var i = 0; i < subtree.Count; i++)
        {
            var e = subtree[i];
            var (arch, _, _) = world.LocateOrThrow(e);
            var comps = new JsonObject();
            var ahead = new JsonObject();
            JsonObject? spawnRefs = null;
            JsonObject? insertRefs = null;
            string? sceneId = null;

            foreach (var c in arch.Components.OrderBy(static c => c.Id, StringComparer.Ordinal))
            {
                if (!ValueCodec.IsRestorable(c)) continue;
                if (ReferenceEquals(c, CoreComponents.SceneId))
                {
                    if (restore) sceneId = world.GetObject<string>(e, CoreComponents.SceneId);
                    continue;
                }
                var later = false;
                var json = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), target =>
                {
                    if (indexOf.TryGetValue(target, out var j))
                    {
                        if (j >= i) later = true;
                        return JsonValue.Create($"~{j}");
                    }
                    if (restore && !target.IsNone && !ReferenceEquals(c, CoreComponents.ChildOf)) later = true;
                    return ValueCodec.EncodeEntityId(target);
                });
                (later ? ahead : comps)[c.Id] = json;
                if (later) RecordEntityFields(ref insertRefs, c);
                else RecordEntityFields(ref spawnRefs, c);
            }

            var spawnOp = new JsonObject
            {
                ["op"] = "spawn",
                ["components"] = comps,
            };
            if (sceneId is not null) spawnOp["sceneId"] = sceneId;
            if (restore) spawnOp["restores"] = ValueCodec.EncodeEntityId(e);
            if (spawnRefs is not null) spawnOp["entityFields"] = spawnRefs;
            spawns.Add(spawnOp);

            if (ahead.Count > 0)
            {
                var insert = new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = $"~{i}",
                    ["components"] = ahead,
                    ["restore"] = true,
                };
                if (insertRefs is not null) insert["entityFields"] = insertRefs;
                inserts.Add(insert);
            }
        }
        spawns.AddRange(inserts);
        var root = subtree[0];
        if (world.NextSibling(root) is not null)
            spawns.Add(RestorePosition(world, root, "~0"));
        if (restore) RestoreIncoming(world, indexOf, spawns);
        return spawns;
    }

    private static void RestoreIncoming(World world, Dictionary<Entity, int> subtree, List<JsonObject> ops)
    {
        // Check the raw handles first. Only materialize fields referring to the removed subtree.
        (JsonObject Patch, JsonObject Expect)? Capture(ComponentSchema schema, ReadOnlySpan<uint> words)
        {
            foreach (var leaf in schema.HandleLeaves)
            {
                if (!leaf.IsEntity || !subtree.ContainsKey(leaf.ReadEntity(words))) continue;
                var patch = new JsonObject();
                var expect = new JsonObject();
                foreach (var field in schema.Fields)
                {
                    if (!ValueCodec.RefersToEntities(field.Field)) continue;
                    var value = field.Field.Read(words, field.WordOffset);
                    var changed = false;
                    var replacement = ValueCodec.EncodeField(world, field.Field, value, (target, _) =>
                    {
                        if (!subtree.TryGetValue(target, out var index)) return ValueCodec.EncodeEntityId(target);
                        changed = true;
                        return JsonValue.Create($"~{index}");
                    });
                    if (!changed) continue;
                    patch[field.Name] = replacement;
                    expect[field.Name] = ValueCodec.EncodeField(world, field.Field, value, static (e, _) => ValueCodec.EncodeEntityId(e));
                }
                return (patch, expect);
            }
            return null;
        }

        foreach (var arch in world.Archetypes)
        foreach (var c in arch.Components)
        {
            if (!c.Schema.HasEntityLeaves || !ValueCodec.IsRestorable(c) || ReferenceEquals(c, CoreComponents.ChildOf)) continue;
            if (!arch.TryGetSlot(c, out var slot)) continue;
            foreach (var chunk in arch.Chunks)
            {
                var col = chunk.GetColumn(slot);
                for (var row = 0; row < chunk.Length; row++)
                {
                    var e = chunk.Entities[row];
                    if (subtree.ContainsKey(e)) continue;
                    if (Capture(c.Schema, col.Words.Slice(row * col.StrideWords, col.StrideWords)) is not { } captured) continue;
                    ops.Add(new JsonObject
                    {
                        ["op"] = "mutate", ["entity"] = ValueCodec.EncodeEntityId(e), ["restore"] = true,
                        ["components"] = new JsonObject { [c.Id] = captured.Patch },
                        ["entityFields"] = new JsonObject { [c.Id] = EntityFields(c.Schema) },
                        ["expect"] = new JsonObject { [c.Id] = captured.Expect },
                    });
                }
            }
        }
        foreach (var entry in world.Registry.GetEntries(ResourceDefinition.Kind))
        {
            var resource = entry.Value;
            if (!entry.Enabled || !resource.Schema.HasEntityLeaves) continue;
            if (Capture(resource.Schema, world.GetResourceWords(resource)) is not { } captured) continue;
            var op = RestoreResource(resource, captured.Patch);
            op["expect"] = captured.Expect;
            ops.Add(op);
        }
    }

    internal static bool MatchesExpected(World world, ComponentSchema schema, JsonNode? expected, JsonNode? actual, bool reattach)
    {
        if (RunScriptCodec.Match(expected, actual).Count == 0) return true;
        if (!reattach || !schema.HasEntityLeaves || expected is not JsonObject exp || actual is not JsonObject current)
            return false;

        // During a multi-Entity restore, another reference in the same field may still be dead.
        JsonNode? LiveValue(JsonNode? node)
        {
            if (node is JsonArray array) return new JsonArray([.. array.Select(LiveValue)]);
            return ValueCodec.TryDecodeEntityId(node, out var e) && !world.Alive(e) ? null : node?.DeepClone();
        }

        foreach (var (name, required) in exp)
        {
            if (!current.TryGetPropertyValue(name, out var value)) return false;
            if (RunScriptCodec.Match(required, value).Count == 0) continue;
            if (!schema.Fields.Any(f => f.Name == name && ValueCodec.RefersToEntities(f.Field)) ||
                !JsonSchemaValidator.NodesEqual(LiveValue(required), LiveValue(value))) return false;
        }
        return true;
    }

    /// <summary>Combines inverse batches in replay order, preserving references to recreated Entities.</summary>
    public static List<JsonObject> Combine(IEnumerable<IReadOnlyList<JsonObject>> batches)
    {
        var result = new List<JsonObject>();
        Dictionary<Entity, int>? recreated = null;
        foreach (var batch in batches)
        {
            var offset = result.Count;
            foreach (var op in batch)
            {
                var copy = (JsonObject)op.DeepClone();
                if (offset > 0) Rebase(copy, offset, recreated);
                if (ValueCodec.TryDecodeEntityId(copy["restores"], out var original))
                    (recreated ??= [])[original] = result.Count;
                result.Add(copy);
            }
        }
        return result;
    }

    private static void Rebase(JsonObject copy, int offset, Dictionary<Entity, int>? recreated)
    {
        JsonValue? Shift(JsonNode? value)
        {
            if (value is JsonArray array)
            {
                for (var i = 0; i < array.Count; i++)
                    if (Shift(array[i]) is { } replacement) array[i] = replacement;
                return null;
            }
            if (JsonSchemaValidator.TryGetString(value, out var s) && s.StartsWith('~') &&
                int.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var iRef))
                return JsonValue.Create($"~{checked(iRef + offset).ToString(CultureInfo.InvariantCulture)}");
            if (recreated is not null && ValueCodec.TryDecodeEntityId(value, out var id) &&
                recreated.TryGetValue(id, out var index))
                return JsonValue.Create($"~{index.ToString(CultureInfo.InvariantCulture)}");
            return null;
        }

        void ShiftField(JsonObject record, string field)
        {
            if (Shift(record[field]) is { } replacement) record[field] = replacement;
        }

        ShiftField(copy, "entity");
        ShiftField(copy, "parent");
        ShiftField(copy, "before");
        if (copy["value"] is JsonObject value && copy["entityFields"] is JsonArray resourceFields)
            foreach (var field in resourceFields) ShiftField(value, field!.GetValue<string>());
        if (copy["components"] is not JsonObject components) return;
        if (components["icicle.ChildOf"] is JsonObject childOf) ShiftField(childOf, "parent");
        if (copy["entityFields"] is JsonObject fields)
        {
            foreach (var (id, names) in fields)
                if (components[id] is JsonObject record && names is JsonArray list)
                    foreach (var name in list) ShiftField(record, name!.GetValue<string>());
        }
    }
}
