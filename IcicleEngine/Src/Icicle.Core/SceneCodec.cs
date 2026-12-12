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

/// <summary>In-memory representation of an <c>icicle.scene@1</c> document (standalone Scene or Scene Variant).</summary>
public sealed record SceneDocument(
    string Format,
    IReadOnlyDictionary<string, int> Components,
    IReadOnlyList<SceneEntity> Entities,
    IReadOnlyDictionary<string, int>? ResourceVersions = null,
    JsonObject? Resources = null,
    string? Base = null,
    SceneOverrideSet? Overrides = null)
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
        };
        if (!string.IsNullOrEmpty(Base))
            obj["base"] = Base;
        if (comps.Count > 0 || string.IsNullOrEmpty(Base))
            obj["components"] = comps;
        if (ResourceVersions is { Count: > 0 } && Resources is not null)
        {
            var rvs = new JsonObject();
            foreach (var (k, v) in ResourceVersions.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                rvs[k] = v;
            obj["resourceVersions"] = rvs;
            obj["resources"] = Resources.DeepClone();
        }
        if (Overrides is { IsEmpty: false })
            obj["overrides"] = Overrides.ToJson();
        if (Entities.Count > 0 || string.IsNullOrEmpty(Base))
        {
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
        }
        return obj;
    }

    public static SceneDocument FromJson(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var fmt = JsonSchemaValidator.TryGetString(json["format"], out var f) ? f : string.Empty;
        var baseRef = JsonSchemaValidator.TryGetString(json["base"], out var b) && b.Length > 0 ? b : null;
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
        SceneOverrideSet? overrides = null;
        if (json.TryGetPropertyValue("overrides", out var ovNode) && ovNode is not null)
        {
            var parsedOv = SceneOverrideSet.FromJson(ovNode, "overrides");
            if (!parsedOv.IsEmpty) overrides = parsedOv;
        }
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
        return new SceneDocument(fmt, comps, entities, rvs, res is null ? null : (JsonObject)res.DeepClone(), baseRef, overrides);
    }
}

public enum SceneResolveStatus
{
    Ready,
    NotReady,
}

public sealed record ResolvedSceneDocument(
    SceneResolveStatus Status,
    JsonObject? Document = null,
    IReadOnlyList<string>? StaleTargets = null,
    string? Reason = null,
    IReadOnlySet<uint>? VariantChainHandles = null);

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
                ["entity"] = ValueCodec.EncodeEntityId(e.Entity),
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
            ["entity"] = ValueCodec.EncodeEntityId(Entity),
            ["state"] = State,
        };
        if (Reason is not null) obj["reason"] = Reason;
        return obj;
    }
}

public sealed record PreparedNowComponent(
    ComponentDefinition Component,
    Dictionary<string, object?>? Decoded,
    object? ObjectValue);

public sealed record PreparedLaterComponent(
    ComponentDefinition Component,
    Dictionary<string, object?> Decoded);

public sealed record PreparedEntityPlan(
    string LocalId,
    int ParentIndex,
    IReadOnlyList<PreparedNowComponent> Now,
    IReadOnlyList<PreparedLaterComponent> Later);

public sealed record PreparedResourcePlan(
    ResourceDefinition Resource,
    Dictionary<string, object?>? Decoded,
    object? ObjectValue);

/// <summary>Validated, migrated, and topologically ordered spawn plan shared by <see cref="SceneCodec.LoadScene"/> and World Streaming.</summary>
public sealed class PreparedScenePlan(
    IReadOnlyList<PreparedEntityPlan> entities,
    IReadOnlyList<int> topologicalOrder,
    IReadOnlyList<PreparedResourcePlan> resources,
    Entity? under)
{
    public IReadOnlyList<PreparedEntityPlan> Entities { get; } = entities;
    /// <summary>Entity indices ordered parent-before-child while preserving original file order among roots and siblings.</summary>
    public IReadOnlyList<int> TopologicalOrder { get; } = topologicalOrder;
    public IReadOnlyList<PreparedResourcePlan> Resources { get; } = resources;
    public Entity? Under { get; } = under;
    public int Count => Entities.Count;
}

/// <summary>Built-in Scene Instance components and <c>icicle.scene</c> Asset Kind.</summary>
public static class SceneComponents
{
    /// <summary>Omit this runtime-generated subtree from scene files. It remains part of the World Hash.</summary>
    public static ComponentDefinition Generated { get; } = ComponentDefinition.DefineTag("icicle.Generated", derived: true);

    /// <summary>Spawns the referenced <c>icicle.scene</c> asset as a derived child subtree.</summary>
    public static ComponentDefinition SceneInstance { get; } = ComponentDefinition.Define(
        "icicle.SceneInstance",
        ComponentSchema.Create(("scene", FieldSchema.AssetRef("icicle.scene"))),
        sceneInstance: true);

    /// <summary>Deterministic per-instance overrides recorded on a Scene Instance Entity.</summary>
    public static ObjectComponentDefinition<SceneOverrideSet> SceneOverrides { get; } = ComponentDefinition.DefineObject<SceneOverrideSet>(
        "icicle.SceneOverrides",
        version: 1,
        serializer: SceneOverrideSet.Serializer);

    /// <summary>Derived tracker recording the last spawned scene handle, monotonic spawn sequence, and override content hash.</summary>
    public static ComponentDefinition SpawnedScene { get; } = ComponentDefinition.Define(
        "icicle.SpawnedScene",
        ComponentSchema.Create(
            ("scene", FieldSchema.U32),
            ("spawn", FieldSchema.U32),
            ("overrideHash", FieldSchema.U32)),
        version: 3,
        derived: true,
        migrations: new Dictionary<int, Func<JsonNode?, JsonNode?>>
        {
            [1] = static old => new JsonObject
            {
                ["scene"] = (old as JsonObject)?["scene"]?.DeepClone() ?? 0,
                ["spawn"] = 0,
            },
            [2] = static old => new JsonObject
            {
                ["scene"] = (old as JsonObject)?["scene"]?.DeepClone() ?? 0,
                ["spawn"] = (old as JsonObject)?["spawn"]?.DeepClone() ?? 0,
                ["overrideHash"] = 0,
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

            if (JsonSchemaValidator.TryGetString(raw["base"], out var baseRef) &&
                baseRef.StartsWith("icicle.scene:", StringComparison.Ordinal))
            {
                try { ctx.Load(baseRef); }
                catch { /* Validation reports invalid references when the scene is actually resolved. */ }
            }

            Icicle.Core.SceneOverrides.PreloadAssets(raw["overrides"] as JsonObject, comps, PreloadField);

            if (raw["entities"] is JsonArray eArr)
            {
                foreach (var item in eArr)
                {
                    if (item is not JsonObject eo || eo["components"] is not JsonObject cv) continue;
                    foreach (var (cid, cval) in cv)
                    {
                        if (string.Equals(cid, SceneOverrides.Id, StringComparison.Ordinal) && cval is JsonObject ovObj)
                        {
                            Icicle.Core.SceneOverrides.PreloadAssets(ovObj, comps, PreloadField);
                            continue;
                        }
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
                {
                    var handle = (uint)ev["asset"]!;
                    if (string.Equals(assets.GetKind(handle), SceneComponents.SceneAssetKind.Id, StringComparison.Ordinal))
                        (renewed ??= []).Add(handle);
                }
            }
            if (renewed is not null)
                assets.ExpandSceneDependents(renewed);

            // Pre-filter from raw columns so settled instances cost no allocation; the loop below re-checks each candidate.
            List<Entity>? instances = null;
            foreach (var arch in world.Archetypes)
            {
                if (!arch.TryGetSlot(SceneComponents.SceneInstance, out var siSlot)) continue;
                var hasSpawned = arch.TryGetSlot(SceneComponents.SpawnedScene, out var ssSlot);
                var hasOverrides = arch.TryGetSlot(SceneComponents.SceneOverrides, out var ovSlot);
                foreach (var chunk in arch.Chunks)
                {
                    var si = chunk.GetColumn(siSlot);
                    var ss = hasSpawned ? chunk.GetColumn(ssSlot) : default;
                    var ovCol = hasOverrides ? chunk.GetObjectsBySlot(ovSlot) : null;
                    for (var row = 0; row < chunk.Length; row++)
                    {
                        var sceneHandle = si.Words[row * si.StrideWords + SceneInstanceSceneWord];
                        var spawnedHandle = hasSpawned ? ss.Words[row * ss.StrideWords + SpawnedSceneSceneWord] : 0u;
                        var spawnedOverrideHash = hasSpawned ? ss.Words[row * ss.StrideWords + SpawnedSceneOverrideHashWord] : 0u;
                        var currentOverrideHash = ovCol is not null && ovCol[row] is SceneOverrideSet ov ? ov.ContentHash : 0u;
                        if (spawnedHandle == sceneHandle && spawnedOverrideHash == currentOverrideHash && renewed?.Contains(sceneHandle) != true) continue;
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
                var prevOverrideHash = prev is not null ? (uint)prev["overrideHash"]! : 0u;
                var ov = world.GetObject<SceneOverrideSet>(e, SceneComponents.SceneOverrides);
                var currentOverrideHash = ov?.ContentHash ?? 0u;
                var info = sceneHandle != 0u ? assets.GetInfo(sceneHandle) : null;
                var ready = sceneHandle != 0u && info?.State == AssetState.Ready;

                if ((spawnedHandle == sceneHandle && prevOverrideHash == currentOverrideHash && !renewed.Contains(sceneHandle)) ||
                    (sceneHandle != 0u && !ready))
                {
                    continue;
                }

                if (!ready)
                {
                    DespawnChildren(world, e);
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
                    continue;
                }

                if (IsInsideSameScene(world, e, sceneHandle))
                {
                    DespawnChildren(world, e);
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
                    ctx.Logger.Error($"Scene Instance {e} cannot spawn {info!.Ref}: it is inside an instance of the same Scene.");
                    continue;
                }

                try
                {
                    var sceneData = assets.GetData(sceneHandle);
                    var raw = sceneData as JsonObject
                        ?? (sceneData as SceneDocument)?.ToJson()
                        ?? throw new SceneError("format", "decoded scene asset is invalid");
                    var resolved = ResolveSceneDocument(world, raw, selfHandle: sceneHandle);
                    if (resolved.Status == SceneResolveStatus.NotReady) continue;

                    if (HasVariantAncestorCycle(world, e, sceneHandle, resolved.VariantChainHandles))
                    {
                        DespawnChildren(world, e);
                        world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
                        ctx.Logger.Error($"Scene Instance {e} cannot spawn {info!.Ref}: its Variant chain contains an ancestor Scene.");
                        continue;
                    }

                    var effectiveDoc = ov is { IsEmpty: false }
                        ? SceneOverrides.ApplyToDocument(world, resolved.Document!, ov)
                        : resolved.Document!;

                    var plan = PrepareScenePlan(world, effectiveDoc, SceneLoadMode.Additive, under: e, replacingUnder: true);

                    DespawnChildren(world, e);
                    var counter = SpawnCounters.GetOrCreateValue(world);
                    var nextSpawn = counter.Value + 1u;
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", nextSpawn), ("overrideHash", currentOverrideHash)));
                    counter.Value = nextSpawn;

                    var spawned = MaterializeScenePlan(world, plan, SceneLoadMode.Additive);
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
                    world.Insert(e, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
                    ctx.Logger.Error($"Scene Instance {e} cannot spawn {info!.Ref}: {ex.Message}");
                }
            }
        });

    private static readonly int SceneInstanceSceneWord = SceneComponents.SceneInstance.Schema.GetField("scene").WordOffset;
    private static readonly int SpawnedSceneSceneWord = SceneComponents.SpawnedScene.Schema.GetField("scene").WordOffset;
    private static readonly int SpawnedSceneOverrideHashWord = SceneComponents.SpawnedScene.Schema.GetField("overrideHash").WordOffset;

    internal static void DespawnChildren(World world, Entity parent)
    {
        foreach (var child in world.Children(parent))
        {
            if (!world.Alive(child)) continue;
            world.Despawn(child);
        }
    }

    /// <summary>Updates only <c>overrideHash</c> on an existing <c>icicle.SpawnedScene</c> so steady-state stepping does not respawn.</summary>
    internal static void SyncSpawnedOverrideHash(World world, Entity instance, uint overrideHash)
    {
        if (!world.Alive(instance)) return;
        var prev = world.Get(instance, SceneComponents.SpawnedScene);
        if (prev is null) return;
        var sceneHandle = (uint)prev["scene"]!;
        var spawnSeq = (uint)prev["spawn"]!;
        world.Insert(instance, SceneComponents.SpawnedScene.Init(
            ("scene", sceneHandle),
            ("spawn", spawnSeq),
            ("overrideHash", overrideHash)));
    }

    /// <summary>
    /// Synchronously validates and respawns an already-spawned ready <see cref="SceneComponents.SceneInstance"/>
    /// (plus any already-ready nested Scene Instances) after structural <c>icicle.SceneOverrides</c> edits.
    /// </summary>
    internal static bool TryRespawnSceneInstance(World world, Entity instance, int depth = 0, bool allowInitialSpawn = false)
    {
        if (depth > MaxVariantDepth || !world.Alive(instance)) return false;
        var assets = AssetStore.Of(world);
        if (assets is null) return false;
        var si = world.Get(instance, SceneComponents.SceneInstance);
        if (si is null) return false;
        var sceneHandle = (uint)si["scene"]!;
        if (sceneHandle == 0u || assets.GetState(new AssetHandle(sceneHandle)) != AssetState.Ready) return false;
        var prev = world.Get(instance, SceneComponents.SpawnedScene);
        if (!allowInitialSpawn && (prev is null || (uint)prev["spawn"]! == 0u)) return false;

        var ov = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
        var currentOverrideHash = ov?.ContentHash ?? 0u;

        if (IsInsideSameScene(world, instance, sceneHandle))
        {
            world.Insert(instance, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
            return false;
        }

        var sceneData = assets.GetData(sceneHandle);
        var raw = sceneData as JsonObject
            ?? (sceneData as SceneDocument)?.ToJson()
            ?? throw new SceneError("format", "decoded scene asset is invalid");
        var resolved = ResolveSceneDocument(world, raw, selfHandle: sceneHandle);
        if (resolved.Status != SceneResolveStatus.Ready) return false;

        if (HasVariantAncestorCycle(world, instance, sceneHandle, resolved.VariantChainHandles))
        {
            world.Insert(instance, SceneComponents.SpawnedScene.Init(("scene", sceneHandle), ("spawn", 0u), ("overrideHash", currentOverrideHash)));
            return false;
        }

        var effectiveDoc = ov is { IsEmpty: false }
            ? SceneOverrides.ApplyToDocument(world, resolved.Document!, ov)
            : resolved.Document!;

        var plan = PrepareScenePlan(world, effectiveDoc, SceneLoadMode.Additive, under: instance, replacingUnder: true);

        DespawnChildren(world, instance);
        var counter = SpawnCounters.GetOrCreateValue(world);
        var nextSpawn = counter.Value + 1u;
        counter.Value = nextSpawn;
        world.Insert(instance, SceneComponents.SpawnedScene.Init(
            ("scene", sceneHandle),
            ("spawn", nextSpawn),
            ("overrideHash", currentOverrideHash)));

        var spawned = MaterializeScenePlan(world, plan, SceneLoadMode.Additive);
        foreach (var child in spawned)
        {
            if (world.Get(child, SceneComponents.SceneInstance) is null) continue;
            var childSi = world.Get(child, SceneComponents.SceneInstance)!;
            var childHandle = (uint)childSi["scene"]!;
            if (childHandle == 0u || assets.GetState(new AssetHandle(childHandle)) != AssetState.Ready) continue;
            TryRespawnSceneInstance(world, child, depth + 1, allowInitialSpawn: true);
        }
        return true;
    }

    internal static bool HasVariantAncestorCycle(
        World world,
        Entity e,
        uint candidateHandle,
        IReadOnlySet<uint>? chain,
        WorldStreamingRuntime? streaming = null)
    {
        if (IsInsideSameScene(world, e, candidateHandle, streaming)) return true;
        if (chain is not { Count: > 0 }) return false;
        streaming ??= world.Registry.GetEntry(ResourceDefinition.Kind, WorldStreamingResources.Runtime.Id) is not null
            ? world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime)
            : null;
        var cur = ValueCodec.TryGetParent(world, e);
        while (cur.HasValue && world.Alive(cur.Value))
        {
            var parentSi = world.Get(cur.Value, SceneComponents.SceneInstance);
            if (parentSi is not null)
            {
                var ancestorHandle = (uint)parentSi["scene"]!;
                if (ancestorHandle != 0u && chain.Contains(ancestorHandle)) return true;
            }
            if (streaming is not null &&
                streaming.Tracked.TryGetValue(cur.Value, out var parentSub) &&
                parentSub.State is "loading" or "spawning" or "loaded" or "unloading" &&
                parentSub.SceneHandle != 0u &&
                chain.Contains(parentSub.SceneHandle))
            {
                return true;
            }
            cur = ValueCodec.TryGetParent(world, cur.Value);
        }
        return false;
    }

    internal static bool SceneHandleMatchesOrExtends(AssetStore? assets, uint ancestorSceneHandle, uint candidateHandle)
    {
        if (ancestorSceneHandle == 0u || candidateHandle == 0u) return false;
        if (ancestorSceneHandle == candidateHandle) return true;
        if (assets is null) return false;

        var cur = ancestorSceneHandle;
        HashSet<uint>? visited = null;
        for (var depth = 0; depth <= MaxVariantDepth; depth++)
        {
            var data = assets.GetData(cur);
            var raw = data as JsonObject ?? (data as SceneDocument)?.ToJson();
            if (raw is null || !JsonSchemaValidator.TryGetString(raw["base"], out var baseRef) || baseRef.Length == 0)
                return false;
            var next = assets.Lookup(baseRef);
            if (!next.HasValue || next.Value == 0u) return false;
            if (next.Value == candidateHandle) return true;
            if (!(visited ??= [cur]).Add(next.Value)) return false;
            cur = next.Value;
        }
        return false;
    }

    internal static bool IsInsideSameScene(World world, Entity e, uint sceneHandle, WorldStreamingRuntime? streaming = null)
    {
        if (sceneHandle == 0u) return false;
        var assets = AssetStore.Of(world);
        streaming ??= world.Registry.GetEntry(ResourceDefinition.Kind, WorldStreamingResources.Runtime.Id) is not null
            ? world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime)
            : null;
        var cur = ValueCodec.TryGetParent(world, e);
        while (cur.HasValue && world.Alive(cur.Value))
        {
            var parentSi = world.Get(cur.Value, SceneComponents.SceneInstance);
            if (parentSi is not null && SceneHandleMatchesOrExtends(assets, (uint)parentSi["scene"]!, sceneHandle))
                return true;
            if (streaming is not null &&
                streaming.Tracked.TryGetValue(cur.Value, out var parentSub) &&
                parentSub.State is "loading" or "spawning" or "loaded" or "unloading")
            {
                if (SceneHandleMatchesOrExtends(assets, parentSub.SceneHandle, sceneHandle)) return true;
                if (parentSub.VariantChainHandles is { } chain && chain.Contains(sceneHandle)) return true;
            }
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
        var ovHash = world.GetObject<SceneOverrideSet>(e, SceneComponents.SceneOverrides)?.ContentHash ?? 0u;
        var spawned = world.Get(e, SceneComponents.SpawnedScene);
        if (spawned is not null && (uint)spawned["scene"]! == sceneHandle && (uint)spawned["spawn"]! != 0u && (uint)spawned["overrideHash"]! == ovHash)
            return new SceneInstanceState(e, "ready");
        var info = AssetStore.Of(world)?.GetInfo(sceneHandle);
        if (info is null) return new SceneInstanceState(e, "unavailable", $"Scene handle {sceneHandle} is unknown.");
        if (info.State == AssetState.Failed)
            return new SceneInstanceState(e, "unavailable", $"Scene {info.Ref} failed: {info.Error}");
        if (info.State == AssetState.Released)
            return new SceneInstanceState(e, "unavailable", $"Scene {info.Ref} is released.");
        if (spawned is not null && (uint)spawned["scene"]! == sceneHandle && (uint)spawned["overrideHash"]! == ovHash)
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
        var (entities, _) = WorldHasher.CollectCovered(world, saving: true);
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
                var rawVal = world.GetRaw(e, c);
                if (ReferenceEquals(c, SceneComponents.SceneOverrides))
                {
                    if (rawVal is not SceneOverrideSet ov || ov.IsEmpty) continue;
                    var canonical = SceneOverrides.Canonicalize(world, ov, $"entities[{i}].components.{c.Id}");
                    values[c.Id] = canonical.ToJson();
                    used.Add(c);
                    continue;
                }
                var val = ValueCodec.EncodeSceneComponent(
                    world, c, rawVal, $"entities[{i}].components.{c.Id}",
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

    /// <summary>Maximum inheritance depth allowed for Scene Variant <c>base</c> chains.</summary>
    public const int MaxVariantDepth = 32;

    /// <summary>
    /// Deterministically resolves a Scene or Scene Variant (<c>base</c> + <c>overrides</c> + extra <c>entities</c>/<c>resources</c>)
    /// with cycle detection and depth bounding. Returns <see cref="SceneResolveStatus.NotReady"/> when any ancestor <c>base</c> is still loading.
    /// </summary>
    public static ResolvedSceneDocument ResolveSceneDocument(World world, JsonObject raw, uint? selfHandle = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(raw);

        var visited = new HashSet<uint>();
        var chain = new HashSet<uint>();
        if (selfHandle.HasValue && selfHandle.Value != 0u)
        {
            visited.Add(selfHandle.Value);
            chain.Add(selfHandle.Value);
        }
        var stale = new List<string>();
        var result = ResolveSceneRecursive(world, raw, depth: 0, visited, chain, stale);
        return result.Status == SceneResolveStatus.NotReady
            ? result
            : result with { StaleTargets = stale, VariantChainHandles = chain };
    }

    private static ResolvedSceneDocument ResolveSceneRecursive(
        World world,
        JsonObject doc,
        int depth,
        HashSet<uint> visited,
        HashSet<uint> chain,
        List<string> staleTargets)
    {
        if (!JsonSchemaValidator.TryGetString(doc["format"], out var fmt) || fmt != SceneDocument.CurrentFormat)
            throw new SceneError("format", $"must be \"{SceneDocument.CurrentFormat}\"");

        var hasBase = doc.TryGetPropertyValue("base", out var baseNode) && baseNode is not null;
        if (!hasBase)
        {
            if (doc.TryGetPropertyValue("overrides", out var strayOv) && strayOv is not null)
                throw new SceneError("overrides", "requires \"base\" on a Scene Variant");
            return new ResolvedSceneDocument(SceneResolveStatus.Ready, (JsonObject)doc.DeepClone());
        }

        if (!JsonSchemaValidator.TryGetString(baseNode, out var baseRef) || baseRef.Length == 0)
            throw new SceneError("base", "must be an \"icicle.scene\" reference");

        string kind;
        try
        {
            (kind, _) = AssetReference.Parse(baseRef);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new SceneError("base", ex.Message);
        }
        if (!string.Equals(kind, SceneComponents.SceneAssetKind.Id, StringComparison.Ordinal))
            throw new SceneError("base", $"must be an \"{SceneComponents.SceneAssetKind.Id}\" reference, not \"{baseRef}\"");

        var assets = AssetStore.Of(world)
            ?? throw new SceneError("base", "cannot resolve Scene Variant base without an AssetStore");

        var baseHandle = assets.Lookup(baseRef) ?? assets.Load(baseRef);
        if (!visited.Add(baseHandle))
            throw new SceneError("base", "forms a variant cycle");
        if (depth >= MaxVariantDepth)
            throw new SceneError("base", $"exceeds maximum variant depth of {MaxVariantDepth}");
        chain.Add(baseHandle);

        var info = assets.GetInfo(baseHandle)
            ?? throw new SceneError("base", $"refers to unknown Scene \"{baseRef}\"");
        if (info.State == AssetState.Loading)
            return new ResolvedSceneDocument(SceneResolveStatus.NotReady, Reason: $"Waiting for base Scene {info.Ref}.");
        if (info.State == AssetState.Failed)
            throw new SceneError("base", $"base Scene {info.Ref} failed: {info.Error}");
        if (info.State == AssetState.Released)
        {
            assets.Load(baseRef);
            return new ResolvedSceneDocument(SceneResolveStatus.NotReady, Reason: $"Reloading base Scene {info.Ref}.");
        }

        var baseData = assets.GetData(baseHandle);
        var baseRaw = baseData as JsonObject
            ?? (baseData as SceneDocument)?.ToJson()
            ?? throw new SceneError("base", $"decoded base Scene {info.Ref} is invalid");

        var resolvedBase = ResolveSceneRecursive(world, baseRaw, depth + 1, visited, chain, staleTargets);
        visited.Remove(baseHandle);
        if (resolvedBase.Status == SceneResolveStatus.NotReady)
            return resolvedBase;

        var merged = resolvedBase.Document!;
        if (doc.TryGetPropertyValue("overrides", out var ovNode) && ovNode is not null)
        {
            var ov = SceneOverrideSet.FromJson(ovNode, "overrides");
            if (!ov.IsEmpty)
                merged = SceneOverrides.ApplyToDocument(world, merged, ov, staleTargets, "overrides");
        }

        MergeVariantExtras(world, merged, doc);
        merged.Remove("base");
        merged.Remove("overrides");
        return new ResolvedSceneDocument(SceneResolveStatus.Ready, merged);
    }

    private static void MergeVariantExtras(World world, JsonObject merged, JsonObject variantDoc)
    {
        var cov = WorldHasher.GetCoverage(world.Registry);

        // Merge top-level variant entities on top of base entities (can parent under base entity IDs).
        if (variantDoc["entities"] is JsonArray varEnts && varEnts.Count > 0)
        {
            var varCompVersions = ValueCodec.ValidateComponentVersions(variantDoc["components"], "components", cov.Components);
            var outComps = merged["components"] as JsonObject ?? new JsonObject();
            var outEnts = merged["entities"] as JsonArray ?? new JsonArray();

            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in outEnts)
            {
                if (item is JsonObject eo && JsonSchemaValidator.TryGetString(eo["id"], out var eid))
                    existingIds.Add(eid);
            }

            for (var i = 0; i < varEnts.Count; i++)
            {
                if (varEnts[i] is not JsonObject eo)
                    throw new SceneError($"entities[{i}]", "must be an object");
                if (!JsonSchemaValidator.TryGetString(eo["id"], out var id) ||
                    !(ValueCodec.IsValidSceneId(id) || ValueCodec.TempSceneIdRegex().IsMatch(id)))
                {
                    throw new SceneError($"entities[{i}].id", "must be a Scene Id of [A-Za-z0-9_.:/-] or ~<n>");
                }
                if (!existingIds.Add(id))
                    throw new SceneError($"entities[{i}].id", $"repeats \"{id}\" from base Scene");

                var rawComps = eo["components"] as JsonObject ?? new JsonObject();
                var migComps = new JsonObject();
                foreach (var (cid, rawVal) in rawComps)
                {
                    if (!varCompVersions.TryGetValue(cid, out var info))
                        throw new SceneError($"entities[{i}].components.{cid}", "is not in the components table");
                    var (c, ver) = info;
                    migComps[cid] = ValueCodec.Migrate(ver, c.Version, c.Migrations, rawVal);
                    outComps[cid] = c.Version;
                }
                outEnts.Add((JsonNode?)new JsonObject
                {
                    ["id"] = id,
                    ["components"] = migComps,
                });
            }

            merged["components"] = outComps;
            merged["entities"] = outEnts;
        }

        // Merge top-level variant resources on top of base resources.
        if (variantDoc["resources"] is JsonObject varRes && varRes.Count > 0)
        {
            var baseResVersions = ValueCodec.ValidateResourceVersions(merged["resourceVersions"], "resourceVersions", cov.Resources);
            var varResVersions = ValueCodec.ValidateResourceVersions(variantDoc["resourceVersions"], "resourceVersions", cov.Resources);
            var outResVers = new JsonObject();
            var outRes = new JsonObject();

            if (merged["resources"] is JsonObject baseRes)
            {
                foreach (var (rid, rVal) in baseRes)
                {
                    if (!baseResVersions.TryGetValue(rid, out var info))
                        throw new SceneError($"resources.{rid}", "is not in the resourceVersions table");
                    var (r, ver) = info;
                    outRes[rid] = ValueCodec.Migrate(ver, r.Version, r.Migrations, rVal);
                    outResVers[rid] = r.Version;
                }
            }

            foreach (var (rid, rVal) in varRes)
            {
                if (!varResVersions.TryGetValue(rid, out var info))
                    throw new SceneError($"resources.{rid}", "is not in the resourceVersions table");
                var (r, ver) = info;
                var migrated = ValueCodec.Migrate(ver, r.Version, r.Migrations, rVal);
                if (!r.IsObject && outRes.TryGetPropertyValue(rid, out var existingRes) && existingRes is JsonObject)
                    outRes[rid] = SceneOverrides.MergePatchWithIndexedArrays(existingRes, migrated);
                else
                    outRes[rid] = migrated;
                outResVers[rid] = r.Version;
            }

            merged["resourceVersions"] = outResVers;
            merged["resources"] = outRes;
        }
    }

    private static bool IsDescendantOf(World world, Entity candidate, Entity ancestor)
    {
        var cur = ValueCodec.TryGetParent(world, candidate);
        while (cur.HasValue && world.Alive(cur.Value))
        {
            if (cur.Value == ancestor) return true;
            cur = ValueCodec.TryGetParent(world, cur.Value);
        }
        return false;
    }

    /// <summary>
    /// Phase 1 of Scene loading: resolves Scene Variants, validates schemas/versions/references/cycles,
    /// migrates all components &amp; resources, and computes a parent-before-child topological spawn order without mutating <paramref name="world"/>.
    /// </summary>
    public static PreparedScenePlan PrepareScenePlan(
        World world,
        JsonObject scene,
        SceneLoadMode mode = SceneLoadMode.Additive,
        Entity? under = null) =>
        PrepareScenePlan(world, scene, mode, under, replacingUnder: false);

    internal static PreparedScenePlan PrepareScenePlan(
        World world,
        JsonObject scene,
        SceneLoadMode mode,
        Entity? under,
        bool replacingUnder,
        bool localScope = false)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(scene);

        if (scene.ContainsKey("base") || scene.ContainsKey("overrides"))
        {
            var resolved = ResolveSceneDocument(world, scene, selfHandle: null);
            if (resolved.Status == SceneResolveStatus.NotReady)
                throw new SceneError("base", resolved.Reason ?? "base Scene is still loading");
            scene = resolved.Document!;
        }

        if (!JsonSchemaValidator.TryGetString(scene["format"], out var fmt) || fmt != SceneDocument.CurrentFormat)
            throw new SceneError("format", $"must be \"{SceneDocument.CurrentFormat}\"");

        string? prefix = localScope ? null : string.Empty;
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
        var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;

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
                if (mapped is not null && world.FindBySceneId(mapped) is { } owner && world.Alive(owner) &&
                    !(replacingUnder && under.HasValue && IsDescendantOf(world, owner, under.Value)))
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

        var parentIdx = new int[eArr.Count];
        Array.Fill(parentIdx, -1);
        var isInstanceEntity = new bool[eArr.Count];
        var entityPlans = new PreparedEntityPlan[eArr.Count];

        for (var i = 0; i < eArr.Count; i++)
        {
            var now = new List<PreparedNowComponent>();
            var later = new List<PreparedLaterComponent>();
            var sid = MapSceneId(entityIds[i]);
            if (sid is not null) now.Add(new PreparedNowComponent(CoreComponents.SceneId, null, sid));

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
                    if (ReferenceEquals(c, SceneComponents.SceneOverrides) && objVal is SceneOverrideSet ov)
                    {
                        ov = SceneOverrides.Canonicalize(world, ov, path);
                        if (ov.IsEmpty) continue;
                        objVal = ov;
                    }
                    now.Add(new PreparedNowComponent(c, null, objVal));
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
                        },
                        lazyCanonical);
                    if (ReferenceEquals(c, CoreComponents.ChildOf) && decoded.TryGetValue("parent", out var pRaw) && pRaw is int pi)
                    {
                        if (pi < 0) throw new SceneError($"{path}.parent", "must name a parent Entity in the file");
                        parentIdx[i] = pi;
                    }
                    if (ValueCodec.ComponentRefersToEntities(c))
                        later.Add(new PreparedLaterComponent(c, decoded));
                    else
                        now.Add(new PreparedNowComponent(c, decoded, null));
                }
            }
            entityPlans[i] = new PreparedEntityPlan(entityIds[i], parentIdx[i], now, later);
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

        var topoOrder = ComputeTopologicalOrder(parentIdx);

        var resPlans = new List<PreparedResourcePlan>();
        if (!localScope && !under.HasValue && scene["resources"] is JsonObject resObj)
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
                    resPlans.Add(new PreparedResourcePlan(r, null, r.Serializer!.Load(migrated)));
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
                        },
                        lazyCanonical);
                    resPlans.Add(new PreparedResourcePlan(r, decoded, null));
                }
            }
        }

        return new PreparedScenePlan(entityPlans, topoOrder, resPlans, under);
    }

    private static int[] ComputeTopologicalOrder(int[] parentIdx)
    {
        var count = parentIdx.Length;
        if (count == 0) return [];
        var children = new List<int>?[count];
        var ready = new PriorityQueue<int, int>();
        for (var i = 0; i < count; i++)
        {
            var p = parentIdx[i];
            if (p < 0)
            {
                ready.Enqueue(i, i);
            }
            else
            {
                (children[p] ??= []).Add(i);
            }
        }
        var order = new int[count];
        var k = 0;
        while (ready.Count > 0)
        {
            var u = ready.Dequeue();
            order[k++] = u;
            if (children[u] is { } kids)
            {
                for (var j = 0; j < kids.Count; j++)
                    ready.Enqueue(kids[j], kids[j]);
            }
        }
        return order;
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
        var plan = PrepareScenePlan(world, scene, mode, under);
        return MaterializeScenePlan(world, plan, mode);
    }

    // A level, like a Scene Instance, has local ids and leaves session resources alone.
    // Its roots must stay roots for physics, controllers and cameras.
    internal static IReadOnlyList<Entity> LoadLevel(World world, JsonObject scene)
    {
        var plan = PrepareScenePlan(world, scene, SceneLoadMode.Additive, null, replacingUnder: false, localScope: true);
        var spawned = new Entity[plan.Count];
        Array.Fill(spawned, Entity.None);
        try
        {
            MaterializeScenePlan(world, plan, SceneLoadMode.Additive, spawned);
            return Array.AsReadOnly(spawned);
        }
        catch
        {
            foreach (var entity in spawned)
                if (world.Alive(entity)) world.Despawn(entity);
            throw;
        }
    }

    private static IReadOnlyList<Entity> MaterializeScenePlan(World world, PreparedScenePlan plan, SceneLoadMode mode,
        Entity[]? spawned = null)
    {
        var under = plan.Under;
        // Phase 2: commit asset loads, then mutate World atomically.
        if (mode == SceneLoadMode.Replace)
        {
            SceneInstanceLedger.For(world).Clear();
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

        spawned ??= new Entity[plan.Count];
        for (var i = 0; i < plan.Count; i++)
        {
            var ep = plan.Entities[i];
            var inits = new List<ComponentInit>(ep.Now.Count);
            for (var j = 0; j < ep.Now.Count; j++)
            {
                var item = ep.Now[j];
                var c = item.Component;
                if (c.IsObject) inits.Add(c.Init(item.ObjectValue));
                else if (c.IsTag) inits.Add(c.Init());
                else inits.Add(c.Init(ValueCodec.MaterializeRecord(world, c.Schema, item.Decoded!, $"entities[{i}].components.{c.Id}")));
            }
            spawned[i] = world.Spawn([.. inits]);
        }

        for (var i = 0; i < plan.Count; i++)
        {
            var ep = plan.Entities[i];
            var hasChildOf = false;
            for (var j = 0; j < ep.Later.Count; j++)
            {
                var item = ep.Later[j];
                var c = item.Component;
                if (ReferenceEquals(c, CoreComponents.ChildOf)) hasChildOf = true;
                var mat = ValueCodec.MaterializeRecord(world, c.Schema, item.Decoded, $"entities[{i}].components.{c.Id}", spawned);
                world.Insert(spawned[i], c, mat);
            }
            if (under.HasValue && !hasChildOf)
            {
                world.Insert(spawned[i], CoreComponents.ChildOf.Init(("parent", under.Value)));
            }
        }

        if (under.HasValue)
        {
            var ledger = SceneInstanceLedger.For(world);
            var rootOwner = under.Value;
            var relPrefix = string.Empty;
            if (SceneInstanceLedger.TryGet(world, under.Value, out var ownerRec))
            {
                rootOwner = ownerRec.RootOwner;
                relPrefix = ownerRec.RelativePath + "/";
            }
            for (var i = 0; i < plan.Count; i++)
            {
                var localId = plan.Entities[i].LocalId;
                ledger.Set(spawned[i], new SceneMemberRecord(under.Value, rootOwner, relPrefix + localId, localId));
            }
        }

        foreach (var rp in plan.Resources)
        {
            var r = rp.Resource;
            if (r.IsObject) world.InsertObjectResource(r, rp.ObjectValue);
            else world.InsertResource(r, ValueCodec.MaterializeRecord(world, r.Schema, rp.Decoded!, $"resources.{r.Id}", spawned));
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
        var baseCompVals = TableOf(saved.Select(c => (c.Id, ValueCodec.SceneValueSchema(c.Schema, c.IsObject, inline))));
        var overridesSchema = SceneOverrides.JsonSchema(compVers, baseCompVals);
        var compVals = TableOf(saved.Select(c => (
            c.Id,
            ReferenceEquals(c, SceneComponents.SceneOverrides)
                ? (JsonObject)overridesSchema.DeepClone()
                : ValueCodec.SceneValueSchema(c.Schema, c.IsObject, inline))));
        var resVals = TableOf(cov.Resources.Select(r => (r.Id, ValueCodec.SceneValueSchema(r.Schema, r.IsObject, inline))));

        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = SceneDocument.CurrentFormat,
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["format"]),
            ["properties"] = new JsonObject
            {
                ["format"] = new JsonObject { ["const"] = SceneDocument.CurrentFormat },
                ["base"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^icicle\.scene:.+$" },
                ["components"] = compVers,
                ["resourceVersions"] = resVers,
                ["resources"] = resVals,
                ["overrides"] = overridesSchema,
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
