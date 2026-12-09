using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public sealed record CopiedSnippet(
    string Text,
    IReadOnlyList<string> Components,
    IReadOnlyList<string> Unresolved);

public sealed record PastedSnippet(
    IReadOnlyList<string> Components,
    IReadOnlyList<string> Unresolved,
    JsonArray Inverse);

/// <summary>Serializes and atomically pastes partial Entity Component snippets (<c>icicle.components@1</c>).</summary>
public static class ComponentSnippet
{
    public const string Format = "icicle.components@1";

    /// <summary>
    /// Copies an Entity's state Components as canonical TOML text. By default includes every saved Component
    /// except <c>icicle.SceneId</c> and <c>icicle.ChildOf</c>.
    /// </summary>
    public static CopiedSnippet Copy(World world, Entity entity, IReadOnlyList<string>? componentNames = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.Alive(entity))
            throw new IcicleError(IcicleErrorCodes.NoEntity, $"Entity {entity} is not alive.");

        var (arch, _, _) = world.LocateOrThrow(entity);
        var saved = WorldHasher.GetCoverage(world.Registry).Components
            .Where(static c => !ReferenceEquals(c, CoreComponents.SceneId))
            .ToList();
        var savedById = saved.ToDictionary(static c => c.Id, StringComparer.Ordinal);
        var allById = world.Registry.GetEntries(ComponentDefinition.Kind)
            .ToDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);

        List<ComponentDefinition> chosen;
        if (componentNames is null)
        {
            chosen = saved.Where(c => !ReferenceEquals(c, CoreComponents.ChildOf) && arch.Has(c)).ToList();
        }
        else
        {
            var unique = new Dictionary<string, ComponentDefinition>(StringComparer.Ordinal);
            for (var i = 0; i < componentNames.Count; i++)
            {
                var id = componentNames[i];
                var path = $"components[{i}]";
                if (!allById.ContainsKey(id))
                    throw IcicleError.UnknownName("Component", id, allById.Keys, path);
                if (!savedById.TryGetValue(id, out var c))
                    throw IcicleError.InvalidParams(path, "is not state a Scene saves");
                if (!arch.Has(c))
                    throw IcicleError.InvalidParams(path, $"is not on Entity {entity}");
                unique[id] = c;
            }
            chosen = unique.Values.OrderBy(static c => c.Id, StringComparer.Ordinal).ToList();
        }

        var unresolved = new List<string>();
        JsonNode? IdOf(Entity target, string at)
        {
            if (!world.Alive(target)) return null;
            if (world.TryLocate(target, out var tArch, out _, out _) && tArch.Has(CoreComponents.SceneId))
                return JsonValue.Create(world.GetObject<string>(target, CoreComponents.SceneId));
            unresolved.Add(at);
            return null;
        }

        try
        {
            var inline = ValueCodec.InlineKindIds(world.Registry);
            var versions = new JsonObject();
            var values = new JsonObject();
            var compSchemas = new JsonObject();
            foreach (var c in chosen)
            {
                versions[c.Id] = c.Version;
                values[c.Id] = ValueCodec.EncodeSceneComponent(world, c, world.GetRaw(entity, c), $"components.{c.Id}", IdOf);
                compSchemas[c.Id] = ValueCodec.SceneValueSchema(c.Schema, c.IsObject, inline);
            }
            var doc = new JsonObject
            {
                ["format"] = Format,
                ["versions"] = versions,
                ["components"] = values,
            };
            var schema = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["format"] = new JsonObject(),
                    ["versions"] = new JsonObject(),
                    ["components"] = new JsonObject { ["properties"] = compSchemas },
                },
            };
            var text = TomlEmitter.Emit(doc, schema);
            return new CopiedSnippet(text, chosen.Select(static c => c.Id).ToArray(), unresolved);
        }
        catch (SceneError ex)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"The Components cannot be copied: {ex.Message}.", path: ex.Path);
        }
        catch (TomlValueError ex)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"The Components cannot be copied: {ex.Message}.", path: ex.Path);
        }
    }

    /// <summary>
    /// Validates, migrates, and atomically pastes a Component Snippet onto all <paramref name="targets"/>.
    /// Each pasted Component replaces the whole value (omitted fields reset to default).
    /// </summary>
    public static PastedSnippet Paste(
        World world,
        IReadOnlyList<Entity> targets,
        string text,
        IReadOnlyList<string>? componentNames = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
            throw IcicleError.InvalidParams("entities", "must name at least one Entity");
        for (var i = 0; i < targets.Count; i++)
        {
            if (!world.Alive(targets[i]))
                throw new IcicleError(IcicleErrorCodes.NoEntity, $"Entity {targets[i]} is not alive.", path: $"entities[{i}]");
        }

        JsonObject doc;
        try { doc = TomlParser.Parse(text); }
        catch (Exception ex) { throw IcicleError.InvalidParams("text", $"is not a Component Snippet: {ex.Message}"); }

        if (!JsonSchemaValidator.TryGetString(doc["format"], out var fmt) || fmt != Format)
            throw IcicleError.InvalidParams("text.format", $"must be \"{Format}\"");

        var saved = WorldHasher.GetCoverage(world.Registry).Components
            .Where(static c => !ReferenceEquals(c, CoreComponents.SceneId))
            .ToArray();
        var allIds = world.Registry.GetEntries(ComponentDefinition.Kind).Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);

        var unresolved = new List<string>();
        try
        {
            var found = ValueCodec.ValidateComponentVersions(doc["versions"], "text.versions", saved);
            var givenNode = doc["components"];
            var given = givenNode is null
                ? new JsonObject()
                : (givenNode as JsonObject ?? throw new SceneError("text.components", "must be a table"));
            foreach (var (cid, _) in given)
            {
                if (!found.ContainsKey(cid))
                    throw new SceneError($"text.components.{cid}", "is not in the versions table");
            }

            string[] ids;
            if (componentNames is null)
            {
                ids = given.Select(static kv => kv.Key).OrderBy(static k => k, StringComparer.Ordinal).ToArray();
            }
            else
            {
                for (var i = 0; i < componentNames.Count; i++)
                {
                    var id = componentNames[i];
                    if (!allIds.Contains(id))
                        throw IcicleError.UnknownName("Component", id, allIds, $"components[{i}]");
                    if (!given.ContainsKey(id))
                        throw IcicleError.InvalidParams($"components[{i}]", "is not in the Component Snippet");
                }
                ids = componentNames.Distinct(StringComparer.Ordinal).OrderBy(static k => k, StringComparer.Ordinal).ToArray();
            }

            var prepared = new List<(ComponentDefinition Comp, object?[] PerTarget)>(ids.Length);
            Entity? childOfParent = null;
            var hasChildOf = false;

            foreach (var cid in ids)
            {
                var (c, ver) = found[cid];
                var path = $"text.components.{cid}";
                var migrated = ValueCodec.Migrate(ver, c.Version, c.Migrations, given[cid]);
                if (c.IsObject)
                {
                    var arr = new object?[targets.Count];
                    for (var t = 0; t < targets.Count; t++) arr[t] = c.Serializer!.Load(migrated);
                    prepared.Add((c, arr));
                }
                else
                {
                    var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
                    var decoded = ValueCodec.DecodeFields(
                        c.Schema,
                        migrated,
                        path,
                        (raw, at) =>
                        {
                            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var empty) && empty.Length == 0))
                                return Entity.None;
                            if (!JsonSchemaValidator.TryGetString(raw, out var sid))
                                throw new SceneError(at, "must be a Scene Id");
                            var resolved = world.FindBySceneId(sid);
                            if (!resolved.HasValue || !world.Alive(resolved.Value))
                            {
                                unresolved.Add(at["text.".Length..]);
                                return Entity.None;
                            }
                            return resolved.Value;
                        },
                        (aNode, at, kind) =>
                        {
                            ValueCodec.ValidateAssetLeaf(world, aNode, at, kind, allowInline: true);
                            return aNode ?? (object)DBNull.Value;
                        },
                        lazyCanonical);
                    if (ReferenceEquals(c, CoreComponents.ChildOf))
                    {
                        hasChildOf = true;
                        childOfParent = decoded.TryGetValue("parent", out var pr) && pr is Entity pe ? pe : Entity.None;
                    }
                    prepared.Add((c, [decoded]));
                }
            }

            // Protect SceneInstance subtrees and cycles before writing.
            if (hasChildOf)
            {
                for (var t = 0; t < targets.Count; t++)
                {
                    var target = targets[t];
                    if (ValueCodec.IsInsideSceneInstance(world, target))
                        throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot reparent Entity {target} inside a Scene Instance subtree.", path: $"entities[{t}]");
                    if (childOfParent.HasValue && !childOfParent.Value.IsNone)
                    {
                        if (ValueCodec.IsSceneInstance(world, childOfParent.Value) || ValueCodec.IsInsideSceneInstance(world, childOfParent.Value))
                            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot parent Entity {target} under a Scene Instance.", path: $"entities[{t}]");
                        var cur = (Entity?)childOfParent.Value;
                        while (cur.HasValue && world.Alive(cur.Value))
                        {
                            if (cur.Value == target)
                                throw new SceneError("text.components.icicle.ChildOf.parent", "forms a cycle");
                            cur = ValueCodec.TryGetParent(world, cur.Value);
                        }
                    }
                }
            }

            // Validate derived SceneInstance targets before writing.
            var derivedMembers = new SceneMemberRecord?[targets.Count];
            for (var t = 0; t < targets.Count; t++)
            {
                var target = targets[t];
                if (!ValueCodec.IsInsideSceneInstance(world, target)) continue;
                if (!SceneInstanceLedger.TryGet(world, target, out var member))
                {
                    throw IcicleError.InvalidParams(
                        $"entities[{t}]",
                        $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
                }
                if (!SceneOverrides.HasSceneInstanceOwnerChain(world, member))
                {
                    throw new IcicleError(
                        IcicleErrorCodes.Forbidden,
                        $"Cannot paste Components onto Entity {target} inside a Sub-Scene subtree.",
                        path: $"entities[{t}]");
                }
                if (!SceneOverrides.IsValidRelativePath(member.RelativePath))
                {
                    throw IcicleError.InvalidParams(
                        $"entities[{t}]",
                        $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
                }
                foreach (var (c, _) in prepared)
                {
                    if (SceneOverrides.IsForbiddenComponent(c))
                        throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot paste \"{c.Id}\" onto Entity {target} inside a Scene Instance subtree.", path: $"entities[{t}]");
                }
                derivedMembers[t] = member;
            }

            var toRoot = hasChildOf && (!childOfParent.HasValue || childOfParent.Value.IsNone);

            // Commit asset handles and write full component values (clearing omitted fields to defaults).
            for (var i = 0; i < prepared.Count; i++)
            {
                var (c, vals) = prepared[i];
                if (c.IsObject || (ReferenceEquals(c, CoreComponents.ChildOf) && toRoot)) continue;
                var decoded = (Dictionary<string, object?>)vals[0]!;
                var full = BuildFullRecordWithDefaults(world, c.Schema, decoded, $"text.components.{c.Id}");
                vals[0] = full;
            }

            // Pre-validate derived override serializability (relative EntityRefs & inlineable assets) before mutating any target.
            for (var t = 0; t < targets.Count; t++)
            {
                if (derivedMembers[t] is not { } member) continue;
                foreach (var (c, vals) in prepared)
                {
                    if (ReferenceEquals(c, CoreComponents.ChildOf) && toRoot) continue;
                    if (SceneOverrides.IsForbiddenComponent(c) || c.IsTag) continue;
                    _ = SceneOverrides.EncodeComponentForSceneOverrideAdd(
                        world,
                        c,
                        c.IsObject ? vals[t] : vals[0],
                        member.DirectOwner,
                        $"entities[{t}].{c.Id}");
                }
            }

            // WorldOps that restore every target's prior values, in the same shape world.apply returns.
            var inverse = new JsonArray();
            foreach (var target in targets)
            {
                var (arch, _, _) = world.LocateOrThrow(target);
                var present = new JsonObject();
                var absent = new List<string>();
                foreach (var (c, _) in prepared)
                {
                    if (!arch.Has(c)) absent.Add(c.Id);
                    else if (ValueCodec.IsRestorable(c))
                        present[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(target, c), static e => ValueCodec.EncodeEntityId(e));
                }
                if (absent.Count > 0)
                    inverse.Add((JsonNode?)new JsonObject { ["op"] = "remove", ["entity"] = ValueCodec.EncodeEntityId(target), ["components"] = JsonUtil.StringArray(absent) });
                if (present.Count > 0)
                    inverse.Add((JsonNode?)new JsonObject { ["op"] = "insert", ["entity"] = ValueCodec.EncodeEntityId(target), ["components"] = present, ["restore"] = true });
            }

            var pastedComps = prepared.Select(static x => x.Comp).ToArray();
            for (var t = 0; t < targets.Count; t++)
            {
                var target = targets[t];
                foreach (var (c, vals) in prepared)
                {
                    if (ReferenceEquals(c, CoreComponents.ChildOf) && toRoot) continue;
                    world.Insert(target, c, c.IsObject ? vals[t] : vals[0]);
                }
                if (toRoot) world.Remove(target, CoreComponents.ChildOf);
                if (derivedMembers[t] is { } member)
                {
                    SceneOverrides.RecordDerivedComponentOverrides(world, member, target, pastedComps, $"entities[{t}]");
                }
            }

            return new PastedSnippet(ids, unresolved, inverse);
        }
        catch (SceneError ex)
        {
            throw ex.ToInvalidParams();
        }
    }

    internal static Dictionary<string, object?> BuildFullRecordWithDefaults(
        World world,
        ComponentSchema schema,
        Dictionary<string, object?> decoded,
        string path)
    {
        var full = new Dictionary<string, object?>(schema.Fields.Count, StringComparer.Ordinal);
        var zero = new uint[Math.Max(1, schema.StrideWords)];
        schema.ClearRecord(zero);
        foreach (var sf in schema.Fields)
        {
            if (decoded.TryGetValue(sf.Name, out var raw) && raw is not null)
            {
                full[sf.Name] = FieldSchema.MapLeaves(sf.Field, raw, (lf, leaf) =>
                {
                    if (lf.AssetKind is { } ak)
                    {
                        var node = ReferenceEquals(leaf, DBNull.Value) ? null : leaf as JsonNode;
                        return ValueCodec.ResolveAssetLeaf(world, node, $"{path}.{sf.Name}", ak, allowInline: true);
                    }
                    return leaf;
                });
            }
            else
            {
                full[sf.Name] = sf.Field.Read(zero, sf.WordOffset);
            }
        }
        return full;
    }
}
