using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>What <see cref="SceneSpawn.Resolve"/> found for a Scene under an owner.</summary>
internal enum SceneSpawnStatus
{
    /// <summary>The plan is ready to materialize.</summary>
    Ready,
    /// <summary>A Scene Variant base, or a nested Scene the overrides fold into, is still loading.</summary>
    NotReady,
    /// <summary>The owner is inside an instance of this Scene, or of a Scene Variant built on it.</summary>
    InsideSameScene,
    /// <summary>The Scene's Variant chain holds the Scene of one of the owner's ancestors.</summary>
    AncestorInVariantChain,
}

/// <summary>The outcome of <see cref="SceneSpawn.Resolve"/>; <see cref="Plan"/> is set only when Ready.</summary>
internal sealed record SceneSpawnResolution(
    SceneSpawnStatus Status,
    PreparedScenePlan? Plan = null,
    IReadOnlySet<uint>? VariantChain = null);

/// <summary>
/// The one path from a Scene asset to spawned Entities, shared by Scene Instances, Sub-Scenes, Scene Transitions and
/// <see cref="SceneCodec.LoadScene(World, JsonObject, SceneLoadMode, Entity?)"/>: it resolves the Variant chain, refuses a
/// Scene that would contain itself, applies instance overrides, plans, materializes, and records each spawned Entity in the
/// <see cref="SceneInstanceLedger"/> and each Scene Instance spawn in <c>icicle.SpawnedScene</c>. Loaders keep their own
/// lifecycle and error policy.
/// </summary>
internal static class SceneSpawn
{
    private sealed class CounterBox
    {
        public uint Value;
    }

    private static readonly ConditionalWeakTable<World, CounterBox> SpawnCounters = new();

    /// <summary>The decoded document of Ready Scene asset <paramref name="scene"/>, or null.</summary>
    internal static JsonObject? Document(AssetStore assets, uint scene) => assets.GetData(scene) switch
    {
        JsonObject json => json,
        SceneDocument doc => doc.ToJson(),
        _ => null,
    };

    /// <summary>
    /// Plans Ready Scene asset <paramref name="scene"/>, with <paramref name="overrides"/>, under <paramref name="owner"/>
    /// without changing the World. A Scene Instance owner's plan replaces its previous children; any other owner gains
    /// children; no owner plans a level (local ids, roots stay roots, Resources left alone).
    /// Throws <see cref="SceneError"/> when the Scene, its Variant chain or the overrides are invalid.
    /// </summary>
    internal static SceneSpawnResolution Resolve(World world, uint scene, SceneOverrideSet? overrides, Entity? owner)
    {
        var assets = AssetStore.Of(world) ?? throw new SceneError("scene", "cannot spawn a Scene without an AssetStore");
        if (owner is { } o && IsInsideSameScene(world, o, scene))
            return new SceneSpawnResolution(SceneSpawnStatus.InsideSameScene);

        var raw = Document(assets, scene) ?? throw new SceneError("format", "decoded scene asset is invalid");
        var resolved = SceneCodec.ResolveSceneDocument(world, raw, scene);
        if (resolved.Status == SceneResolveStatus.NotReady)
            return new SceneSpawnResolution(SceneSpawnStatus.NotReady);
        var chain = resolved.VariantChainHandles;
        if (owner is { } a && HasAncestorIn(world, a, chain))
            return new SceneSpawnResolution(SceneSpawnStatus.AncestorInVariantChain, VariantChain: chain);

        JsonObject doc;
        try
        {
            doc = overrides is { IsEmpty: false }
                ? SceneOverrides.ApplyToDocument(world, resolved.Document!, overrides)
                : resolved.Document!;
        }
        catch (SceneNotReadyException)
        {
            return new SceneSpawnResolution(SceneSpawnStatus.NotReady);
        }
        var plan = owner is { } under
            ? SceneCodec.PrepareScenePlan(world, doc, SceneLoadMode.Additive, under, replacingUnder: HasSceneInstanceComponent(world, under))
            : SceneCodec.PrepareScenePlan(world, doc, SceneLoadMode.Additive, null, replacingUnder: false, localScope: true);
        return new SceneSpawnResolution(SceneSpawnStatus.Ready, plan, chain);
    }

    /// <summary>
    /// Spawns every Entity of <paramref name="plan"/> in file order, then sets cross-Entity references and Resources.
    /// A plan that replaces a Scene Instance's children first despawns them and records the new spawn in
    /// <c>icicle.SpawnedScene</c>. <paramref name="spawned"/>, when given, is filled as Entities appear so a caller can
    /// undo a partial spawn.
    /// </summary>
    internal static IReadOnlyList<Entity> Materialize(World world, PreparedScenePlan plan, Entity[]? spawned = null)
    {
        var under = plan.Under;
        if (plan.ReplacesUnder)
        {
            var instance = under!.Value;
            SceneCodec.DespawnChildren(world, instance);
            var counter = SpawnCounters.GetOrCreateValue(world);
            counter.Value++;
            Record(world, instance, counter.Value);
        }

        spawned ??= new Entity[plan.Count];
        var inits = new List<ComponentInit>();
        for (var i = 0; i < plan.Count; i++)
            spawned[i] = Spawn(world, plan.Entities[i], i, inits);
        SetReferences(world, plan, spawned, parented: false);

        if (under is { } owner)
        {
            var ledger = SceneInstanceLedger.For(world);
            var (rootOwner, relPrefix) = MemberScope(world, owner);
            for (var i = 0; i < plan.Count; i++)
            {
                var localId = plan.Entities[i].LocalId;
                ledger.Set(spawned[i], new SceneMemberRecord(owner, rootOwner, relPrefix + localId, localId));
            }
        }

        foreach (var rp in plan.Resources)
        {
            var r = rp.Resource;
            if (r.IsObject) world.InsertObjectResource(r, rp.ObjectValue);
            else world.InsertResource(r, ValueCodec.MaterializeRecord(world, r.Schema, rp.Decoded!, $"resources.{r.Id}", spawned));
        }

        // A nested Scene Instance spawns on the next Step, so an on-demand App is asked for one. A nested Sub-Scene
        // needs no request: World Streaming's update runs later in the Step that spawn systems and Update code run in.
        RequestStepFor(world, spawned, subScenes: false);
        return spawned;
    }

    /// <summary>
    /// Records that the spawn of Scene Instance <paramref name="instance"/> already shows its current Scene Overrides, which an
    /// edit wrote together with the subtree, so no respawn follows. An instance without a spawn record is left alone.
    /// </summary>
    internal static void KeepSpawn(World world, Entity instance)
    {
        if (!world.Alive(instance) || world.Get(instance, SceneComponents.SpawnedScene) is not { } prev) return;
        var overrideHash = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides)?.ContentHash ?? 0u;
        world.Insert(instance, SceneComponents.SpawnedScene.Init(("scene", (uint)prev["scene"]!), ("spawn", (uint)prev["spawn"]!), ("overrideHash", overrideHash)));
    }

    /// <summary>Records that Scene Instance <paramref name="instance"/> has no spawn of its current Scene and overrides, so it waits until either changes.</summary>
    internal static void RecordUnspawned(World world, Entity instance) => Record(world, instance, 0u);

    /// <summary>
    /// Despawns the Entities Scene Instance <paramref name="instance"/> spawned and drops its spawn record, for an edit that
    /// takes the Scene Instance away. Children it did not spawn stay: until its first spawn an Entity keeps its own.
    /// </summary>
    internal static void Unspawn(World world, Entity instance)
    {
        foreach (var child in world.Children(instance))
        {
            if (SceneInstanceLedger.TryGet(world, child, out var member) && member.DirectOwner == instance)
                world.Despawn(child);
        }
        world.Remove(instance, SceneComponents.SpawnedScene);
    }

    private static void Record(World world, Entity instance, uint spawn)
    {
        var scene = (uint)world.Get(instance, SceneComponents.SceneInstance)!["scene"]!;
        var overrideHash = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides)?.ContentHash ?? 0u;
        world.Insert(instance, SceneComponents.SpawnedScene.Init(("scene", scene), ("spawn", spawn), ("overrideHash", overrideHash)));
    }

    /// <summary>
    /// The Scene assets that <paramref name="events"/> (this Step's <c>icicle.AssetEvent</c> messages) renewed: every
    /// <c>icicle.scene</c> that loaded or reloaded, plus every Scene Variant whose <c>base</c> chain reaches one of them.
    /// Null when no Scene changed.
    /// </summary>
    internal static IReadOnlySet<uint>? Renewed(AssetStore assets, IEnumerable<Dictionary<string, object?>> events)
    {
        HashSet<uint>? renewed = null;
        foreach (var ev in events)
        {
            if (ev["event"] is not ("loaded" or "reloaded")) continue;
            var handle = (uint)ev["asset"]!;
            if (string.Equals(assets.GetKind(handle), SceneComponents.SceneAssetKind.Id, StringComparison.Ordinal))
                (renewed ??= []).Add(handle);
        }
        if (renewed is null) return null;

        var scenes = assets.GetEntries(SceneComponents.SceneAssetKind.Id);
        for (var added = true; added;)
        {
            added = false;
            foreach (var scene in scenes)
            {
                if (renewed.Contains(scene.Handle)) continue;
                uint? baseHandle;
                try
                {
                    baseHandle = BaseOf(assets, scene.Handle);
                }
                catch (SceneError)
                {
                    // A malformed base renews nothing; spawning that Scene Variant reports the error.
                    continue;
                }
                if (baseHandle is not { } b || !renewed.Contains(b)) continue;
                renewed.Add(scene.Handle);
                added = true;
            }
        }
        return renewed;
    }

    /// <summary>True when <paramref name="owner"/> sits inside an instance or active Sub-Scene of <paramref name="scene"/>, or of a Scene Variant built on it.</summary>
    internal static bool IsInsideSameScene(World world, Entity owner, uint scene)
    {
        if (scene == 0u) return false;
        var assets = AssetStore.Of(world);
        var streaming = StreamingOf(world);
        var cur = ValueCodec.TryGetParent(world, owner);
        while (cur.HasValue && world.Alive(cur.Value))
        {
            var parentSi = world.Get(cur.Value, SceneComponents.SceneInstance);
            if (parentSi is not null && Extends(assets, (uint)parentSi["scene"]!, scene))
                return true;
            if (streaming is not null &&
                streaming.Tracked.TryGetValue(cur.Value, out var parentSub) &&
                parentSub.IsActive)
            {
                if (Extends(assets, parentSub.SceneHandle, scene)) return true;
                if (parentSub.VariantChainHandles is { } chain && chain.Contains(scene)) return true;
            }
            cur = ValueCodec.TryGetParent(world, cur.Value);
        }
        return false;
    }

    private static bool HasAncestorIn(World world, Entity owner, IReadOnlySet<uint>? chain)
    {
        if (chain is not { Count: > 0 }) return false;
        var streaming = StreamingOf(world);
        var cur = ValueCodec.TryGetParent(world, owner);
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
                parentSub.IsActive &&
                parentSub.SceneHandle != 0u &&
                chain.Contains(parentSub.SceneHandle))
            {
                return true;
            }
            cur = ValueCodec.TryGetParent(world, cur.Value);
        }
        return false;
    }

    /// <summary>True when <paramref name="ancestorScene"/> is <paramref name="candidate"/> or a Scene Variant whose base chain reaches it.</summary>
    private static bool Extends(AssetStore? assets, uint ancestorScene, uint candidate)
    {
        if (ancestorScene == 0u || candidate == 0u) return false;
        if (ancestorScene == candidate) return true;
        if (assets is null) return false;

        var cur = ancestorScene;
        HashSet<uint>? visited = null;
        for (var depth = 0; depth <= SceneCodec.MaxVariantDepth; depth++)
        {
            if (BaseOf(assets, cur) is not { } next) return false;
            if (next == candidate) return true;
            if (!(visited ??= [cur]).Add(next)) return false;
            cur = next;
        }
        return false;
    }

    /// <summary>
    /// The tracked handle of Ready Scene <paramref name="scene"/>'s Variant base, or null.
    /// Throws <see cref="SceneError"/> when its <c>base</c> is not an Asset Reference.
    /// </summary>
    private static uint? BaseOf(AssetStore assets, uint scene)
    {
        var baseRef = assets.GetData(scene) switch
        {
            JsonObject raw => JsonSchemaValidator.TryGetString(raw["base"], out var b) ? b : null,
            SceneDocument doc => doc.Base,
            _ => null,
        };
        if (string.IsNullOrEmpty(baseRef)) return null;
        string kind;
        try
        {
            (kind, _) = AssetReference.Parse(baseRef);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new SceneError("base", ex.Message);
        }
        if (!string.Equals(kind, SceneComponents.SceneAssetKind.Id, StringComparison.Ordinal)) return null;
        return assets.Lookup(baseRef) is { } handle and not 0u ? handle : null;
    }

    private static WorldStreamingRuntime? StreamingOf(World world) =>
        world.Registry.GetEntry(ResourceDefinition.Kind, WorldStreamingResources.Runtime.Id) is not null
            ? world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime)
            : null;

    private static bool HasSceneInstanceComponent(World world, Entity e) =>
        world.TryLocate(e, out var arch, out _, out _) && arch.Has(SceneComponents.SceneInstance);

    private static (Entity RootOwner, string RelPrefix) MemberScope(World world, Entity owner) =>
        SceneInstanceLedger.TryGet(world, owner, out var rec)
            ? (rec.RootOwner, rec.RelativePath + "/")
            : (owner, string.Empty);

    private static Entity Spawn(World world, PreparedEntityPlan ep, int index, List<ComponentInit> inits)
    {
        inits.Clear();
        for (var j = 0; j < ep.Now.Count; j++)
        {
            var item = ep.Now[j];
            var c = item.Component;
            if (c.IsObject) inits.Add(c.Init(item.ObjectValue));
            else if (c.IsTag) inits.Add(c.Init());
            else inits.Add(c.Init(ValueCodec.MaterializeRecord(world, c.Schema, item.Decoded!, $"entities[{index}].components.{c.Id}")));
        }
        return world.Spawn(CollectionsMarshal.AsSpan(inits));
    }

    /// <summary>Inserts every Entity's cross-Entity components; unless already <paramref name="parented"/>, a root goes under the plan's owner.</summary>
    private static void SetReferences(World world, PreparedScenePlan plan, Entity[] spawned, bool parented)
    {
        for (var i = 0; i < plan.Count; i++)
        {
            var hasChildOf = false;
            foreach (var item in plan.Entities[i].Later)
            {
                var c = item.Component;
                if (ReferenceEquals(c, CoreComponents.ChildOf))
                {
                    hasChildOf = true;
                    if (parented) continue;
                }
                world.Insert(spawned[i], c, ValueCodec.MaterializeRecord(world, c.Schema, item.Decoded, $"entities[{i}].components.{c.Id}", spawned));
            }
            if (!parented && !hasChildOf && plan.Under is { } under)
                world.Insert(spawned[i], CoreComponents.ChildOf.Init(("parent", under)));
        }
    }

    private static void RequestStepFor(World world, IReadOnlyList<Entity> spawned, bool subScenes)
    {
        foreach (var e in spawned)
        {
            if (!world.TryLocate(e, out var arch, out _, out _)) continue;
            if (!arch.Has(SceneComponents.SceneInstance) && !(subScenes && arch.Has(WorldStreamingComponents.SubScene))) continue;
            world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            return;
        }
    }

    /// <summary>
    /// A Scene plan under a Sub-Scene spawned a few Entities per Step, parent before child: each Entity is parented and recorded
    /// in the <see cref="SceneInstanceLedger"/> as it spawns; cross-Entity references are set once every Entity exists.
    /// </summary>
    internal sealed class Job
    {
        private readonly PreparedScenePlan _plan;
        private readonly Entity[] _spawned;
        private readonly Entity _owner;
        private readonly Entity _rootOwner;
        private readonly string _relPrefix;
        private readonly List<ComponentInit> _inits = [];

        internal Job(World world, PreparedScenePlan plan)
        {
            _plan = plan;
            _spawned = new Entity[plan.Count];
            _owner = plan.Under ?? throw new ArgumentException("A staged spawn needs an owner.", nameof(plan));
            (_rootOwner, _relPrefix) = MemberScope(world, _owner);
        }

        public int SpawnedCount { get; private set; }

        /// <summary>Spawns the next Entity; false once every Entity exists. <paramref name="parent"/> is the owner for a root.</summary>
        public bool SpawnNext(World world, out Entity entity, out Entity parent)
        {
            if (SpawnedCount >= _plan.Count)
            {
                entity = parent = Entity.None;
                return false;
            }
            var i = _plan.TopologicalOrder[SpawnedCount++];
            var ep = _plan.Entities[i];
            entity = Spawn(world, ep, i, _inits);
            _spawned[i] = entity;
            parent = ep.ParentIndex < 0 ? _owner : _spawned[ep.ParentIndex];
            world.Insert(entity, CoreComponents.ChildOf.Init(("parent", parent)));
            SceneInstanceLedger.For(world).Set(entity, new SceneMemberRecord(_owner, _rootOwner, _relPrefix + ep.LocalId, ep.LocalId));
            return true;
        }

        /// <summary>
        /// Once every Entity exists, sets cross-Entity references and returns true. A nested Scene Instance or Sub-Scene waits
        /// for the next Step, so an on-demand App is asked for one.
        /// </summary>
        public bool Finish(World world)
        {
            if (SpawnedCount < _plan.Count) return false;
            SetReferences(world, _plan, _spawned, parented: true);
            RequestStepFor(world, _spawned, subScenes: true);
            return true;
        }
    }
}
