using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Protocol;

/// <summary>
/// The one executor of World Op Batches. Callers decode their input into steps (spawn, write decoded Component
/// values, remove, reparent, set a Resource) and then commit or roll back. Each step checks writability, captures
/// its inverse ops, records Scene Overrides for Scene Instance members, and snapshots the Scene Instances it touches.
/// </summary>
public sealed partial class WorldOpBatch
{
    /// <summary>
    /// One World Op, told apart by <c>op</c>. The inverse ops of a batch are World Ops as well: they carry <c>restore</c>,
    /// and <c>restores</c> and <c>entityFields</c> for <see cref="Combine"/>.
    /// </summary>
    public static JsonObject OpSchema { get; } = DescribeOps();

    private static JsonObject DescribeOps()
    {
        var values = JsonSchemaValidator.OpenObjectSchema();
        var names = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema());
        var entity = ValueCodec.EntityRefSchema;
        var place = new JsonObject
        {
            ["anyOf"] = new JsonArray([.. entity["anyOf"]!.AsArray().Select(static s => s!.DeepClone()), new JsonObject { ["type"] = "null" }]),
        };
        var held = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = entity, ["components"] = values, ["entityFields"] = values },
            ["entity", "components"]);
        var subtree = new JsonObject { ["anyOf"] = new JsonArray(values.DeepClone(), JsonSchemaValidator.ArraySchema(held)) };

        JsonObject Op(string op, string[] required, params (string Name, JsonObject Schema)[] fields)
        {
            var all = new Dictionary<string, JsonObject>(StringComparer.Ordinal) { ["op"] = new() { ["const"] = op } };
            foreach (var (name, schema) in fields) all[name] = schema;
            all["restore"] = JsonSchemaValidator.BoolSchema();
            return JsonSchemaValidator.ObjectSchema(all, ["op", .. required]);
        }

        return new JsonObject
        {
            ["oneOf"] = new JsonArray(
                Op("spawn", [], ("sceneId", JsonSchemaValidator.StringSchema()), ("components", values), ("restores", entity), ("entityFields", values)),
                Op("despawn", ["entity"], ("entity", entity), ("expect", subtree)),
                Op("insert", ["entity", "components"], ("entity", entity), ("components", values), ("expect", values), ("entityFields", values)),
                Op("mutate", ["entity", "components"], ("entity", entity), ("components", values), ("expect", values), ("entityFields", values)),
                Op("remove", ["entity", "components"], ("entity", entity), ("components", names), ("expect", values), ("entityFields", values)),
                Op("reparent", ["entity", "parent"], ("entity", entity), ("parent", place), ("before", place), ("keepWorldTransform", JsonSchemaValidator.BoolSchema()), ("expect", values)),
                Op("set_resource", ["resource", "value"], ("resource", JsonSchemaValidator.StringSchema()), ("value", new JsonObject()), ("expect", new JsonObject()), ("entityFields", names))),
        };
    }

    private readonly World _world;
    private readonly List<List<JsonObject>> _inverses = [];
    // What the despawn that undoes a spawn expects, shared by every Entity spawned below the one it despawns.
    private readonly Dictionary<Entity, JsonArray> _created = [];
    private readonly SceneOverrides.EditSnapshot _instances;
    private readonly bool _undoing;

    /// <param name="undoing">
    /// The batch undoes another one. It records no member edits, because the batch it undoes puts back the overrides of
    /// every owner it touched, and it does not roll back on failure, because that batch reports the failure.
    /// </param>
    internal WorldOpBatch(World world, bool undoing = false)
    {
        _world = world;
        _instances = new SceneOverrides.EditSnapshot(world);
        _undoing = undoing;
    }

    /// <summary>Decodes JSON World Ops, each valid by <see cref="OpSchema"/>, into steps, executes them atomically, and returns results, exact inverse ops and the cursor.</summary>
    /// <summary>Applies <paramref name="ops"/> in order, all or none, and answers what <c>world.apply</c> does.</summary>
    internal static JsonObject Apply(World world, JsonArray ops) => Apply(world, ops, undoing: false);

    private static JsonObject Apply(World world, JsonArray ops, bool undoing)
    {
        var maps = RegistryMaps.Of(world.Registry);
        var compById = maps.Components;
        var resById = maps.Resources;
        var feed = ChangeFeed.For(world);

        var batch = new WorldOpBatch(world, undoing);
        var spawnedByOp = new Dictionary<int, Entity>();
        var results = new JsonArray();

        Entity ResolveOpEntity(JsonNode? node, string path)
        {
            if (JsonSchemaValidator.TryGetString(node, out var s) && s.StartsWith('~') &&
                int.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var refIdx))
            {
                if (!spawnedByOp.TryGetValue(refIdx, out var spawned))
                    throw IcicleError.InvalidParams(path, $"\"{s}\" does not refer to an earlier spawn op");
                if (!world.Alive(spawned))
                    throw new IcicleError(IcicleErrorCodes.NoEntity, $"Entity {spawned} is not alive.", path: path);
                return spawned;
            }
            return ValueCodec.ResolveEntity(world, node, path);
        }

        object DecodeEntityField(JsonNode? raw, string at, bool restore)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var empty) && empty.Length == 0))
                return Entity.None;
            if (ValueCodec.TryDecodeEntityId(raw, out var entity) &&
                (!JsonSchemaValidator.TryGetString(raw, out var sid) ||
                 (entity.Raw > Entity.MaxSafeJsonInteger && world.FindBySceneId(sid) is null)))
                return restore && !world.Alive(entity) ? Entity.None : entity;
            try { return ResolveOpEntity(raw, at); }
            catch (IcicleError ex) when (restore && ex.Code == IcicleErrorCodes.NoEntity) { return Entity.None; }
        }

        // An expected Entity field names its Entity as any other does; one that names nobody stays as it is and matches nothing.
        JsonNode? ResolveRefs(ComponentSchema schema, JsonNode? expected)
        {
            if (!schema.HasEntityLeaves || expected is not JsonObject) return expected;
            JsonNode? Resolve(JsonNode? node)
            {
                if (node is JsonArray array) return new JsonArray([.. array.Select(Resolve)]);
                try { return JsonSchemaValidator.TryGetString(node, out var s) && s.Length > 0 ? ValueCodec.EncodeEntityId(ResolveOpEntity(node, "")) : node?.DeepClone(); }
                catch (IcicleError) { return node!.DeepClone(); }
            }
            var resolved = (JsonObject)expected.DeepClone();
            foreach (var field in schema.Fields)
            {
                if (ValueCodec.RefersToEntities(field.Field) && resolved.TryGetPropertyValue(field.Name, out var value))
                    resolved[field.Name] = Resolve(value);
            }
            return resolved;
        }

        void CheckExpect(Entity e, JsonObject expect, string path, bool restore, bool partial)
        {
            foreach (var (cid, expVal) in expect)
            {
                if (!compById.TryGetValue(cid, out var c))
                    throw IcicleError.UnknownName("Component", cid, compById.Keys, $"{path}.{cid}");
                var has = world.TryLocate(e, out var a, out _, out _) && a.Has(c);
                if (expVal is null)
                {
                    if (has) throw IcicleError.Conflict($"{path}.{cid}", "expected component to be absent");
                    continue;
                }
                if (!has) throw IcicleError.Conflict($"{path}.{cid}", "expected component to be present");
                var actual = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), ValueCodec.EncodeEntityId, e);
                if (!MatchesExpected(world, c.Schema, ResolveRefs(c.Schema, expVal), actual, restore, partial))
                    throw IcicleError.Conflict($"{path}.{cid}", "does not match expected value");
            }
        }

        // A list names every Entity a despawn takes with it and all that each holds, so nothing added since goes unnoticed.
        void CheckSubtree(Entity root, JsonArray expect, string path)
        {
            var subtree = ValueCodec.CollectOwnedSubtree(world, root).ToHashSet();
            for (var i = 0; i < expect.Count; i++)
            {
                var at = $"{path}[{i}]";
                var held = (JsonObject)expect[i]!;
                Entity e;
                try { e = ResolveOpEntity(held["entity"], $"{at}.entity"); }
                catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.NoEntity) { throw IcicleError.Conflict($"{at}.entity", "expected entity to be present"); }
                if (!subtree.Remove(e)) throw IcicleError.Conflict($"{at}.entity", $"expected Entity {e} below Entity {root}");
                var components = (JsonObject)held["components"]!;
                CheckExpect(e, components, $"{at}.components", restore: true, partial: false);
                foreach (var c in world.LocateOrThrow(e).Archetype.Components)
                    if (ValueCodec.IsRestorable(c) && !components.ContainsKey(c.Id))
                        throw IcicleError.Conflict($"{at}.components.{c.Id}", "expected component to be absent");
            }
            if (subtree.Count > 0) throw IcicleError.Conflict(path, $"did not expect Entity {subtree.First()} below Entity {root}");
        }

        object? DecodeValue(ComponentDefinition c, JsonNode? value, string path, bool restore)
        {
            var isParent = ReferenceEquals(c, CoreComponents.ChildOf);
            return DecodeComponent(world, c, value, path, (raw, at) =>
                isParent ? ResolveOpEntity(raw, at) : DecodeEntityField(raw, at, restore));
        }

        try
        {
            for (var i = 0; i < ops.Count; i++)
            {
                var opObj = (JsonObject)ops[i]!;
                var opKind = opObj["op"]!.GetValue<string>();
                var opPath = $"ops[{i}]";
                var restore = JsonSchemaValidator.TryGetBool(opObj["restore"], out var rFlag) && rFlag;

                Entity e = default;
                if (opKind is not ("spawn" or "set_resource"))
                {
                    var reattach = restore && opKind == "mutate";
                    try { e = ResolveOpEntity(opObj["entity"], $"{opPath}.entity"); }
                    catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.NoEntity && (restore || opObj["expect"] is not null))
                    {
                        if (!reattach && opObj["expect"] is not null)
                            throw IcicleError.Conflict($"{opPath}.expect", "expected entity to be present");
                        results.Add(null);
                        continue;
                    }

                    if (reattach && opObj["components"] is JsonObject components &&
                        components.Any(pair => compById.TryGetValue(pair.Key, out var c) && !world.LocateOrThrow(e).Archetype.Has(c)))
                    {
                        results.Add(null);
                        continue;
                    }
                    // A rollback replays right after the writes it takes back: nobody came between.
                    if (!undoing && opObj["expect"] is JsonObject expected) CheckExpect(e, expected, $"{opPath}.expect", restore, partial: reattach);
                    else if (!undoing && opObj["expect"] is JsonArray subtree) CheckSubtree(e, subtree, $"{opPath}.expect");
                }

                switch (opKind)
                {
                    case "spawn":
                    {
                        var sceneId = JsonSchemaValidator.TryGetString(opObj["sceneId"], out var sid) ? sid : null;
                        var values = new List<(ComponentDefinition Component, object? Value)>();
                        if (opObj["components"] is JsonObject cObj)
                        {
                            foreach (var (cid, cVal) in cObj)
                            {
                                var path = $"{opPath}.components.{cid}";
                                var c = ResolveComponent(compById, cid, path);
                                values.Add((c, DecodeValue(c, cVal, path, restore)));
                            }
                        }
                        var spawned = batch.Spawn(sceneId, values, opPath);
                        spawnedByOp[i] = spawned;
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(spawned) });
                        break;
                    }

                    case "despawn":
                        batch.Despawn(e, opPath);
                        results.Add((JsonNode?)new JsonObject { ["despawned"] = ValueCodec.EncodeEntityId(e) });
                        break;

                    case "insert":
                    case "mutate":
                    {
                        var mutate = opKind == "mutate";
                        var cObj = (JsonObject)opObj["components"]!;
                        var values = new List<(ComponentDefinition Component, object? Value)>(cObj.Count);
                        foreach (var (cid, cVal) in cObj)
                        {
                            var path = $"{opPath}.components.{cid}";
                            var c = ResolveComponent(compById, cid, path);
                            var value = cVal;
                            if (mutate)
                            {
                                if (!world.LocateOrThrow(e).Archetype.Has(c))
                                    throw IcicleError.InvalidParams(path, $"Entity {e} does not have \"{cid}\"");
                                var current = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), ValueCodec.EncodeEntityId, e);
                                value = SceneOverrides.MergePatchWithIndexedArrays(current?.DeepClone(), cVal);
                            }
                            var decoded = DecodeValue(c, value, path, restore);
                            // An insert replaces the whole value: omitted fields reset to default.
                            if (!mutate && !c.IsObject && decoded is Dictionary<string, object?> partial)
                                c.Schema.FillDefaults(partial);
                            values.Add((c, decoded));
                        }
                        batch.Write(e, values, restore && !mutate, opPath);
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "remove":
                    {
                        var cArr = (JsonArray)opObj["components"]!;
                        var components = new List<ComponentDefinition>(cArr.Count);
                        for (var k = 0; k < cArr.Count; k++)
                            components.Add(ResolveComponent(compById, cArr[k]!.GetValue<string>(), $"{opPath}.components[{k}]"));
                        batch.Remove(e, components, opPath);
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "reparent":
                    {
                        Entity? newParent = opObj["parent"] is { } pNode ? ResolveOpEntity(pNode, $"{opPath}.parent") : null;
                        var before = Optional<Entity?>.None;
                        if (opObj.TryGetPropertyValue("before", out var bNode))
                        {
                            Entity? sibling = null;
                            if (bNode is not null)
                            {
                                try { sibling = ResolveOpEntity(bNode, $"{opPath}.before"); }
                                catch (IcicleError ex) when (restore && ex.Code == IcicleErrorCodes.NoEntity) { }
                            }
                            before = sibling;
                        }
                        var keepWorld = JsonSchemaValidator.TryGetBool(opObj["keepWorldTransform"], out var kw) && kw;
                        batch.Reparent(e, newParent, before, keepWorld, restore, opPath);
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "set_resource":
                    {
                        var rid = opObj["resource"]!.GetValue<string>();
                        if (!resById.TryGetValue(rid, out var r))
                            throw IcicleError.UnknownName("Resource", rid, resById.Keys, $"{opPath}.resource");
                        if (r.IsObject && r.Serializer is null)
                            throw IcicleError.InvalidParams($"{opPath}.resource", $"Resource \"{rid}\" is not serializable");

                        if (!undoing && opObj["expect"] is { } expNode)
                        {
                            var priorVal = ValueCodec.EncodeResource(world, r, world.GetRawResource(r), static t => ValueCodec.EncodeEntityId(t));
                            if (!MatchesExpected(world, r.Schema, ResolveRefs(r.Schema, expNode), priorVal, restore, partial: !r.IsObject))
                                throw IcicleError.Conflict($"{opPath}.expect", "does not match current resource value");
                        }

                        var rawVal = opObj["value"];
                        object? value;
                        try
                        {
                            if (r.IsObject)
                            {
                                value = ValueCodec.DecodeObject(r.Serializer!, rawVal, $"{opPath}.value");
                            }
                            else
                            {
                                var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
                                var decoded = ValueCodec.DecodeFields(
                                    r.Schema,
                                    rawVal,
                                    $"{opPath}.value",
                                    (rn, at) => DecodeEntityField(rn, at, restore),
                                    (an, at, kind) => ValueCodec.ResolveAssetLeaf(world, an, at, kind, allowInline: true),
                                    lazyCanonical);
                                if (restore && decoded.Count < r.Schema.Fields.Count)
                                {
                                    var current = world.GetResource(r);
                                    foreach (var (name, fieldValue) in current) decoded.TryAdd(name, fieldValue);
                                }
                                value = decoded;
                            }
                        }
                        catch (SceneError ex)
                        {
                            throw ex.ToInvalidParams();
                        }
                        batch.SetResource(r, value);
                        results.Add((JsonNode?)new JsonObject { ["resource"] = rid });
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!undoing) batch.Rollback(ex);
            throw;
        }

        return new JsonObject
        {
            ["results"] = results,
            ["inverse"] = batch.Commit(),
            ["cursor"] = feed.Cursor,
        };
    }

    /// <summary>Spawns an Entity carrying <paramref name="sceneId"/> and the decoded <paramref name="components"/>.</summary>
    internal Entity Spawn(string? sceneId, IReadOnlyList<(ComponentDefinition Component, object? Value)> components, string path)
    {
        var inits = new List<ComponentInit>();
        if (sceneId is not null)
        {
            if (!ValueCodec.IsValidSceneId(sceneId))
                throw IcicleError.InvalidParams($"{path}.sceneId", "must match [A-Za-z0-9_.:/-]+");
            if (_world.FindBySceneId(sceneId) is { } dup && _world.Alive(dup))
                throw IcicleError.Conflict($"{path}.sceneId", $"already names Entity {dup}");
            inits.Add(CoreComponents.SceneId.Init(sceneId));
        }
        foreach (var (c, value) in components)
        {
            var prepared = Prepare(null, c, value, $"{path}.components.{c.Id}");
            if (prepared is SceneOverrideSet { IsEmpty: true } && ReferenceEquals(c, SceneComponents.SceneOverrides)) continue;
            inits.Add(c.Init(prepared));
        }
        var spawned = _world.Spawn([.. inits]);
        // An earlier spawn's inverse will already remove its owned subtree.
        if (ValueCodec.TryGetParent(_world, spawned) is not { } parent || !_created.TryGetValue(parent, out var subtree))
        {
            subtree = [];
            _inverses.Add([new JsonObject { ["op"] = "despawn", ["entity"] = NameOf(_world, spawned), ["expect"] = subtree, ["restore"] = true }]);
        }
        _created.Add(spawned, subtree);
        if (!_undoing)
        {
            var held = new JsonObject { ["entity"] = NameOf(_world, spawned) };
            Hold(held, "components", spawned, _world.LocateOrThrow(spawned).Archetype.Components);
            subtree.Add((JsonNode)held);
        }
        return spawned;
    }

    /// <summary>Despawns <paramref name="entity"/> and its owned subtree.</summary>
    internal void Despawn(Entity entity, string path)
    {
        if (ValueCodec.IsInsideSceneInstance(_world, entity))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot despawn Entity {entity} inside a Scene Instance subtree.", path: $"{path}.entity");
        var inverse = SpawnSubtree(_world, ValueCodec.CollectOwnedSubtree(_world, entity), restore: true);
        _world.Despawn(entity);
        _inverses.Add(inverse);
    }

    /// <summary>
    /// Inserts or replaces decoded Component values on <paramref name="entity"/>. <paramref name="restore"/> marks a write
    /// that puts back captured state, which may write derived Components and Components a Scene Override cannot hold.
    /// </summary>
    internal void Write(Entity entity, IReadOnlyList<(ComponentDefinition Component, object? Value)> components, bool restore, string path)
    {
        var member = SceneOverrides.RequireDerivedMember(_world, entity, $"{path}.entity");
        var writes = new List<(ComponentDefinition Component, object? Value)>(components.Count);
        var directOverridesTouched = false;
        foreach (var (c, value) in components)
        {
            var at = $"{path}.components.{c.Id}";
            if (c.IsDerived && !restore)
                throw IcicleError.InvalidParams(at, $"Component \"{c.Id}\" is derived and cannot be written directly");
            if (member.HasValue) EnsureDerivedWritable(c, at, restore);
            EnsureCanBecomeInstance(entity, c, at);
            writes.Add((c, Prepare(entity, c, value, at)));
            if (ReferenceEquals(c, SceneComponents.SceneOverrides)) directOverridesTouched = true;
        }

        var inverse = RestoreComponents(_world, entity, [.. writes.Select(static w => w.Component)]);
        if (member.HasValue) _instances.CaptureOwners(member.Value);
        else if (directOverridesTouched) _instances.CaptureInstance(entity);
        _inverses.Add(inverse);

        foreach (var (c, value) in writes)
        {
            if (ReferenceEquals(c, SceneComponents.SceneOverrides) && value is SceneOverrideSet { IsEmpty: true })
                _world.Remove(entity, SceneComponents.SceneOverrides);
            else
                _world.Insert(entity, c, value);
        }

        if (member.HasValue)
        {
            if (!_undoing) SceneOverrides.RecordMemberEdit(_world, member.Value, entity, [.. writes.Select(static w => w.Component)], $"{path}.components");
        }
        else if (directOverridesTouched)
            RespawnIfSceneInstance(entity);
        Expect(entity, inverse);
    }

    /// <summary>Removes the present ones of <paramref name="components"/> from <paramref name="entity"/>.</summary>
    internal void Remove(Entity entity, IReadOnlyList<ComponentDefinition> components, string path)
    {
        var member = SceneOverrides.RequireDerivedMember(_world, entity, $"{path}.entity");
        var (arch, _, _) = _world.LocateOrThrow(entity);
        var toRemove = new List<ComponentDefinition>(components.Count);
        var directOverridesRemoved = false;
        var instanceRemoved = false;

        for (var k = 0; k < components.Count; k++)
        {
            var c = components[k];
            var at = $"{path}.components[{k}]";
            if (ReferenceEquals(c, CoreComponents.ChildOf))
                EnsureCanReparent(entity, null, at);
            if (member.HasValue)
                EnsureDerivedWritable(c, at, restore: false);
            if (arch.Has(c))
            {
                toRemove.Add(c);
                if (ReferenceEquals(c, SceneComponents.SceneOverrides))
                    directOverridesRemoved = true;
                else if (ReferenceEquals(c, SceneComponents.SceneInstance))
                    instanceRemoved = true;
            }
        }

        SceneOverrides.ValidateRemoveRequired(_world, entity, toRemove, $"{path}.components");
        if (member.HasValue)
        {
            _instances.CaptureOwners(member.Value);
        }
        else if (directOverridesRemoved)
        {
            _instances.CaptureInstance(entity);
        }
        if (instanceRemoved) _instances.CaptureInstance(entity);

        var inverse = RestoreComponents(_world, entity, toRemove);
        _inverses.Add(inverse);
        _world.RemoveUnrequired(entity, toRemove);
        // The subtree is derived, so it is not in the inverse: putting the Scene Instance back spawns it again.
        if (instanceRemoved) SceneSpawn.Unspawn(_world, entity);

        if (member.HasValue && toRemove.Count > 0)
        {
            if (!_undoing) SceneOverrides.RecordMemberEdit(_world, member.Value, entity, toRemove, $"{path}.components");
        }
        else if (directOverridesRemoved)
            RespawnIfSceneInstance(entity);
        Expect(entity, inverse);
    }

    /// <summary>
    /// Moves <paramref name="entity"/> under <paramref name="parent"/> (the root when <see langword="null"/>), and when
    /// <paramref name="before"/> is given, in front of that sibling (last when it holds <see langword="null"/>).
    /// A <paramref name="restore"/> move drops a <paramref name="before"/> that is no longer a sibling at the destination.
    /// </summary>
    internal void Reparent(Entity entity, Entity? parent, Optional<Entity?> before, bool keepWorldTransform, bool restore, string path)
    {
        EnsureCanReparent(entity, parent, $"{path}.parent");
        var next = before.GetValueOrDefault();
        if (next is { } sibling && (sibling == entity || ValueCodec.TryGetParent(_world, sibling) != parent))
        {
            if (!restore || sibling == entity)
                throw IcicleError.InvalidParams($"{path}.before", $"Entity {sibling} is not a sibling at the destination.");
            next = null;
        }

        var oldParent = ValueCodec.TryGetParent(_world, entity);
        var inverse = new List<JsonObject> { RestorePosition(_world, entity) };
        JsonNode? oldTransformJson = null;

        if (keepWorldTransform && parent != oldParent && _world.Get(entity, CoreComponents.Transform) is { } tfRec)
        {
            oldTransformJson = ValueCodec.EncodeComponent(_world, CoreComponents.Transform, tfRec, ValueCodec.EncodeEntityId);
            var worldMat = TransformMath.CurrentGlobalMatrix(_world, entity);
            // A child of a parent without a Transform is placed as a root.
            var parentMat = parent is { } p && _world.TryGet(p, CoreComponents.Transform, out _) ? TransformMath.CurrentGlobalMatrix(_world, p) : [];
            var local = TransformMath.TransformUnder(worldMat, parentMat);
            if (!local.HasValue)
                throw IcicleError.InvalidParams($"{path}.parent", "cannot preserve world transform under a singular transform");
            var ld = local.Value;
            _world.Insert(entity, CoreComponents.Transform.Init(
                ("translation", new[] { ld.Translation.X, ld.Translation.Y, ld.Translation.Z }),
                ("rotation", new[] { ld.Rotation.X, ld.Rotation.Y, ld.Rotation.Z, ld.Rotation.W }),
                ("scale", new[] { ld.Scale.X, ld.Scale.Y, ld.Scale.Z })));
        }

        if (parent != oldParent)
        {
            if (parent.HasValue)
                _world.Insert(entity, CoreComponents.ChildOf.Init(("parent", parent.Value)));
            else
                _world.Remove(entity, CoreComponents.ChildOf);
        }

        if (before.HasValue)
        {
            try { _world.Reorder(entity, next); }
            catch (InvalidOperationException ex) { throw IcicleError.InvalidParams($"{path}.before", ex.Message); }
        }

        if (oldTransformJson is not null)
        {
            inverse.Add(new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = ValueCodec.EncodeEntityId(entity),
                ["components"] = new JsonObject { [CoreComponents.Transform.Id] = oldTransformJson },
                ["restore"] = true,
            });
        }
        if (parent == oldParent && _created.ContainsKey(entity)) return;
        _inverses.Add(inverse);
        Expect(entity, inverse);
    }

    /// <summary>Replaces the value of <paramref name="resource"/> with a decoded record or a loaded Object Resource.</summary>
    internal void SetResource(ResourceDefinition resource, object? value)
    {
        var prior = ValueCodec.EncodeResource(_world, resource, _world.GetRawResource(resource), t => NameOf(_world, t));
        if (resource.IsObject)
            _world.InsertObjectResource(resource, value);
        else
            _world.InsertResource(resource, (Dictionary<string, object?>)value!);
        var inverse = RestoreResource(resource, prior);
        if (!_undoing) inverse["expect"] = ValueCodec.EncodeResource(_world, resource, _world.GetRawResource(resource), t => NameOf(_world, t));
        _inverses.Add([inverse]);
    }

    /// <summary>
    /// Completes the inverse ops of a step on <paramref name="entity"/>, once it is done: they name the Entity as it is
    /// called now, and expect the Components they write to hold what they hold now.
    /// </summary>
    private void Expect(Entity entity, List<JsonObject> inverse)
    {
        if (_undoing) return;
        var byId = RegistryMaps.Of(_world.Registry).Components;
        foreach (var op in inverse)
        {
            op["entity"] = NameOf(_world, entity);
            Hold(op, "expect", entity, op["components"] switch
            {
                JsonObject values => values.Select(pair => byId[pair.Key]),
                JsonArray ids => ids.Select(id => byId[id!.GetValue<string>()]),
                _ => [CoreComponents.ChildOf],
            });
        }
    }

    /// <summary>Writes to <paramref name="record"/> what <paramref name="entity"/> holds of <paramref name="components"/>, null for one it lacks, and which fields of it name Entities.</summary>
    private void Hold(JsonObject record, string key, Entity entity, IEnumerable<ComponentDefinition> components)
    {
        var values = new JsonObject();
        var fields = record["entityFields"] as JsonObject;
        foreach (var c in components)
        {
            if (!ValueCodec.IsRestorable(c)) continue;
            values[c.Id] = _world.LocateOrThrow(entity).Archetype.Has(c)
                ? ValueCodec.EncodeComponent(_world, c, _world.GetRaw(entity, c), t => NameOf(_world, t), entity)
                : null;
            RecordEntityFields(ref fields, c);
        }
        record[key] = values;
        if (fields is { Parent: null }) record["entityFields"] = fields;
    }

    /// <summary>How an op names an Entity: by Scene Id when it has one, because an undo that spawns it again gives it another number.</summary>
    private static JsonNode NameOf(World world, Entity entity) =>
        ValueCodec.SceneIdOf(world, entity) is { } id ? JsonValue.Create(id) : ValueCodec.EncodeEntityId(entity);

    /// <summary>The inverse ops of <paramref name="edit"/>, which writes the given Components itself instead of taking the steps of a batch.</summary>
    internal static JsonArray InverseOf(World world, IReadOnlyList<(Entity Entity, IReadOnlyCollection<ComponentDefinition> Components)> written, Action edit)
    {
        var batch = new WorldOpBatch(world);
        foreach (var (entity, components) in written) batch._inverses.Add(RestoreComponents(world, entity, components));
        edit();
        for (var i = 0; i < written.Count; i++) batch.Expect(written[i].Entity, batch._inverses[i]);
        return batch.Commit();
    }

    /// <summary>Returns the inverse ops that undo every executed step, in replay order.</summary>
    internal JsonArray Commit()
    {
        _inverses.Reverse();
        var inverse = new JsonArray([.. Combine(_inverses, static op => op)]);
        _inverses.Clear();
        return inverse;
    }

    /// <summary>
    /// Undoes every executed step after <paramref name="failure"/> and restores the snapshotted Scene Instances.
    /// Throws <see cref="IcicleErrorCodes.BadState"/> when the undo itself fails, because the World then keeps part of the batch,
    /// or when a Scene Instance could not be respawned and is left unspawned; <c>data.entity</c> names that instance either way.
    /// </summary>
    internal void Rollback(Exception failure)
    {
        Exception? undoFailure = null;
        if (_inverses.Count > 0)
        {
            try { _ = Apply(_world, Commit(), undoing: true); }
            catch (Exception ex) { undoFailure = ex; }
        }
        var unspawned = _instances.Restore();
        if (undoFailure is not null)
            throw IcicleError.NotUndone("The World Op Batch", "be rolled back", failure, undoFailure, unspawned);
        if (unspawned is { } instance)
            throw IcicleError.LeftUnspawned("The World Op Batch", "be rolled back", failure, instance);
    }

    private object? Prepare(Entity? target, ComponentDefinition c, object? value, string path)
    {
        if (ReferenceEquals(c, CoreComponents.ChildOf))
        {
            if (value is not Dictionary<string, object?> fields || !fields.TryGetValue("parent", out var p) || p is not Entity { IsNone: false } parent)
                throw IcicleError.InvalidParams($"{path}.parent", "must be a live Entity id or Scene Id");
            if (target is { } entity) EnsureCanReparent(entity, parent, $"{path}.parent");
            else if (ValueCodec.IsSceneInstance(_world, parent) || ValueCodec.IsInsideSceneInstance(_world, parent))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot spawn Entity inside Scene Instance {parent}.", path: $"{path}.parent");
        }
        if (ReferenceEquals(c, SceneComponents.SceneOverrides) && value is SceneOverrideSet overrides)
        {
            try { return SceneOverrides.Canonicalize(_world, overrides, path); }
            catch (SceneError ex) { throw ex.ToInvalidParams(); }
        }
        return value;
    }

    private void RespawnIfSceneInstance(Entity entity)
    {
        try { SceneOverrides.RespawnInstance(_world, entity); }
        catch (SceneError ex) { throw ex.ToInvalidParams(); }
    }

    private static void EnsureDerivedWritable(ComponentDefinition c, string path, bool restore)
    {
        if (ReferenceEquals(c, CoreComponents.ChildOf) || ReferenceEquals(c, CoreComponents.SceneId))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot modify \"{c.Id}\" on an Entity inside a Scene Instance subtree.", path: path);
        if (!restore && SceneOverrides.IsForbiddenComponent(c))
            throw IcicleError.InvalidParams(path, $"Component \"{c.Id}\" cannot be overridden on a Scene Instance member");
    }

    // The spawn replaces every child of the Entity, and undoing the write could not bring them back.
    private void EnsureCanBecomeInstance(Entity entity, ComponentDefinition c, string path)
    {
        // Rolling back only puts back what the World already held.
        if (_undoing || !(c.IsSceneInstance || ValueCodec.RequiredBy(c).Any(static r => r.IsSceneInstance))) return;
        if (ValueCodec.IsSceneInstance(_world, entity) || !_world.HasChildren(entity)) return;
        throw new IcicleError(
            IcicleErrorCodes.Forbidden,
            $"Cannot insert \"{c.Id}\" on Entity {entity}: it has children, and a Scene Instance owns every Entity below it.",
            new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(entity) },
            path: path);
    }

    private void EnsureCanReparent(Entity e, Entity? newParent, string path)
    {
        if (ValueCodec.IsInsideSceneInstance(_world, e))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot change parent of Entity {e} inside a Scene Instance subtree.", path: path);
        if (newParent.HasValue && !newParent.Value.IsNone)
        {
            if (ValueCodec.IsSceneInstance(_world, newParent.Value) || ValueCodec.IsInsideSceneInstance(_world, newParent.Value))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot parent Entity {e} inside a Scene Instance subtree.", path: path);
            var cur = newParent;
            while (cur.HasValue && _world.Alive(cur.Value))
            {
                if (cur.Value == e)
                    throw IcicleError.InvalidParams(path, "reparenting forms a hierarchy cycle");
                cur = ValueCodec.TryGetParent(_world, cur.Value);
            }
        }
    }

    private static ComponentDefinition ResolveComponent(FrozenDictionary<string, ComponentDefinition> byId, string id, string path)
    {
        if (!byId.TryGetValue(id, out var c))
            throw IcicleError.UnknownName("Component", id, byId.Keys, path);
        if (c.IsObject && c.Serializer is null)
            throw IcicleError.InvalidParams(path, $"Object Component \"{id}\" has no serializer");
        return c;
    }

    private static object? DecodeComponent(
        World world,
        ComponentDefinition c,
        JsonNode? raw,
        string path,
        Func<JsonNode?, string, object> entityOf)
    {
        if (c.IsTag) return null;
        try
        {
            if (c.IsObject) return ValueCodec.DecodeObject(c.Serializer!, raw, path);
            var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
            return ValueCodec.DecodeFields(
                c.Schema,
                raw,
                path,
                entityOf,
                (aNode, at, kind) => ValueCodec.ResolveAssetLeaf(world, aNode, at, kind, allowInline: true),
                lazyCanonical);
        }
        catch (SceneError ex)
        {
            throw ex.ToInvalidParams();
        }
    }

    private static JsonObject RestorePosition(World world, Entity entity, JsonNode? target = null) => new()
    {
        ["op"] = "reparent",
        ["entity"] = target ?? ValueCodec.EncodeEntityId(entity),
        ["parent"] = ValueCodec.TryGetParent(world, entity) is { } parent ? NameOf(world, parent) : null,
        ["before"] = world.NextSibling(entity) is { } next ? NameOf(world, next) : null,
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

    private static JsonObject RestoreResource(ResourceDefinition resource, JsonNode? value)
    {
        var op = new JsonObject
        {
            ["op"] = "set_resource", ["resource"] = resource.Id, ["value"] = value?.DeepClone(), ["restore"] = true,
        };
        if (resource.Schema.HasEntityLeaves) op["entityFields"] = EntityFields(resource.Schema);
        return op;
    }

    // The ops name the Entity by number, which holds for a rollback whatever the write does; Expect names it for a later undo.
    private static List<JsonObject> RestoreComponents(
        World world, Entity entity, IReadOnlyCollection<ComponentDefinition> components)
    {
        var (arch, _, _) = world.LocateOrThrow(entity);
        var inverse = new List<JsonObject>();
        var present = new JsonObject();
        var renamed = components.Contains(CoreComponents.SceneId);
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
                present[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(entity, c),
                    t => renamed && t == entity ? ValueCodec.EncodeEntityId(t) : NameOf(world, t), entity);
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
            inverse.Add(new JsonObject
            {
                ["op"] = "insert", ["entity"] = ValueCodec.EncodeEntityId(entity),
                ["components"] = present, ["restore"] = true,
            });
        }
        return inverse;
    }

    /// <summary>
    /// The ops that spawn copies of <paramref name="subtree"/>, its root first, right where the original is: a duplicate,
    /// whose Scene Ids are the free ones after the originals', or with <paramref name="restore"/> what undoes a despawn.
    /// </summary>
    internal static List<JsonObject> SpawnSubtree(World world, List<Entity> subtree, bool restore)
    {
        Dictionary<string, int>? lastCopies = null;
        string CopyOf(string id)
        {
            var stem = CopySuffix().Replace(id, "");
            ref var n = ref CollectionsMarshal.GetValueRefOrAddDefault(lastCopies ??= new(StringComparer.Ordinal), stem, out _);
            do n++; while (world.FindBySceneId($"{stem}-{n}") is not null);
            return $"{stem}-{n}";
        }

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
                    sceneId = world.GetObject<string>(e, CoreComponents.SceneId);
                    if (!restore && sceneId is not null) sceneId = CopyOf(sceneId);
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
                    return NameOf(world, target);
                }, e);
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
                        if (!subtree.TryGetValue(target, out var index)) return NameOf(world, target);
                        changed = true;
                        return JsonValue.Create($"~{index}");
                    });
                    if (!changed) continue;
                    patch[field.Name] = replacement;
                    // What refers to the subtree goes on holding the numbers that died with it.
                    expect[field.Name] = ValueCodec.EncodeField(world, field.Field, value,
                        (e, _) => subtree.ContainsKey(e) ? ValueCodec.EncodeEntityId(e) : NameOf(world, e));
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
                        ["op"] = "mutate", ["entity"] = NameOf(world, e), ["restore"] = true,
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

    /// <summary>
    /// Whether <paramref name="actual"/> is what an op expects. A caller's <c>expect</c> may name a part of it. An inverse op,
    /// which has <paramref name="restore"/>, expects all of what its step left, so that an entry added since counts as a
    /// change; a <paramref name="partial"/> one writes back, and expects, only some of the fields.
    /// </summary>
    private static bool MatchesExpected(World world, ComponentSchema schema, JsonNode? expected, JsonNode? actual, bool restore, bool partial)
    {
        if (!restore) return RunScriptCodec.Match(expected, actual).Count == 0;
        if (JsonSchemaValidator.NodesEqual(expected, actual)) return true;
        if (!partial || expected is not JsonObject exp || actual is not JsonObject current) return false;

        // During a multi-Entity restore, another reference in the same field may still be dead.
        JsonNode? LiveValue(JsonNode? node)
        {
            if (node is JsonArray array) return new JsonArray([.. array.Select(LiveValue)]);
            return ValueCodec.TryDecodeEntityId(node, out var e) && !world.Alive(e) ? null : node?.DeepClone();
        }

        foreach (var (name, required) in exp)
        {
            if (!current.TryGetPropertyValue(name, out var value)) return false;
            if (JsonSchemaValidator.NodesEqual(required, value)) continue;
            if (!schema.Fields.Any(f => f.Name == name && ValueCodec.RefersToEntities(f.Field)) ||
                !JsonSchemaValidator.NodesEqual(LiveValue(required), LiveValue(value))) return false;
        }
        return true;
    }

    /// <summary>Combines inverse batches in replay order, preserving references to recreated Entities.</summary>
    public static List<JsonObject> Combine(IEnumerable<IReadOnlyList<JsonObject>> batches) =>
        Combine(batches, static op => (JsonObject)op.DeepClone());

    private static List<JsonObject> Combine(IEnumerable<IReadOnlyList<JsonObject>> batches, Func<JsonObject, JsonObject> take)
    {
        var result = new List<JsonObject>();
        Dictionary<Entity, int>? recreated = null;
        foreach (var batch in batches)
        {
            var offset = result.Count;
            foreach (var op in batch)
            {
                var taken = take(op);
                if (offset > 0) Rebase(taken, offset, recreated);
                result.Add(taken);
            }
            // Not before: a number this batch holds of an Entity it spawns itself is one it expects to find dead.
            for (var i = offset; i < result.Count; i++)
                if (ValueCodec.TryDecodeEntityId(result[i]["restores"], out var original))
                    (recreated ??= [])[original] = i;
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
            // A string is a number only when no JSON number holds it; any other is a Scene Id.
            if (recreated is not null && ValueCodec.TryDecodeEntityId(value, out var id) &&
                (s.Length == 0 || id.Raw > Entity.MaxSafeJsonInteger) &&
                recreated.TryGetValue(id, out var index))
                return JsonValue.Create($"~{index.ToString(CultureInfo.InvariantCulture)}");
            return null;
        }

        void ShiftField(JsonObject record, string field)
        {
            if (Shift(record[field]) is { } replacement) record[field] = replacement;
        }

        void ShiftValue(JsonNode? value, JsonNode? names)
        {
            if (value is JsonObject record && names is JsonArray list)
                foreach (var name in list) ShiftField(record, name!.GetValue<string>());
        }

        void ShiftComponents(JsonNode? values, JsonNode? fields)
        {
            if (values is not JsonObject components) return;
            if (components["icicle.ChildOf"] is JsonObject childOf) ShiftField(childOf, "parent");
            if (fields is JsonObject byComponent)
                foreach (var (id, names) in byComponent) ShiftValue(components[id], names);
        }

        ShiftField(copy, "entity");
        ShiftField(copy, "parent");
        ShiftField(copy, "before");
        var entityFields = copy["entityFields"];
        ShiftValue(copy["value"], entityFields);
        ShiftComponents(copy["components"], entityFields);
        switch (copy["expect"])
        {
            case JsonArray subtree:
                foreach (var held in subtree) Rebase((JsonObject)held!, offset, recreated);
                break;
            case { } expect:
                ShiftValue(expect, entityFields);
                ShiftComponents(expect, entityFields);
                break;
        }
    }

    [GeneratedRegex(@"-\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex CopySuffix();
}
