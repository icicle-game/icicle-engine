using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public enum SceneLoadMode
{
    Replace,
    Additive,
    /// <summary>Alias for <see cref="Additive"/> (merges scene entities alongside existing ones).</summary>
    Merge = Additive,
}

public sealed record SceneEntity(string Id, JsonObject Components);

/// <summary>In-memory representation of an <c>icicle.scene@1</c> document.</summary>
public sealed record SceneDocument(
    string Format,
    IReadOnlyDictionary<string, int> Components,
    IReadOnlyList<SceneEntity> Entities,
    IReadOnlyDictionary<string, int>? ResourceVersions = null,
    JsonObject? Resources = null)
{
    public const string CurrentFormat = "icicle.scene@1";

    public JsonObject ToJson()
    {
        var comps = new JsonObject();
        foreach (var (k, v) in Components.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            comps[k] = v;

        var obj = new JsonObject
        {
            ["format"] = Format,
            ["components"] = comps,
        };
        if (ResourceVersions is { Count: > 0 } && Resources is not null)
        {
            var rvs = new JsonObject();
            foreach (var (k, v) in ResourceVersions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                rvs[k] = v;
            obj["resourceVersions"] = rvs;
            obj["resources"] = Resources.DeepClone();
        }
        var ents = new JsonArray();
        foreach (var e in Entities)
        {
            ents.Add((JsonNode?)new JsonObject
            {
                ["id"] = e.Id,
                ["components"] = e.Components.DeepClone(),
            });
        }
        obj["entities"] = ents;
        return obj;
    }

    public static SceneDocument FromJson(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var fmt = JsonSchemaValidator.TryGetString(json["format"], out var f) ? f : string.Empty;
        var comps = new Dictionary<string, int>(StringComparer.Ordinal);
        if (json["components"] is JsonObject cObj)
        {
            foreach (var (k, v) in cObj)
            {
                if (JsonSchemaValidator.TryGetInt64(v, out var iv)) comps[k] = (int)iv;
            }
        }
        Dictionary<string, int>? rvs = null;
        if (json["resourceVersions"] is JsonObject rvObj)
        {
            rvs = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (k, v) in rvObj)
            {
                if (JsonSchemaValidator.TryGetInt64(v, out var iv)) rvs[k] = (int)iv;
            }
        }
        var res = json["resources"] as JsonObject;
        var entities = new List<SceneEntity>();
        if (json["entities"] is JsonArray eArr)
        {
            foreach (var item in eArr)
            {
                if (item is not JsonObject eo)
                    throw new SceneError("entities", "entries must be objects");
                var id = JsonSchemaValidator.TryGetString(eo["id"], out var sid) ? sid : string.Empty;
                var ec = eo["components"] as JsonObject ?? new JsonObject();
                entities.Add(new SceneEntity(id, (JsonObject)ec.DeepClone()));
            }
        }
        return new SceneDocument(fmt, comps, entities, rvs, res is null ? null : (JsonObject)res.DeepClone());
    }
}

public sealed record SavedScene(SceneDocument Scene, IReadOnlyList<string> Uncovered);

public sealed record WorldEntityDetail(string Id, Entity Entity, string Hash, JsonObject Components);

public sealed record WorldDetail(IReadOnlyList<WorldEntityDetail> Entities, JsonObject Resources)
{
    public JsonObject ToJson()
    {
        var ents = new JsonArray();
        foreach (var e in Entities)
        {
            ents.Add((JsonNode?)new JsonObject
            {
                ["id"] = e.Id,
                ["entity"] = e.Entity.Raw,
                ["hash"] = e.Hash,
                ["components"] = e.Components.DeepClone(),
            });
        }
        return new JsonObject
        {
            ["entities"] = ents,
            ["resources"] = Resources.DeepClone(),
        };
    }
}

public sealed record WorldDifference(string Path, JsonNode? Before, JsonNode? After)
{
    public JsonObject ToJson() => new()
    {
        ["path"] = Path,
        ["before"] = Before?.DeepClone(),
        ["after"] = After?.DeepClone(),
    };
}

public sealed record SceneInstanceState(Entity Entity, string State, string? Reason = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["entity"] = Entity.Raw,
            ["state"] = State,
        };
        if (Reason is not null) obj["reason"] = Reason;
        return obj;
    }
}

/// <summary>Built-in Scene Instance components and <c>icicle.scene</c> Asset Kind.</summary>
public static class SceneComponents
{
    /// <summary>Spawns the referenced <c>icicle.scene</c> asset as a derived child subtree.</summary>
    public static ComponentDefinition SceneInstance { get; } = ComponentDefinition.Define(
        "icicle.SceneInstance",
        ComponentSchema.Create(("scene", FieldSchema.AssetRef("icicle.scene"))),
        sceneInstance: true);

    /// <summary>Derived tracker recording the last spawned scene handle and monotonic spawn sequence.</summary>
    public static ComponentDefinition SpawnedScene { get; } = ComponentDefinition.Define(
        "icicle.SpawnedScene",
        ComponentSchema.Create(
            ("scene", FieldSchema.U32),
            ("spawn", FieldSchema.U32)),
        version: 2,
        derived: true,
        migrations: new Dictionary<int, Func<JsonNode?, JsonNode?>>
        {
            [1] = static old => new JsonObject
            {
                ["scene"] = (old as JsonObject)?["scene"]?.DeepClone() ?? 0,
                ["spawn"] = 0,
            },
        });

    /// <summary>Asset Kind <c>icicle.scene</c> (<c>.scene</c>) supporting TOML and JSON payloads and dependency preloading.</summary>
    public static AssetKindDefinition SceneAssetKind { get; } = AssetKindDefinition.DefineSync(
        "icicle.scene",
        static (bytes, ctx) =>
        {
            var text = Encoding.UTF8.GetString(bytes);
            var raw = SceneCodec.ParseRaw(text);
            var comps = ctx.Registry.GetEntries(ComponentDefinition.Kind)
                .ToDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);

            void PreloadField(FieldSchema f, JsonNode? v)
            {
                if (f.Element is not null)
                {
                    if (v is JsonArray arr)
                    {
                        foreach (var item in arr) PreloadField(f.Element, item);
                    }
                }
                else if (f.AssetKind is { } ak)
                {
                    try
                    {
                        if (JsonSchemaValidator.TryGetString(v, out var s) && s.StartsWith(ak + ":", StringComparison.Ordinal))
                        {
                            ctx.Load(s);
                        }
                        else if (v is JsonObject inlineObj)
                        {
                            var h = ctx.LoadInline(ak, inlineObj);
                            SceneCodec.SetPredecodedInlineAsset(inlineObj, h);
                        }
                    }
                    catch
                    {
                        // Validation reports invalid references when the scene is actually spawned.
                    }
                }
            }

            if (raw["entities"] is JsonArray eArr)
            {
                foreach (var item in eArr)
                {
                    if (item is not JsonObject eo || eo["components"] is not JsonObject cv) continue;
                    foreach (var (cid, cval) in cv)
                    {
                        if (!comps.TryGetValue(cid, out var c) || c.IsObject || cval is not JsonObject fobj) continue;
                        foreach (var sf in c.Schema.Fields)
                        {
                            if (fobj.TryGetPropertyValue(sf.Name, out var fv)) PreloadField(sf.Field, fv);
                        }
                    }
                }
            }
            return raw;
        },
        extensions: [AssetSuffixes.Scene],
        look: new AssetLook("Scene", "scene", "scene"),
        author: static (json, registry) =>
            Encoding.UTF8.GetBytes(SceneCodec.SceneText(json as JsonObject ?? new JsonObject(), registry)));
}

/// <summary>Scene saving, atomic loading, canonical TOML/JSON parsing, world detail, diffing, and SceneInstance spawning.</summary>
public static class SceneCodec
{
    public const string SpawnSceneInstancesSystemId = "icicle.spawnSceneInstances";

    private sealed class HandleBox(uint value)
    {
        public uint Value { get; } = value;
    }

    private sealed class CounterBox
    {
        public uint Value;
    }

    private static readonly ConditionalWeakTable<JsonObject, HandleBox> PredecodedInline = new();
    private static readonly ConditionalWeakTable<World, CounterBox> SpawnCounters = new();

    internal static void SetPredecodedInlineAsset(JsonObject obj, uint handle)
    {
        PredecodedInline.Remove(obj);
        PredecodedInline.Add(obj, new HandleBox(handle));
    }

    internal static uint? GetPredecodedInlineAsset(JsonObject obj) =>
        PredecodedInline.TryGetValue(obj, out var box) ? box.Value : null;

    /// <summary>
    /// Exclusive <c>First</c> system spawning/reloading <see cref="SceneComponents.SceneInstance"/> subtrees
    /// after <c>icicle.applyAssetLoads</c> (and before <c>icicle.input.drain</c>).
    /// A failed reload or release keeps the existing spawned subtree intact.
    /// </summary>
    public static SystemDefinition SpawnSceneInstancesSystem { get; } = SystemDefinition.Define(
        SpawnSceneInstancesSystemId,
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId],
        edit: EditPolicy.Run,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["log"] = SystemParam.Log(),
            ["events"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            var assets = AssetStore.Of(world);
            if (assets is null) return;

            HashSet<uint>? renewed = null;
            foreach (var ev in ctx.MessagesReader("events").Read())
            {
                var kind = ev["event"] as string;
                if (kind is "loaded" or "reloaded")
                    (renewed ??= []).Add((uint)ev["asset"]!);
            }

            // Pre-filter from raw columns so settled instances cost no allocation; the loop below re-checks each candidate.
            List<Entity>? instances = null;
            foreach (var arch in world.Archetypes)
            {
                if (!arch.TryGetSlot(SceneComponents.SceneInstance, out var siSlot)) continue;
                var hasSpawned = arch.TryGetSlot(SceneComponents.SpawnedScene, out var ssSlot);
                foreach (var chunk in arch.Chunks)
                {
                    var si = chunk.GetColumn(siSlot);
                    var ss = hasSpawned ? chunk.GetColumn(ssSlot) : default;
                    for (var row = 0; row < chunk.Length; row++)
                    {
                        var sceneHandle = si.Words[row * si.StrideWords + SceneInstanceSceneWord];
                        var spawnedHandle = hasSpawned ? ss.Words[row * ss.StrideWords + SpawnedSceneSceneWord] : 0u;
                        if (spawnedHandle == sceneHandle && renewed?.Contains(sceneHandle) != true) continue;
                        if (sceneHandle != 0u && assets.GetState(new AssetHandle(sceneHandle)) != AssetState.Ready) continue;
                        (instances ??= []).Add(chunk.Entities[row]);
                    }
                }
            }
            if (instances is null) return;
            renewed ??= [];

            foreach (var e in instances)
            {
                if (!world.Alive(e)) continue;
                var si = world.Get(e, SceneComponents.SceneInstance);
                if (si is null) continue;
                var sceneHandle = (uint)si["scene"]!;
                var prev = world.Get(e, SceneComponents.SpawnedScene);
                var spawnedHandle = prev is not null ? (uint)prev["scene"]! : 0u;
                var info = sceneHandle != 0u ? assets.GetInfo(sceneHandle) : null;
                var ready = sceneHandle != 0u && info?.State == AssetState.Ready;

                if ((spawnedHandle == sceneHandle && !renewed.Contains(sceneHandle)) ||
                    (sceneHandle != 0u && !ready))
                {
                    continue;
                }

                foreach (var child in world.Children(e))
                {
                    if (world.Alive(child)) world.Despawn(child);
                }

                var counter = SpawnCounters.GetOrCreateValue(world);
                var nextSpawn = ready ? counter.Value + 1u : 0u;
                world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", nextSpawn)));
                if (!ready) continue;

                if (IsInsideSameScene(world, e, sceneHandle))
                {
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u)));
                    ctx.Logger.Error($"Scene Instance {e} cannot spawn {info!.Ref}: it is inside an instance of the same Scene.");
                    continue;
                }

                counter.Value = nextSpawn;
                try
                {
                    var sceneData = assets.GetData(sceneHandle);
                    var raw = sceneData as JsonObject
                        ?? (sceneData as SceneDocument)?.ToJson()
                        ?? throw new SceneError("format", "decoded scene asset is invalid");
                    var spawned = LoadScene(world, raw, SceneLoadMode.Additive, under: e);
                    // Nested instances spawn next Step; an on-demand App only steps again when asked.
                    foreach (var s in spawned)
                    {
                        if (world.Get(s, SceneComponents.SceneInstance) is null) continue;
                        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                        break;
                    }
                }
                catch (Exception ex)
                {
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u)));
                    ctx.Logger.Error($"Scene Instance {e} cannot spawn {info!.Ref}: {ex.Message}");
                }
            }
        });

    private static readonly int SceneInstanceSceneWord = SceneComponents.SceneInstance.Schema.GetField("scene").WordOffset;
    private static readonly int SpawnedSceneSceneWord = SceneComponents.SpawnedScene.Schema.GetField("scene").WordOffset;

    private static bool IsInsideSameScene(World world, Entity e, uint sceneHandle)
    {
        var cur = ValueCodec.TryGetParent(world, e);
        while (cur.HasValue && world.Alive(cur.Value))
        {
            var parentSi = world.Get(cur.Value, SceneComponents.SceneInstance);
            if (parentSi is not null && (uint)parentSi["scene"]! == sceneHandle) return true;
            cur = ValueCodec.TryGetParent(world, cur.Value);
        }
        return false;
    }

    public static SceneInstanceState? GetSceneInstanceState(World world, Entity root)
    {
        var state = OwnInstanceState(world, root);
        if (state is null || state.State != "ready") return state;
        var pending = new Stack<Entity>();
        var rootKids = world.Children(root);
        for (var i = rootKids.Count - 1; i >= 0; i--) pending.Push(rootKids[i]);

        while (pending.Count > 0)
        {
            var child = pending.Pop();
            var nested = OwnInstanceState(world, child);
            if (nested?.State == "unavailable") return nested with { Entity = root };
            if (nested?.State == "loading") state = new SceneInstanceState(root, "loading");
            var kids = world.Children(child);
            for (var i = kids.Count - 1; i >= 0; i--) pending.Push(kids[i]);
        }
        return state;
    }

    private static SceneInstanceState? OwnInstanceState(World world, Entity e)
    {
        if (!world.Alive(e)) return null;
        var si = world.Get(e, SceneComponents.SceneInstance);
        if (si is null) return null;
        var sceneHandle = (uint)si["scene"]!;
        if (sceneHandle == 0u) return new SceneInstanceState(e, "unavailable", $"Scene Instance {e} has no Scene.");
        var spawned = world.Get(e, SceneComponents.SpawnedScene);
        if (spawned is not null && (uint)spawned["scene"]! == sceneHandle && (uint)spawned["spawn"]! != 0u)
            return new SceneInstanceState(e, "ready");
        var info = AssetStore.Of(world)?.GetInfo(sceneHandle);
        if (info is null) return new SceneInstanceState(e, "unavailable", $"Scene handle {sceneHandle} is unknown.");
        if (info.State == AssetState.Failed)
            return new SceneInstanceState(e, "unavailable", $"Scene {info.Ref} failed: {info.Error}");
        if (info.State == AssetState.Released)
            return new SceneInstanceState(e, "unavailable", $"Scene {info.Ref} is released.");
        if (spawned is not null && (uint)spawned["scene"]! == sceneHandle)
            return new SceneInstanceState(e, "unavailable", $"Spawning Scene {info.Ref} failed; the log says why.");
        return new SceneInstanceState(e, "loading");
    }

    /// <summary>Parses a Scene from either TOML (with optional leading <c>id = "..."</c>) or JSON text.</summary>
    public static JsonObject ParseRaw(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith('{'))
        {
            return JsonNode.Parse(trimmed) as JsonObject
                ?? throw new SceneError("", "must be a JSON object");
        }
        return TomlParser.Parse(AssetId.WithoutAssetId(text));
    }

    public static SceneDocument ParseScene(string text) => SceneDocument.FromJson(ParseRaw(text));

    /// <summary>Saves all covered Entities and state Resources into an <c>icicle.scene@1</c> document.</summary>
    public static SavedScene SaveScene(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var cov = WorldHasher.GetCoverage(world.Registry);
        var (entities, _) = WorldHasher.CollectCovered(world);
        var positions = new Dictionary<Entity, int>(entities.Count);
        for (var i = 0; i < entities.Count; i++) positions[entities[i]] = i;

        string? IdOf(Entity e)
        {
            if (!positions.TryGetValue(e, out var rank)) return null;
            return world.TryLocate(e, out var arch, out _, out _) && arch.Has(CoreComponents.SceneId)
                ? world.GetObject<string>(e, CoreComponents.SceneId)
                : $"~{rank}";
        }

        var used = new HashSet<ComponentDefinition>(ReferenceEqualityComparer.Instance);
        var saved = new List<SceneEntity>(entities.Count);

        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            var (arch, _, _) = world.LocateOrThrow(e);
            var own = cov.Components
                .Where(c => !ReferenceEquals(c, CoreComponents.SceneId) && arch.Has(c))
                .ToList();
            var required = new HashSet<ComponentDefinition>(ReferenceEqualityComparer.Instance);
            foreach (var c in own)
            {
                foreach (var r in ValueCodec.RequiredBy(c)) required.Add(r);
            }

            var values = new JsonObject();
            foreach (var c in own)
            {
                var val = ValueCodec.EncodeSceneComponent(
                    world, c, world.GetRaw(e, c), $"entities[{i}].components.{c.Id}",
                    (target, _) => IdOf(target) is { } s ? JsonValue.Create(s) : null);
                var allDefault = !c.IsObject && val is JsonObject vo && vo.Count == 0;
                if (allDefault && required.Contains(c)) continue;
                values[c.Id] = val;
                used.Add(c);
            }
            saved.Add(new SceneEntity(IdOf(e)!, values));
        }

        var compVersions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in cov.Components)
        {
            if (used.Contains(c)) compVersions[c.Id] = c.Version;
        }

        var presentRes = cov.Resources
            .Where(r => !r.IsObject || world.GetRawResource(r) is not null)
            .ToList();
        Dictionary<string, int>? resVersions = null;
        JsonObject? resValues = null;
        if (presentRes.Count > 0)
        {
            resVersions = new Dictionary<string, int>(StringComparer.Ordinal);
            resValues = new JsonObject();
            foreach (var r in presentRes)
            {
                resVersions[r.Id] = r.Version;
                resValues[r.Id] = ValueCodec.EncodeSceneResource(
                    world, r, world.GetRawResource(r), $"resources.{r.Id}",
                    (target, _) => IdOf(target) is { } s ? JsonValue.Create(s) : null);
            }
        }

        return new SavedScene(
            new SceneDocument(SceneDocument.CurrentFormat, compVersions, saved, resVersions, resValues),
            cov.Uncovered);
    }

    public static IReadOnlyList<Entity> LoadScene(
        World world,
        SceneDocument scene,
        SceneLoadMode mode = SceneLoadMode.Additive,
        Entity? under = null) =>
        LoadScene(world, scene.ToJson(), mode, under);

    /// <summary>
    /// Validates and migrates the entire Scene before mutating <paramref name="world"/>.
    /// <see cref="SceneLoadMode.Replace"/> despawns existing entities first; <see cref="SceneLoadMode.Additive"/>
    /// (alias <see cref="SceneLoadMode.Merge"/>) merges and rejects colliding SceneIds.
    /// </summary>
    public static IReadOnlyList<Entity> LoadScene(
        World world,
        JsonObject scene,
        SceneLoadMode mode = SceneLoadMode.Additive,
        Entity? under = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(scene);

        if (!JsonSchemaValidator.TryGetString(scene["format"], out var fmt) || fmt != SceneDocument.CurrentFormat)
            throw new SceneError("format", $"must be \"{SceneDocument.CurrentFormat}\"");

        string? prefix = string.Empty;
        if (under.HasValue)
        {
            prefix = world.TryLocate(under.Value, out var uArch, out _, out _) && uArch.Has(CoreComponents.SceneId)
                ? world.GetObject<string>(under.Value, CoreComponents.SceneId) + "/"
                : null;
        }
        string? MapSceneId(string id) => id.StartsWith('~') || prefix is null ? null : prefix + id;

        var cov = WorldHasher.GetCoverage(world.Registry);
        var compVersions = ValueCodec.ValidateComponentVersions(scene["components"], "components", cov.Components);
        var resVersions = ValueCodec.ValidateResourceVersions(scene["resourceVersions"], "resourceVersions", cov.Resources);

        var entitiesNode = scene["entities"];
        var eArr = entitiesNode is null
            ? new JsonArray()
            : (entitiesNode as JsonArray ?? throw new SceneError("entities", "must be an array"));

        var positions = new Dictionary<string, int>(eArr.Count, StringComparer.Ordinal);
        var entityObjs = new JsonObject[eArr.Count];
        var entityIds = new string[eArr.Count];

        for (var i = 0; i < eArr.Count; i++)
        {
            if (eArr[i] is not JsonObject eo)
                throw new SceneError($"entities[{i}]", "must be an object");
            if (!JsonSchemaValidator.TryGetString(eo["id"], out var id) ||
                !(ValueCodec.IsValidSceneId(id) || ValueCodec.TempSceneIdRegex().IsMatch(id)))
            {
                throw new SceneError($"entities[{i}].id", "must be a Scene Id of [A-Za-z0-9_.:/-] or ~<n>");
            }
            if (positions.ContainsKey(id))
                throw new SceneError($"entities[{i}].id", $"repeats \"{id}\"");
            if (mode == SceneLoadMode.Additive)
            {
                var mapped = MapSceneId(id);
                if (mapped is not null && world.FindBySceneId(mapped) is { } owner && world.Alive(owner))
                    throw new SceneError($"entities[{i}].id", $"already names Entity {owner}");
            }
            positions[id] = i;
            entityObjs[i] = eo;
            entityIds[i] = id;
        }

        object ResolveEntityIndex(JsonNode? raw, string at)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var empty) && empty.Length == 0))
                return -1;
            if (JsonSchemaValidator.TryGetString(raw, out var s) && positions.TryGetValue(s, out var idx))
                return idx;
            throw new SceneError(at, "must be the id of an Entity in the file");
        }

        // Phase 1: validate & prepare all components and resources (no World or AssetStore mutations yet).
        var plans = new (
            List<(ComponentDefinition Comp, JsonNode? Migrated, Dictionary<string, object?>? Decoded, object? ObjVal)> Now,
            List<(ComponentDefinition Comp, JsonNode? Migrated, Dictionary<string, object?> Decoded)> Later)[eArr.Count];
        var parentIdx = new int[eArr.Count];
        Array.Fill(parentIdx, -1);
        var isInstanceEntity = new bool[eArr.Count];

        for (var i = 0; i < eArr.Count; i++)
        {
            var now = new List<(ComponentDefinition, JsonNode?, Dictionary<string, object?>?, object?)>();
            var later = new List<(ComponentDefinition, JsonNode?, Dictionary<string, object?>)>();
            var sid = MapSceneId(entityIds[i]);
            if (sid is not null) now.Add((CoreComponents.SceneId, null, null, sid));

            var compsNode = entityObjs[i]["components"];
            var own = compsNode is null
                ? new JsonObject()
                : (compsNode as JsonObject ?? throw new SceneError($"entities[{i}].components", "must be an object"));

            foreach (var (cid, rawVal) in own)
            {
                var path = $"entities[{i}].components.{cid}";
                if (!compVersions.TryGetValue(cid, out var info))
                    throw new SceneError(path, "is not in the components table");
                var (c, ver) = info;
                var migrated = ValueCodec.Migrate(ver, c.Version, c.Migrations, rawVal);
                if (c.IsSceneInstance || ValueCodec.RequiredBy(c).Any(static r => r.IsSceneInstance))
                    isInstanceEntity[i] = true;

                if (c.IsObject)
                {
                    var objVal = c.Serializer!.Load(migrated);
                    now.Add((c, migrated, null, objVal));
                }
                else
                {
                    var decoded = ValueCodec.DecodeFields(
                        c.Schema,
                        migrated,
                        path,
                        ResolveEntityIndex,
                        (aNode, at, kind) =>
                        {
                            ValueCodec.ValidateAssetLeaf(world, aNode, at, kind, allowInline: true);
                            return aNode ?? (object)DBNull.Value;
                        });
                    if (ReferenceEquals(c, CoreComponents.ChildOf) && decoded.TryGetValue("parent", out var pRaw) && pRaw is int pi)
                    {
                        if (pi < 0) throw new SceneError($"{path}.parent", "must name a parent Entity in the file");
                        parentIdx[i] = pi;
                    }
                    if (ValueCodec.ComponentRefersToEntities(c))
                        later.Add((c, migrated, decoded));
                    else
                        now.Add((c, migrated, decoded, null));
                }
            }
            plans[i] = (now, later);
        }

        // Check parent tree for cycles and children nested inside a SceneInstance entity.
        for (var i = 0; i < eArr.Count; i++)
        {
            var p = parentIdx[i];
            if (p < 0) continue;
            if (isInstanceEntity[p])
                throw new SceneError($"entities[{i}].components.{CoreComponents.ChildOf.Id}.parent", "cannot be a Scene Instance");
            var seen = new HashSet<int> { i };
            while (p >= 0)
            {
                if (!seen.Add(p))
                    throw new SceneError($"entities[{i}].components.{CoreComponents.ChildOf.Id}.parent", "forms a cycle");
                p = parentIdx[p];
            }
        }

        var resPlans = new List<(ResourceDefinition Res, Dictionary<string, object?>? Decoded, object? ObjVal)>();
        if (!under.HasValue && scene["resources"] is JsonObject resObj)
        {
            foreach (var (rid, rawVal) in resObj)
            {
                var path = $"resources.{rid}";
                if (!resVersions.TryGetValue(rid, out var info))
                    throw new SceneError(path, "is not in the resourceVersions table");
                var (r, ver) = info;
                var migrated = ValueCodec.Migrate(ver, r.Version, r.Migrations, rawVal);
                if (r.IsObject)
                {
                    resPlans.Add((r, null, r.Serializer!.Load(migrated)));
                }
                else
                {
                    var decoded = ValueCodec.DecodeFields(
                        r.Schema,
                        migrated,
                        path,
                        ResolveEntityIndex,
                        (aNode, at, kind) =>
                        {
                            ValueCodec.ValidateAssetLeaf(world, aNode, at, kind, allowInline: true);
                            return aNode ?? (object)DBNull.Value;
                        });
                    resPlans.Add((r, decoded, null));
                }
            }
        }

        // Phase 2: commit asset loads, then mutate World atomically.
        Dictionary<string, object?> Materialize(ComponentSchema schema, Dictionary<string, object?> decoded, string path, Entity[]? spawned)
        {
            var final = new Dictionary<string, object?>(decoded.Count, StringComparer.Ordinal);
            foreach (var (fname, rawVal) in decoded)
            {
                if (rawVal is null) continue;
                var sf = schema.GetField(fname);
                final[fname] = FieldSchema.MapLeaves(sf.Field, rawVal, (lf, leaf) =>
                {
                    if (lf.IsEntity)
                    {
                        var idx = (int)leaf;
                        return idx >= 0 && spawned is not null ? spawned[idx] : Entity.None;
                    }
                    if (lf.AssetKind is { } ak)
                    {
                        var node = ReferenceEquals(leaf, DBNull.Value) ? null : leaf as JsonNode;
                        return ValueCodec.ResolveAssetLeaf(world, node, $"{path}.{fname}", ak, allowInline: true);
                    }
                    return leaf;
                });
            }
            return final;
        }

        if (mode == SceneLoadMode.Replace)
        {
            var doomed = new List<Entity>();
            foreach (var arch in world.Archetypes)
            {
                foreach (var chunk in arch.Chunks)
                {
                    foreach (var e in chunk.Entities) doomed.Add(e);
                }
            }
            foreach (var e in doomed)
            {
                if (world.Alive(e)) world.Despawn(e);
            }
        }

        var spawned = new Entity[eArr.Count];
        for (var i = 0; i < eArr.Count; i++)
        {
            var inits = new List<ComponentInit>(plans[i].Now.Count);
            foreach (var (c, _, decoded, objVal) in plans[i].Now)
            {
                if (c.IsObject) inits.Add(c.Init(objVal));
                else if (c.IsTag) inits.Add(c.Init());
                else inits.Add(c.Init(Materialize(c.Schema, decoded!, $"entities[{i}].components.{c.Id}", null)));
            }
            spawned[i] = world.Spawn([.. inits]);
        }

        for (var i = 0; i < eArr.Count; i++)
        {
            var hasChildOf = false;
            foreach (var (c, _, decoded) in plans[i].Later)
            {
                if (ReferenceEquals(c, CoreComponents.ChildOf)) hasChildOf = true;
                var mat = Materialize(c.Schema, decoded, $"entities[{i}].components.{c.Id}", spawned);
                world.Insert(spawned[i], c, mat);
            }
            if (under.HasValue && !hasChildOf)
            {
                world.Insert(spawned[i], CoreComponents.ChildOf.Init(("parent", under.Value)));
            }
        }

        foreach (var (r, decoded, objVal) in resPlans)
        {
            if (r.IsObject) world.InsertObjectResource(r, objVal);
            else world.InsertResource(r, Materialize(r.Schema, decoded!, $"resources.{r.Id}", spawned));
        }

        return spawned;
    }

    /// <summary>Produces the JSON Schema 2020-12 for <c>icicle.scene@1</c> under <paramref name="registry"/>.</summary>
    public static JsonObject SceneJsonSchema(IRegistry registry)
    {
        var cov = WorldHasher.GetCoverage(registry);
        var inline = ValueCodec.InlineKindIds(registry);
        var saved = cov.Components.Where(static c => !ReferenceEquals(c, CoreComponents.SceneId)).ToArray();

        static JsonObject TableOf(IEnumerable<(string Id, JsonObject Schema)> items)
        {
            var props = new JsonObject();
            foreach (var (id, s) in items) props[id] = s;
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["additionalProperties"] = false,
            };
        }

        var compVers = TableOf(saved.Select(c => (c.Id, new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = c.Version })));
        var resVers = TableOf(cov.Resources.Select(r => (r.Id, new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = r.Version })));
        var compVals = TableOf(saved.Select(c => (c.Id, ValueCodec.SceneValueSchema(c.Schema, c.IsObject, inline))));
        var resVals = TableOf(cov.Resources.Select(r => (r.Id, ValueCodec.SceneValueSchema(r.Schema, r.IsObject, inline))));

        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = SceneDocument.CurrentFormat,
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["format", "components", "entities"]),
            ["properties"] = new JsonObject
            {
                ["format"] = new JsonObject { ["const"] = SceneDocument.CurrentFormat },
                ["components"] = compVers,
                ["resourceVersions"] = resVers,
                ["resources"] = resVals,
                ["entities"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = JsonUtil.StringArray(["id", "components"]),
                        ["properties"] = new JsonObject
                        {
                            ["id"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^([A-Za-z0-9_.:/-]+|~[0-9]+)$" },
                            ["components"] = compVals,
                        },
                        ["additionalProperties"] = false,
                    },
                },
            },
            ["additionalProperties"] = false,
        };
    }

    /// <summary>Formats a Scene as canonical TOML 1.0 text guided by the Registry's Scene schema.</summary>
    public static string SceneText(SceneDocument scene, IRegistry registry) =>
        TomlEmitter.Emit(scene.ToJson(), SceneJsonSchema(registry));

    public static string SceneText(JsonObject scene, IRegistry registry) =>
        TomlEmitter.Emit(scene, SceneJsonSchema(registry));

    /// <summary>Produces canonical-order entity/resource details matching <see cref="WorldHasher.Compute"/>.</summary>
    public static WorldDetail GetWorldDetail(World world, Func<uint, string>? assetRefResolver = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var snap = WorldHasher.ComputeCanonical(world, assetRefResolver);
        var ids = new Dictionary<Entity, string>(snap.Entities.Count);
        for (var k = 0; k < snap.Order.Length; k++)
        {
            var e = snap.Entities[snap.Order[k]];
            ids[e] = world.TryLocate(e, out var arch, out _, out _) && arch.Has(CoreComponents.SceneId)
                ? world.GetObject<string>(e, CoreComponents.SceneId)!
                : $"~{k}";
        }
        JsonNode? IdOf(Entity e) => ids.TryGetValue(e, out var id) ? JsonValue.Create(id) : null;

        var entityDetails = new List<WorldEntityDetail>(snap.Order.Length);
        foreach (var i in snap.Order)
        {
            var e = snap.Entities[i];
            var (arch, _, _) = world.LocateOrThrow(e);
            var h = Fnv1a.CreateHasher64();
            h.Update(System.Runtime.InteropServices.MemoryMarshal.AsBytes(snap.Records[i].AsSpan()));
            var targetRanks = new uint[snap.Targets[i].Length];
            for (var t = 0; t < targetRanks.Length; t++)
            {
                var idx = snap.Targets[i][t];
                targetRanks[t] = idx < 0 ? unchecked((uint)Entity.None.Raw) : (uint)snap.Position[idx];
            }
            h.Update(System.Runtime.InteropServices.MemoryMarshal.AsBytes(targetRanks.AsSpan()));

            var comps = new JsonObject();
            foreach (var c in snap.Coverage.Components)
            {
                if (!ReferenceEquals(c, CoreComponents.SceneId) && arch.Has(c))
                    comps[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), IdOf);
            }
            entityDetails.Add(new WorldEntityDetail(ids[e], e, h.Digest(), comps));
        }

        var resources = new JsonObject();
        foreach (var r in snap.Coverage.Resources)
        {
            resources[r.Id] = ValueCodec.EncodeResource(world, r, world.GetRawResource(r), IdOf);
        }
        return new WorldDetail(entityDetails, resources);
    }

    /// <summary>Computes field-level structural differences between two <see cref="WorldDetail"/> snapshots.</summary>
    public static IReadOnlyList<WorldDifference> DiffWorlds(WorldDetail before, WorldDetail after)
    {
        var diffs = new List<WorldDifference>();
        var beforeById = before.Entities.ToDictionary(static e => e.Id, StringComparer.Ordinal);
        var afterById = after.Entities.ToDictionary(static e => e.Id, StringComparer.Ordinal);
        var allEntityIds = beforeById.Keys.Union(afterById.Keys, StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal);

        foreach (var id in allEntityIds)
        {
            var hasA = beforeById.TryGetValue(id, out var ea);
            var hasB = afterById.TryGetValue(id, out var eb);
            var basePath = $"entities.{id}";
            if (!hasA)
            {
                diffs.Add(new WorldDifference(basePath, null, eb!.Components.DeepClone()));
                continue;
            }
            if (!hasB)
            {
                diffs.Add(new WorldDifference(basePath, ea!.Components.DeepClone(), null));
                continue;
            }
            if (!string.Equals(ea!.Hash, eb!.Hash, StringComparison.Ordinal))
            {
                DiffJson(ea.Components, eb.Components, $"{basePath}.components", diffs);
            }
        }

        DiffJson(before.Resources, after.Resources, "resources", diffs);
        return diffs;
    }

    private static void DiffJson(JsonNode? a, JsonNode? b, string path, List<WorldDifference> diffs)
    {
        if (JsonSchemaValidator.NodesEqual(a, b)) return;
        if (a is JsonObject oa && b is JsonObject ob)
        {
            var keys = oa.Select(static kv => kv.Key).Union(ob.Select(static kv => kv.Key), StringComparer.Ordinal)
                .OrderBy(static k => k, StringComparer.Ordinal);
            foreach (var k in keys)
            {
                var hasA = oa.TryGetPropertyValue(k, out var va);
                var hasB = ob.TryGetPropertyValue(k, out var vb);
                var next = $"{path}.{k}";
                if (!hasA) diffs.Add(new WorldDifference(next, null, vb?.DeepClone()));
                else if (!hasB) diffs.Add(new WorldDifference(next, va?.DeepClone(), null));
                else DiffJson(va, vb, next, diffs);
            }
            return;
        }
        if (a is JsonArray aa && b is JsonArray ab && aa.Count == ab.Count)
        {
            for (var i = 0; i < aa.Count; i++) DiffJson(aa[i], ab[i], $"{path}[{i}]", diffs);
            return;
        }
        diffs.Add(new WorldDifference(path, a?.DeepClone(), b?.DeepClone()));
    }
}
