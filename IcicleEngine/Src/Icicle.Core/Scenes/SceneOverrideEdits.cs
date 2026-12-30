using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// The World-level operations on a Scene Instance's Scene Overrides. <see cref="Inspect"/>, <see cref="Revert"/>,
/// <see cref="SetStructural"/> and <see cref="ApplyToSourceAsync"/> take the instance root or any member;
/// <see cref="RecordMemberEdit"/> records what the World Op Batch executor wrote to a member. Revert and SetStructural
/// are atomic and return the World Ops that undo them.
/// </summary>
public static partial class SceneOverrides
{
    /// <summary>A Component value an edit replaced on <see cref="Entity"/>; <see cref="Had"/> is false when it was absent.</summary>
    private readonly record struct PriorComponent(Entity Entity, ComponentDefinition Component, bool Had, object? Raw);

    /// <summary>
    /// The outcome of an edit: whether it <see cref="Changed"/> anything, the <see cref="Overrides"/> it left on
    /// <see cref="Instance"/>, and the <see cref="Inverse"/> ops that undo it.
    /// </summary>
    internal sealed record EditResult(Entity Instance, bool Changed, SceneOverrideSet Overrides, JsonArray Inverse);

    /// <summary>The Scene Overrides of <see cref="Instance"/> in canonical form, with the targets its Scene no longer has.</summary>
    internal sealed record Inspection(Entity Instance, uint Scene, SceneOverrideSet Overrides, IReadOnlyList<string> StaleTargets);

    /// <summary>
    /// What <see cref="ApplyToSourceAsync"/> wrote: the source file, its asset reference, whether overrides are left, and
    /// the Change Feed cursor right after it.
    /// </summary>
    internal sealed record SourceApply(Entity Instance, string Path, string Ref, bool Applied, bool HasOverrides, string Cursor);

    /// <summary>
    /// A structural edit: either the whole <see cref="Overrides"/> set, or changes to the removed and added Entities
    /// (whole lists first, then single removals, restores and additions).
    /// </summary>
    internal sealed record StructuralEdit(
        SceneOverrideSet? Overrides = null,
        IReadOnlyList<string>? RemovedEntities = null,
        IReadOnlyList<SceneAddedEntity>? AddedEntities = null,
        string? RemoveEntity = null,
        string? RestoreEntity = null,
        SceneAddedEntity? AddEntity = null,
        string? RemoveAddedEntity = null)
    {
        internal bool IsEmpty =>
            Overrides is null && RemovedEntities is null && AddedEntities is null &&
            RemoveEntity is null && RestoreEntity is null && AddEntity is null && RemoveAddedEntity is null;
    }

    /// <summary>The Scene Overrides of the Scene Instance covering <paramref name="entity"/>, with stale targets.</summary>
    internal static Inspection Inspect(World world, Entity entity)
    {
        var (instance, _) = RequireInstance(world, entity);
        var scene = SceneOf(world, instance);
        var ov = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
        if (ov is not { IsEmpty: false }) return new Inspection(instance, scene, SceneOverrideSet.Empty, []);
        ov = Resolving(() => Canonicalize(world, ov, "overrides"));
        return new Inspection(instance, scene, ov, ov.IsEmpty ? [] : Resolving(() => FindStaleTargets(world, instance, ov)));
    }

    /// <summary>
    /// Reverts the overrides matching <paramref name="target"/> (default: the member <paramref name="entity"/> is),
    /// <paramref name="component"/> and <paramref name="field"/>, or all of them. Component-only reverts restore the
    /// members in place; anything touching removed, added or nested Scene Instance Entities respawns the instance.
    /// </summary>
    internal static EditResult Revert(World world, Entity entity, string? target, string? component, string? field)
    {
        var (instance, member) = RequireInstance(world, entity);
        target ??= member?.RelativePath;
        if (field is not null && component is null)
            throw IcicleError.InvalidParams("field", "requires \"component\"");
        if (component is not null && target is null)
            throw IcicleError.InvalidParams("component", "requires \"target\" or a derived member \"entity\"");
        var compById = BuildComponentMap(world.Registry);
        if (field is not null && compById.TryGetValue(component!, out var whole) && whole.IsObject)
            throw IcicleError.InvalidParams("field", $"\"{component}\" is an Object Component, which an override replaces whole; revert it without \"field\"");

        var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
        if (priorOv is null || priorOv.IsEmpty) return new EditResult(instance, false, SceneOverrideSet.Empty, []);

        var paths = ScenePathMap.Of(world, instance);
        var (extracted, remaining) = Resolving(() => SplitOverrides(priorOv, target, component, field, paths));
        if (extracted.IsEmpty) return new EditResult(instance, false, priorOv, []);

        var inPlace = InPlaceTargets(world, instance, extracted);
        if (inPlace is null)
        {
            return new EditResult(instance, true, remaining, ApplyStructural(world, instance, remaining));
        }

        // Plan every target and check RequiredBy constraints before changing anything.
        var plan = new List<(Entity Entity, SceneMemberRecord Rec, List<ComponentDefinition> Comps, JsonObject Left)>();
        foreach (var (relPath, targetEnt, rec, exOv) in inPlace)
        {
            // What the Entity spawns with once only the remaining overrides are left.
            var left = Resolving(() =>
            {
                var listed = (JsonObject)(paths.Find(relPath)?.Components.DeepClone() ?? new JsonObject());
                remaining.Entities.GetValueOrDefault(relPath)?.Migrated(compById, remaining.Versions)
                    .ApplyTo(listed, compById, world, $"overrides.entities.{relPath}");
                return listed;
            });
            foreach (var id in SceneEntityOverride.Implied(compById, left.Select(static kv => kv.Key))) left[id] = new JsonObject();

            var comps = exOv.Set.Keys.Concat(exOv.Add.Keys).Concat(exOv.Remove).Order(StringComparer.Ordinal).Distinct()
                .Where(compById.ContainsKey).Select(id => compById[id]).ToList();
            ValidateRemoveRequired(world, targetEnt, [.. comps.Where(c => !left.ContainsKey(c.Id))], "component");
            plan.Add((targetEnt, rec, comps, left));
        }

        var snapshot = new EditSnapshot(world);
        var touchedMembers = new List<SceneMemberRecord>(plan.Count);
        try
        {
            var inverse = WorldOpBatch.InverseOf(world, [.. plan.Select(static p => (p.Entity, (IReadOnlyCollection<ComponentDefinition>)p.Comps))], () =>
            {
                foreach (var (targetEnt, rec, comps, left) in plan)
                {
                    snapshot.CaptureOwners(rec);
                    foreach (var c in comps) snapshot.Capture(targetEnt, c);
                    world.RemoveUnrequired(targetEnt, [.. comps.Where(c => !left.ContainsKey(c.Id))]);
                    foreach (var c in comps.Where(c => left.ContainsKey(c.Id)))
                        RestoreDerivedComponentInPlace(world, targetEnt, rec, c, left[c.Id], $"entities.{rec.RelativePath}.{c.Id}");
                    touchedMembers.Add(rec);
                }
                ApplyUpdatedOverrideSetToRoot(world, paths, instance, touchedMembers, remaining);
            });
            return new EditResult(instance, true, remaining, inverse);
        }
        catch (Exception ex)
        {
            RollBack(snapshot, ex);
            throw;
        }
    }

    /// <summary>
    /// Applies a structural edit to the Scene Overrides of the Scene Instance covering <paramref name="entity"/> and
    /// respawns it. The new set is validated against the instance's Scene before anything changes.
    /// </summary>
    internal static EditResult SetStructural(World world, Entity entity, StructuralEdit edit)
    {
        var (instance, _) = RequireInstance(world, entity);
        if (edit.IsEmpty)
            throw IcicleError.InvalidParams("", "specify at least one override edit parameter");

        var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
        var assets = AssetStore.Of(world);

        SceneOverrideSet candidate;
        try
        {
            candidate = edit.Overrides ?? Edited(world, instance, priorOv ?? SceneOverrideSet.Empty, edit, assets);
            candidate = Canonicalize(world, candidate, "overrides");

            // Plan the instance with the new overrides before changing the World.
            var sceneHandle = SceneOf(world, instance);
            if (sceneHandle != 0u && assets is not null && assets.GetState(new AssetHandle(sceneHandle)) == AssetState.Ready && !candidate.IsEmpty)
            {
                var resolved = SceneSpawn.Resolve(world, sceneHandle, candidate, instance);
                // An instance inside its own Scene never spawns, yet its overrides must still apply to that Scene.
                if (resolved.Status is SceneSpawnStatus.InsideSameScene or SceneSpawnStatus.AncestorInVariantChain)
                    _ = SceneSpawn.Resolve(world, sceneHandle, candidate, owner: null);
            }
        }
        catch (SceneError ex)
        {
            throw ex.ToInvalidParams();
        }
        catch (SceneNotReadyException ex)
        {
            throw NotReady(ex);
        }

        return new EditResult(instance, true, candidate, ApplyStructural(world, instance, candidate));
    }

    /// <summary>
    /// Merges the overrides matching <paramref name="target"/> (default: the member <paramref name="entity"/> is) and
    /// <paramref name="component"/> into the instance's writable source <c>.scene</c> file, keeping its Asset Id and folding
    /// into <c>overrides</c> for a Scene Variant. The written file is the commit point: after it the call ignores
    /// cancellation, and the reloaded Scene is committed before the applied overrides are cleared, so edits made before
    /// the next Step diff against the new Scene. The overrides are cleared even when the reload fails, which then throws
    /// BadState. Every error after the write carries <c>data.file</c> and <c>data.written</c>. After each await it touches
    /// the World and Assets only between Steps of
    /// <paramref name="ctx"/>'s App, checking first that the instance is still there.
    /// </summary>
    internal static async Task<SourceApply> ApplyToSourceAsync(InspectionContext ctx, Entity entity, string? target, string? component)
    {
        var world = ctx.App.World;
        var assets = ctx.App.Assets;
        var cancellationToken = ctx.Connection.CancellationToken;
        var (instance, member) = RequireInstance(world, entity);
        target ??= member?.RelativePath;
        if (component is not null && target is null)
            throw IcicleError.InvalidParams("component", "requires \"target\" or a derived member \"entity\"");

        var sceneHandle = SceneOf(world, instance);
        if (sceneHandle == 0u)
            throw new IcicleError(IcicleErrorCodes.BadState, $"Scene Instance {instance} has no Scene.");

        var info = assets.GetInfo(sceneHandle)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Scene handle {sceneHandle} is unknown.");
        if (info.State != AssetState.Ready)
            throw new IcicleError(IcicleErrorCodes.BadState, $"Scene \"{info.Ref}\" is not ready ({info.State.ToWireName()}).");

        if (info.Path.StartsWith('#'))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot apply overrides to anonymous Scene \"{info.Ref}\".", path: "entity");

        var (fileTarget, subName) = AssetReference.SplitName(info.Path);
        if (subName.Length > 0)
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot apply overrides to imported sub-asset Scene \"{info.Ref}\".", path: "entity");

        string filePath;
        try { filePath = assets.ResolveFilePath(fileTarget); }
        catch (Exception ex) { throw new IcicleError(IcicleErrorCodes.BadState, ex.Message, path: "entity"); }

        var foundSrc = assets.FindSource(filePath);
        if (foundSrc is null || !foundSrc.Value.Source.CanWrite || foundSrc.Value.Source.IsBaked)
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Source Scene \"{filePath}\" is read-only.", path: "entity");

        var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
        string Cursor() => ChangeFeed.For(world).Cursor;
        if (priorOv is null || priorOv.IsEmpty) return new SourceApply(instance, filePath, info.Ref, false, false, Cursor());

        var (toApply, _) = Resolving(() => SplitOverrides(priorOv, target, component, field: null, ScenePathMap.Of(world, instance)));
        if (toApply.IsEmpty) return new SourceApply(instance, filePath, info.Ref, false, true, Cursor());

        var sourceBytes = await assets.ReadFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        var sourceText = Encoding.UTF8.GetString(sourceBytes);

        var toml = ctx.BetweenSteps(() =>
        {
            RequireInstance(world, instance);
            var updatedSourceDoc = Resolving(() => ApplyToSourceDocument(world, SceneCodec.ParseRaw(sourceText), toApply));
            return SceneCodec.SceneText(updatedSourceDoc, world.Registry);
        });
        // The reload decodes the file with ParseRaw, so text that would fail there is never written.
        _ = SceneCodec.ParseRaw(toml);
        await assets.WriteFileAsync(filePath, Encoding.UTF8.GetBytes(toml), cancellationToken: cancellationToken).ConfigureAwait(false);

        // The written file is the commit point: from here the reload runs to its end even when the call is canceled,
        // and every error tells the caller that the file changed.
        try
        {
            await assets.SettledAsync().ConfigureAwait(false);
            return AfterWrite(ctx, () =>
            {
                RequireInstance(world, instance);
                var eventWriter = world.Registry.GetEntry(MessageDefinition.Kind, CoreMessages.AssetEvent.Id) is not null
                    ? new MessageWriter((m, words) => world.Messages.WriteWords(m, words), CoreMessages.AssetEvent)
                    : null;
                assets.ApplyPending(eventWriter);

                // The file holds the applied overrides whether or not its reload worked; edits made since the split stay.
                var live = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides) ?? SceneOverrideSet.Empty;
                var remaining = Unwritten(live, toApply, BuildComponentMap(world.Registry));
                if (remaining.IsEmpty)
                    world.Remove(instance, SceneComponents.SceneOverrides);
                else
                    world.Insert(instance, SceneComponents.SceneOverrides.Init(remaining));
                SceneSpawn.KeepSpawn(world, instance);

                var reloaded = assets.GetInfo(sceneHandle)!;
                if (reloaded.State != AssetState.Ready)
                {
                    throw new IcicleError(
                        IcicleErrorCodes.BadState,
                        $"Reloading {info.Ref} failed: {reloaded.Error ?? reloaded.State.ToWireName()}; its applied overrides are now in the file.");
                }
                return new SourceApply(instance, filePath, info.Ref, true, !remaining.IsEmpty, Cursor());
            });
        }
        catch (Exception ex)
        {
            throw Written(filePath, ex);
        }
    }

    /// <summary>
    /// Runs <paramref name="section"/> between Steps, like <see cref="InspectionContext.BetweenSteps{T}(Func{T})"/>, but
    /// says that the reload did not apply once the App's disposal began.
    /// </summary>
    private static T AfterWrite<T>(InspectionContext ctx, Func<T> section)
        => ctx.TryBetweenSteps(section, out var result)
            ? result
            : throw new IcicleError(IcicleErrorCodes.BadState, "The App closed before the reload applied.");

    /// <summary>
    /// <paramref name="error"/>, raised after <paramref name="file"/> was written, saying so in its message and with
    /// <c>data.file</c> and <c>data.written</c>; any other exception becomes a method failure.
    /// </summary>
    private static IcicleError Written(string file, Exception error)
    {
        var known = error as IcicleError;
        var data = known?.Data is { } d ? (JsonObject)d.DeepClone() : new JsonObject();
        data["file"] = file;
        data["written"] = true;
        var message = $"Wrote {file}, but: {error.Message}";
        return known is null
            ? new IcicleError(IcicleErrorCodes.MethodFailed, message, data, innerException: error)
            : new IcicleError(known.Code, message, data, known.Hint, known.Path, known.Candidates, known.JsonRpcCode, error);
    }

    /// <summary>
    /// <paramref name="live"/> without what <paramref name="written"/> holds unchanged: per field of a set Component, per
    /// added or removed Component, and whole removed and added Entities. An Object Component, or an added Component or
    /// Entity, that was edited since stays whole.
    /// </summary>
    private static SceneOverrideSet Unwritten(
        SceneOverrideSet live, SceneOverrideSet written, IReadOnlyDictionary<string, ComponentDefinition> compById)
    {
        Dictionary<string, JsonNode?> ChangedSets(IReadOnlyDictionary<string, JsonNode?> now, IReadOnlyDictionary<string, JsonNode?> then)
        {
            var left = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var (cid, value) in now)
            {
                if (!then.TryGetValue(cid, out var was))
                {
                    left[cid] = value;
                }
                else if (value is JsonObject fields && was is JsonObject wasFields && compById.TryGetValue(cid, out var c) && !c.IsObject)
                {
                    var changed = new JsonObject(fields
                        .Where(f => !wasFields.TryGetPropertyValue(f.Key, out var w) || !JsonNode.DeepEquals(f.Value, w))
                        .Select(static f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
                    if (changed.Count > 0) left[cid] = changed;
                }
                else if (!JsonNode.DeepEquals(value, was))
                {
                    left[cid] = value;
                }
            }
            return left;
        }

        static Dictionary<string, JsonNode?> ChangedAdds(IReadOnlyDictionary<string, JsonNode?> now, IReadOnlyDictionary<string, JsonNode?> then) =>
            now.Where(kv => !then.TryGetValue(kv.Key, out var was) || !JsonNode.DeepEquals(kv.Value, was))
                .ToDictionary(StringComparer.Ordinal);

        var entities = new Dictionary<string, SceneEntityOverride>(StringComparer.Ordinal);
        foreach (var (path, ov) in live.Entities)
        {
            entities[path] = written.Entities.TryGetValue(path, out var was)
                ? new SceneEntityOverride(ChangedSets(ov.Set, was.Set), ChangedAdds(ov.Add, was.Add), [.. ov.Remove.Except(was.Remove, StringComparer.Ordinal)])
                : ov;
        }
        return new SceneOverrideSet(
            live.Versions,
            entities,
            [.. live.RemovedEntities.Except(written.RemovedEntities, StringComparer.Ordinal)],
            [.. live.AddedEntities.Where(a => !written.AddedEntities.Any(w => JsonNode.DeepEquals(a.ToJson(), w.ToJson())))]);
    }

    /// <summary>
    /// The Scene Instance whose Scene Overrides cover <paramref name="entity"/>: its root owner when it is a member,
    /// else <paramref name="entity"/> itself when it is a Scene Instance. Sub-Scenes and their subtrees have none.
    /// </summary>
    private static (Entity Instance, SceneMemberRecord? Member) RequireInstance(World world, Entity entity)
    {
        const string path = "entity";
        if (OverridableMember(world, entity, path) is { } member)
            return (member.RootOwner, member);
        if (world.TryLocate(entity, out var arch, out _, out _) && arch.Has(SceneComponents.SceneInstance))
            return (entity, null);
        if (ValueCodec.IsSceneInstance(world, entity))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Entity {entity} is a Sub-Scene and does not support Scene Overrides.", path: path);
        throw IcicleError.InvalidParams(path, $"Entity {entity} is neither a Scene Instance nor inside a Scene Instance subtree");
    }

    /// <summary>
    /// Returns the ledger record of <paramref name="target"/> when it is a Scene Instance member whose edits can be
    /// recorded as Scene Overrides, or <see langword="null"/> when it is outside every Scene Instance.
    /// Throws for Sub-Scene members and for members without a stable Scene Id path.
    /// </summary>
    internal static SceneMemberRecord? RequireDerivedMember(World world, Entity target, string path)
    {
        if (!ValueCodec.IsInsideSceneInstance(world, target)) return null;
        var member = OverridableMember(world, target, path);
        if (member is null || !IsValidRelativePath(member.Value.RelativePath))
        {
            throw IcicleError.InvalidParams(
                path,
                $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
        }
        return member;
    }

    /// <summary>
    /// The ledger record of <paramref name="entity"/>, or null when it has none. Throws Forbidden when an owner up its
    /// chain is not a Scene Instance (a Sub-Scene subtree has no Scene Overrides).
    /// </summary>
    private static SceneMemberRecord? OverridableMember(World world, Entity entity, string path)
    {
        if (!SceneInstanceLedger.TryGet(world, entity, out var member)) return null;
        if (!HasSceneInstanceOwnerChain(world, member))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot edit Entity {entity} inside a Sub-Scene subtree.", path: path);
        return member;
    }

    /// <summary>Returns true iff every owner along <paramref name="member"/>'s ledger chain carries <c>icicle.SceneInstance</c> (excluding <c>icicle.SubScene</c>).</summary>
    private static bool HasSceneInstanceOwnerChain(World world, SceneMemberRecord member)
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

    private static uint SceneOf(World world, Entity instance) =>
        world.Get(instance, SceneComponents.SceneInstance) is { } si ? (uint)si["scene"]! : 0u;

    /// <summary>The live members whose extracted overrides can be reverted in place, or null when the revert is structural.</summary>
    private static List<(string RelPath, Entity Entity, SceneMemberRecord Rec, SceneEntityOverride ExtractedOv)>? InPlaceTargets(
        World world, Entity instance, SceneOverrideSet extracted)
    {
        if (extracted.RemovedEntities.Count > 0 || extracted.AddedEntities.Count > 0 || extracted.Entities.Count == 0) return null;
        var ledger = SceneInstanceLedger.For(world);
        var targets = new List<(string, Entity, SceneMemberRecord, SceneEntityOverride)>();
        foreach (var (relPath, exOv) in extracted.Entities)
        {
            if (exOv.Set.ContainsKey(SceneComponents.SceneInstance.Id) ||
                exOv.Add.ContainsKey(SceneComponents.SceneInstance.Id) ||
                exOv.Remove.Contains(SceneComponents.SceneInstance.Id, StringComparer.Ordinal))
            {
                return null;
            }
            var found = ledger.FindMember(world, instance, relPath);
            if (!found.HasValue || !SceneInstanceLedger.TryGet(world, found.Value, out var rec)) return null;
            targets.Add((relPath, found.Value, rec, exOv));
        }
        return targets;
    }

    /// <summary><paramref name="prior"/> with the removed and added Entity changes of <paramref name="edit"/>.</summary>
    private static SceneOverrideSet Edited(World world, Entity instance, SceneOverrideSet prior, StructuralEdit edit, AssetStore? assets)
    {
        var compById = BuildComponentMap(world.Registry);
        var versions = new Dictionary<string, int>(prior.Versions, StringComparer.Ordinal);
        var removed = new SortedSet<string>(prior.RemovedEntities, StringComparer.Ordinal);
        var added = new List<SceneAddedEntity>(prior.AddedEntities);

        void AddVersions(SceneAddedEntity ae)
        {
            foreach (var (cid, _) in ae.Components)
            {
                if (!versions.ContainsKey(cid) && compById.TryGetValue(cid, out var c))
                    versions[cid] = c.Version;
            }
        }

        if (edit.RemovedEntities is { } removedList)
        {
            removed.Clear();
            for (var i = 0; i < removedList.Count; i++)
            {
                if (!IsValidRelativePath(removedList[i]))
                    throw new SceneError($"removedEntities[{i}]", "must be a stable relative Scene Id path");
                removed.Add(removedList[i]);
            }
        }

        if (edit.AddedEntities is { } addedList)
        {
            added.Clear();
            foreach (var ae in addedList)
            {
                AddVersions(ae);
                added.Add(ae);
            }
        }

        if (edit.RemoveEntity is { } removeEntity)
        {
            if (!IsValidRelativePath(removeEntity))
                throw new SceneError("removeEntity", $"\"{removeEntity}\" must be a stable relative Scene Id path");
            // A Ready Scene must have the Entity to remove.
            var sh = SceneOf(world, instance);
            if (sh != 0u && assets?.GetState(new AssetHandle(sh)) == AssetState.Ready && !removed.Contains(removeEntity))
            {
                if (ScenePathMap.Of(world, instance).Find(removeEntity) is not { InBase: true })
                    throw new SceneError("removeEntity", $"target \"{removeEntity}\" does not exist in this Scene Instance");
            }
            removed.Add(removeEntity);
        }

        if (edit.RestoreEntity is { } restoreEntity)
        {
            if (!IsValidRelativePath(restoreEntity))
                throw new SceneError("restoreEntity", $"\"{restoreEntity}\" must be a stable relative Scene Id path");
            removed.Remove(restoreEntity);
        }

        if (edit.RemoveAddedEntity is { } removeAdded)
            added.RemoveAll(a => string.Equals(a.Id, removeAdded, StringComparison.Ordinal));

        if (edit.AddEntity is { } addEntity)
        {
            AddVersions(addEntity);
            added.Add(addEntity);
        }

        return new SceneOverrideSet(versions, new Dictionary<string, SceneEntityOverride>(prior.Entities, StringComparer.Ordinal), [.. removed], added);
    }

    /// <summary>Replaces the instance's Scene Overrides with <paramref name="next"/>, respawns it and returns the inverse ops; restores everything when that fails.</summary>
    private static JsonArray ApplyStructural(World world, Entity instance, SceneOverrideSet next)
    {
        var snapshot = new EditSnapshot(world);
        snapshot.CaptureInstance(instance);
        var prevSpawned = world.Get(instance, SceneComponents.SpawnedScene);
        var wasSpawned = prevSpawned is not null && (uint)prevSpawned["spawn"]! != 0u;

        try
        {
            return WorldOpBatch.InverseOf(world, [(instance, [SceneComponents.SceneOverrides])], () =>
            {
                if (next.IsEmpty)
                    world.Remove(instance, SceneComponents.SceneOverrides);
                else
                    world.Insert(instance, SceneComponents.SceneOverrides.Init(next));
                if (!SceneCodec.TryRespawnSceneInstance(world, instance, allowInitialSpawn: prevSpawned is not null) && wasSpawned)
                    SceneSpawn.KeepSpawn(world, instance);
            });
        }
        catch (Exception ex)
        {
            RollBack(snapshot, ex, respawning: true);
            throw;
        }
    }

    /// <summary>
    /// Restores <paramref name="snapshot"/> after <paramref name="failure"/> and throws the error to report: a SceneError
    /// as invalid params, or <see cref="IcicleErrorCodes.BadState"/> with both messages, naming the instance left unspawned,
    /// when the restore could not respawn it.
    /// </summary>
    private static void RollBack(EditSnapshot snapshot, Exception failure, bool respawning = false)
    {
        if (snapshot.Restore(respawning) is { } unspawned)
        {
            throw IcicleError.LeftUnspawned("The Scene Overrides edit", "respawn its Scene Instance as before", failure, unspawned);
        }
        if (failure is SceneError scene) throw scene.ToInvalidParams();
        if (failure is SceneNotReadyException notReady) throw NotReady(notReady);
    }

    /// <summary>
    /// Runs <paramref name="lookup"/> for an edit, reporting a Scene it cannot resolve through as invalid params and one
    /// that is still loading as bad state.
    /// </summary>
    private static T Resolving<T>(Func<T> lookup)
    {
        try { return lookup(); }
        catch (SceneError ex) { throw ex.ToInvalidParams(); }
        catch (SceneNotReadyException ex) { throw NotReady(ex); }
    }

    private static IcicleError NotReady(SceneNotReadyException ex) => new(IcicleErrorCodes.BadState, ex.Message, innerException: ex);

    /// <summary>
    /// A Scene Instance that <see cref="EditSnapshot.Restore"/> could not respawn from its restored overrides, and why
    /// (<see cref="Error"/> is the exception, when it threw). It is left unspawned, retried whenever a Scene loads.
    /// </summary>
    internal readonly record struct Unspawned(Entity Instance, string Why, Exception? Error);

    /// <summary>
    /// What a Scene Instance edit may change, captured before it changes: member Component values, and each touched
    /// Scene Instance owner's <c>icicle.SceneOverrides</c> and <c>icicle.SpawnedScene</c>. <see cref="Restore"/> puts all
    /// of it back; an owner whose subtree the edit replaced is respawned from the restored overrides, or emptied when it
    /// had no spawn, or left unspawned when it cannot be respawned.
    /// </summary>
    internal sealed class EditSnapshot(World world)
    {
        private readonly List<PriorComponent> _members = [];
        private readonly HashSet<(Entity, ComponentDefinition)> _seen = [];
        private readonly List<(PriorComponent Overrides, PriorComponent Spawned)> _owners = [];
        private readonly HashSet<Entity> _ownerSet = [];

        /// <summary>Captures <paramref name="component"/> on <paramref name="entity"/> once.</summary>
        internal void Capture(Entity entity, ComponentDefinition component)
        {
            if (_seen.Add((entity, component))) _members.Add(Read(entity, component));
        }

        /// <summary>Captures the Scene Overrides and spawn record of Scene Instance <paramref name="instance"/> once.</summary>
        internal void CaptureInstance(Entity instance)
        {
            if (!world.Alive(instance) || !_ownerSet.Add(instance)) return;
            _owners.Add((Read(instance, SceneComponents.SceneOverrides), Read(instance, SceneComponents.SpawnedScene)));
        }

        /// <summary>Captures every Scene Instance owner of <paramref name="member"/>, from its direct owner up to the root.</summary>
        internal void CaptureOwners(SceneMemberRecord member)
        {
            CaptureInstance(member.RootOwner);
            var cur = member.DirectOwner;
            while (cur != member.RootOwner && world.Alive(cur) && SceneInstanceLedger.TryGet(world, cur, out var rec))
            {
                CaptureInstance(cur);
                cur = rec.DirectOwner;
            }
        }

        /// <summary>
        /// Puts every captured value back on the Entities still alive. A subtree that cannot be respawned from its restored
        /// overrides is despawned and its instance recorded as unspawned, like one that cannot spawn at load; the first such
        /// instance is returned. Every other value is restored regardless. <paramref name="respawning"/> says the failure
        /// interrupted a respawn, so a replaced subtree is respawned even from overrides that hash the same.
        /// </summary>
        internal Unspawned? Restore(bool respawning = false)
        {
            Unspawned? unspawned = null;
            for (var i = _members.Count - 1; i >= 0; i--)
            {
                if (_members[i].Had) Put(_members[i]);
            }
            foreach (var added in _members.Where(static m => !m.Had).GroupBy(static m => m.Entity))
            {
                if (world.Alive(added.Key)) world.RemoveUnrequired(added.Key, [.. added.Select(static m => m.Component)]);
            }
            foreach (var (overrides, spawned) in _owners)
            {
                var instance = overrides.Entity;
                if (!world.Alive(instance)) continue;
                Put(overrides);
                var live = world.Get(instance, SceneComponents.SpawnedScene);
                var restoredHash = (overrides.Raw as SceneOverrideSet)?.ContentHash ?? 0u;
                // Without a spawn record the edit took the subtree away with the Scene Instance.
                var replaced = live is null
                    ? SpawnOf(spawned) != 0u
                    : (uint)live["spawn"]! != SpawnOf(spawned) && (respawning || (uint)live["overrideHash"]! != restoredHash);
                if (replaced)
                {
                    // The subtree is gone, half spawned, or spawned from other overrides.
                    if (SpawnOf(spawned) == 0u)
                    {
                        SceneCodec.DespawnChildren(world, instance);
                    }
                    else if (Respawn(instance) is { } failed)
                    {
                        // The old record would describe a subtree the World no longer holds.
                        SceneCodec.DespawnChildren(world, instance);
                        if (world.Get(instance, SceneComponents.SceneInstance) is not null) SceneSpawn.RecordUnspawned(world, instance);
                        unspawned ??= failed;
                        continue;
                    }
                }
                Put(spawned);
            }
            return unspawned;
        }

        private Unspawned? Respawn(Entity instance)
        {
            try
            {
                return SceneCodec.TryRespawnSceneInstance(world, instance, allowInitialSpawn: true)
                    ? null
                    : new Unspawned(instance, "a Scene it needs is not ready", null);
            }
            catch (Exception ex)
            {
                return new Unspawned(instance, ex.Message, ex);
            }
        }

        private static uint SpawnOf(PriorComponent spawned) =>
            spawned.Raw is Dictionary<string, object?> record ? (uint)record["spawn"]! : 0u;

        private PriorComponent Read(Entity entity, ComponentDefinition component)
        {
            var (arch, _, _) = world.LocateOrThrow(entity);
            var had = arch.Has(component);
            return new PriorComponent(entity, component, had, had ? world.GetRaw(entity, component) : null);
        }

        private void Put(PriorComponent prior)
        {
            var (entity, component, had, raw) = prior;
            if (!world.Alive(entity)) return;
            if (!had) world.Remove(entity, component);
            else if (component.IsTag) world.Insert(entity, component.Init());
            else world.Insert(entity, component, raw);
        }
    }
}
