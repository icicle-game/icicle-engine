using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public sealed record AssignIdsOptions(
    IReadOnlyList<string>? Paths = null,
    bool Random = false,
    bool DryRun = false,
    bool Fix = false);

public sealed record AssignedId(
    string Path,
    string Id,
    string? CopyOf = null,
    bool Restored = false);

public sealed record AssetIdProblem(string Path, string Problem);

public sealed record AssignIdsResult(
    IReadOnlyList<AssignedId> Assigned,
    IReadOnlyList<AssetIdProblem> Problems);

/// <summary>
/// Assigns missing Asset Ids, splits duplicated copies while rewriting intra-copy references,
/// restores lost ids from the seen cache, and reports merge conflicts, Git LFS pointers, and orphan sidecars.
/// </summary>
public static partial class AssetAssigner
{
    private const string LfsPointerPrefix = "version https://git-lfs";

    [GeneratedRegex(@"^<{7} ", RegexOptions.Multiline)]
    private static partial Regex ConflictMarkRegex();

    public static (string Why, string Problem)? CheckIdProblem(string text)
    {
        if (ConflictMarkRegex().IsMatch(text))
            return ("conflict", "holds merge conflict markers");
        try
        {
            var doc = TomlParser.Parse(text);
            if (!doc.ContainsKey("id") || AssetId.AssetIdOf(text) is not null)
                return null;
        }
        catch (Exception ex)
        {
            return ("toml", $"is not TOML: {ex.Message}");
        }
        return ("id", "has an id that is no Asset Id at its start; remove its line");
    }

    public static async Task<AssignIdsResult> AssignIdsAsync(AssetStore store, AssignIdsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        await store.Rewriting.WaitAsync().ConfigureAwait(false);
        try { return await AssignAsync(store, options).ConfigureAwait(false); }
        finally { store.Rewriting.Release(); }
    }

    private static async Task<AssignIdsResult> AssignAsync(AssetStore store, AssignIdsOptions? options)
    {
        store.RefreshIds();
        var files = await store.ListFilesAsync().ConfigureAwait(false);
        var opts = options ?? new AssignIdsOptions();
        var index = store.Index;
        var listed = new HashSet<string>(files, StringComparer.Ordinal);
        var only = opts.Paths is null ? null : new HashSet<string>(opts.Paths, StringComparer.Ordinal);
        bool Wanted(string path) => only is null || only.Contains(path);

        var assigned = new List<AssignedId>();
        var problems = new List<AssetIdProblem>();
        var given = new HashSet<string>(StringComparer.Ordinal);
        var written = new List<string>();
        bool Used(string id) => given.Contains(id) || index.HoldersOf(id).Count > 0;
        string Fresh() => AssetId.CreateRandom(x => Used(x) || index.Knows(x));

        async Task<string?> OpenTextAsync(string path, string holderPath)
        {
            var bytes = await store.ReadFileAsync(path).ConfigureAwait(false);
            if (bytes.Length >= LfsPointerPrefix.Length &&
                Encoding.UTF8.GetString(bytes, 0, LfsPointerPrefix.Length) == LfsPointerPrefix)
            {
                problems.Add(new AssetIdProblem(path, "is a Git LFS pointer, whose file is not here"));
                return null;
            }
            var text = string.Equals(holderPath, path, StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(bytes)
                : await store.ReadTextOrEmptyAsync(holderPath).ConfigureAwait(false);
            var bad = CheckIdProblem(text);
            if (bad is null) return text;
            problems.Add(new AssetIdProblem(holderPath, bad.Value.Problem));
            return null;
        }

        async Task<bool> WriteAsync(string path, string id, string text)
        {
            given.Add(id);
            if (opts.DryRun) return true;
            try
            {
                var holder = store.IdHolderOf(path) ?? path;
                await store.WriteSourceAsync(holder, Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
                written.Add(holder);
                return true;
            }
            catch (Exception ex)
            {
                problems.Add(new AssetIdProblem(path, $"cannot get an Asset Id: {ex.Message}"));
                return false;
            }
        }

        // Phase 1: split duplicated Asset Ids (copies get deterministic derived ids + internal ref rewrites).
        var copies = new List<(string Path, string Holder, string Id, string Was, string CopyOf)>();
        foreach (var was in index.Duplicates())
        {
            var holders = index.HoldersOf(was).Where(p => store.IdHolderOf(p) is not null).ToArray();
            if (!holders.Any(Wanted)) continue;
            var shortest = holders.OrderBy(static p => p.Length).ThenBy(static p => p, StringComparer.Ordinal).FirstOrDefault();
            var first = index.PathOf(was) ?? (opts.Fix ? shortest : null);
            if (first is null)
            {
                var all = index.HoldersOf(was);
                var rest = string.Join(" and ", all.Skip(1).Select(p => $"\"{p}\""));
                problems.Add(new AssetIdProblem(
                    all.Count > 0 ? all[0] : string.Empty,
                    $"has the Asset Id \"{was}\" that {rest} has too"));
                continue;
            }
            foreach (var path in holders)
            {
                if (string.Equals(path, first, StringComparison.Ordinal) || !Wanted(path)) continue;
                var raw = await store.ReadFileAsync(path).ConfigureAwait(false);
                var id = AssetId.Derive(path, raw, Used);
                given.Add(id);
                copies.Add((path, store.IdHolderOf(path)!, id, was, first));
            }
        }

        string? FindCopyFor(string fromPath, string was)
        {
            string? best = null;
            var bestCommon = -1;
            var fromFolder = FolderOf(fromPath);
            foreach (var c in copies)
            {
                if (!string.Equals(c.Was, was, StringComparison.Ordinal)) continue;
                var common = CommonPrefixLength(FolderOf(c.Path), fromFolder);
                if (common > bestCommon)
                {
                    bestCommon = common;
                    best = c.Id;
                }
            }
            return best;
        }

        foreach (var (path, holderPath, id, _, copyOf) in copies)
        {
            var text = await OpenTextAsync(path, holderPath).ConfigureAwait(false);
            if (text is null) continue;
            var own = AssetId.WithAssetId(text, id);
            string? rewritten = null;
            try
            {
                rewritten = AssetReference.RewriteStrings(own, s =>
                {
                    var parts = AssetReference.TryParseParts(s);
                    var to = parts is null ? null : FindCopyFor(path, parts.Target);
                    return to is null ? null : $"{parts!.Kind}:{to}{parts.Name}";
                });
            }
            catch (Exception ex)
            {
                problems.Add(new AssetIdProblem(holderPath, $"keeps its references to the files it was copied with: {ex.Message}"));
            }
            if (await WriteAsync(path, id, rewritten ?? own).ConfigureAwait(false))
                assigned.Add(new AssignedId(path, id, CopyOf: copyOf));
        }

        // Phase 2: assign ids to files lacking one.
        foreach (var path in files)
        {
            var holderPath = store.IdHolderOf(path);
            if (holderPath is null || !Wanted(path) || index.HeldBy(path) is not null) continue;
            string? text;
            byte[] content;
            try
            {
                text = await OpenTextAsync(path, holderPath).ConfigureAwait(false);
                content = await store.ReadFileAsync(path).ConfigureAwait(false);
            }
            catch (NotFoundError)
            {
                continue;
            }
            catch (Exception ex)
            {
                problems.Add(new AssetIdProblem(path, $"cannot be read: {ex.Message}"));
                continue;
            }
            if (text is null) continue;
            if (AssetId.AssetIdOf(text) is not null)
            {
                if (!listed.Contains(holderPath))
                    problems.Add(new AssetIdProblem(holderPath, "is there in another letter case; name it as its source file"));
                continue;
            }
            var lost = index.LostAt(path);
            var id = opts.Random
                ? Fresh()
                : (lost is not null && !Used(lost) ? lost : AssetId.Derive(path, content, Used));
            if (await WriteAsync(path, id, AssetId.WithAssetId(text, id)).ConfigureAwait(false))
                assigned.Add(new AssignedId(path, id, Restored: string.Equals(id, lost, StringComparison.Ordinal)));
        }

        // Phase 3: detect orphan sidecars (.import / .uid with no matching source file).
        if (only is null)
        {
            foreach (var path in files)
            {
                var suffix = AssetId.SidecarSuffixOf(path);
                if (suffix is null) continue;
                var source = path[..^suffix.Length];
                if (!listed.Contains(source))
                {
                    problems.Add(new AssetIdProblem(
                        path,
                        $"has no source file \"{source}\"; move it beside the file it belongs to or delete it"));
                }
            }
        }

        if (!opts.DryRun)
        {
            store.RefreshIds();
            if (written.Count > 0) store.FilesChanged(written);
            await store.SaveSeenCacheAsync().ConfigureAwait(false);
        }

        return new AssignIdsResult(assigned, problems);
    }

    private static string FolderOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..(slash + 1)];
    }

    private static int CommonPrefixLength(string a, string b)
    {
        var n = 0;
        var limit = Math.Min(a.Length, b.Length);
        while (n < limit && a[n] == b[n]) n++;
        return n;
    }
}

/// <summary>An Entity field, Resource field, or ready Asset referencing an <see cref="AssetHandle"/>.</summary>
public sealed record AssetReferrer(
    Entity? Entity = null,
    string? SceneId = null,
    string? Component = null,
    string? Resource = null,
    string? Field = null,
    string? Asset = null)
{
    public JsonObject ToJson()
    {
        if (Asset is not null) return new JsonObject { ["asset"] = Asset };
        if (Resource is not null) return new JsonObject { ["resource"] = Resource, ["field"] = Field };
        var obj = new JsonObject
        {
            ["entity"] = ValueCodec.EncodeEntityId(Entity!.Value),
            ["component"] = Component,
            ["field"] = Field,
        };
        if (SceneId is not null) obj["sceneId"] = SceneId;
        return obj;
    }
}

/// <summary>Whole-World asset reference scanning, unreferenced query, and transitive <see cref="CascadeRelease"/>.</summary>
public static class AssetReferrers
{
    private static bool HoldsAsset(FieldSchema f) =>
        f.Element is not null ? HoldsAsset(f.Element) : f.IsAsset;

    private static IEnumerable<(string Field, HashSet<uint> Handles)> ExtractHandles(
        ComponentSchema schema,
        IReadOnlyDictionary<string, object?>? record)
    {
        if (record is null) yield break;
        foreach (var sf in schema.Fields)
        {
            if (!HoldsAsset(sf.Field) || !record.TryGetValue(sf.Name, out var raw) || raw is null) continue;
            var handles = new HashSet<uint>();
            FieldSchema.MapLeaves(sf.Field, raw, (_, v) =>
            {
                var h = (uint)v;
                if (h != 0u) handles.Add(h);
                return v;
            });
            yield return (sf.Name, handles);
        }
    }

    public static Dictionary<uint, List<AssetReferrer>> GetReferences(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var refs = new Dictionary<uint, List<AssetReferrer>>();
        void Add(uint h, AssetReferrer r)
        {
            if (!refs.TryGetValue(h, out var list))
            {
                list = [];
                refs[h] = list;
            }
            list.Add(r);
        }

        static bool CompHolds(ComponentDefinition c) =>
            ReferenceEquals(c, SceneComponents.SceneOverrides) ||
            (!c.IsObject && c.Schema.Fields.Any(sf => HoldsAsset(sf.Field)));

        var entities = new List<Entity>();
        foreach (var arch in world.Archetypes)
        {
            if (!arch.Components.Any(CompHolds)) continue;
            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities) entities.Add(e);
            }
        }
        entities.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));

        foreach (var e in entities)
        {
            if (!world.TryLocate(e, out var arch, out _, out _)) continue;
            var sceneId = arch.Has(CoreComponents.SceneId) ? world.GetObject<string>(e, CoreComponents.SceneId) : null;
            foreach (var c in arch.Components.Where(CompHolds).OrderBy(static c => c.Id, StringComparer.Ordinal))
            {
                if (ReferenceEquals(c, SceneComponents.SceneOverrides))
                {
                    if (world.GetObject<SceneOverrideSet>(e, SceneComponents.SceneOverrides) is { IsEmpty: false } ov &&
                        AssetStore.Of(world) is { } store)
                    {
                        SceneOverrides.WalkAssetLeaves(ov, SceneOverrides.BuildComponentMap(world.Registry), strict: false, "overrides", (field, value, fieldPath) =>
                        {
                            if (field.AssetKind is { } ak &&
                                Protocol.JsonSchemaValidator.TryGetString(value, out var s) &&
                                s.StartsWith(ak + ":", StringComparison.Ordinal) &&
                                store.Lookup(s) is uint h && h != 0u)
                            {
                                Add(h, new AssetReferrer(Entity: e, SceneId: sceneId, Component: c.Id, Field: fieldPath));
                            }
                            return null;
                        });
                    }
                    continue;
                }
                var rec = world.Get(e, c);
                foreach (var (field, handles) in ExtractHandles(c.Schema, rec))
                {
                    var referrer = new AssetReferrer(Entity: e, SceneId: sceneId, Component: c.Id, Field: field);
                    foreach (var h in handles) Add(h, referrer);
                }
            }
        }

        var resources = world.Registry.GetEntries(ResourceDefinition.Kind)
            .Select(static e => e.Value)
            .Where(static r => !r.IsObject)
            .OrderBy(static r => r.Id, StringComparer.Ordinal);
        foreach (var r in resources)
        {
            var rec = world.GetResource(r);
            foreach (var (field, handles) in ExtractHandles(r.Schema, rec))
            {
                var referrer = new AssetReferrer(Resource: r.Id, Field: field);
                foreach (var h in handles) Add(h, referrer);
            }
        }

        if (world.Registry.GetEntry(ResourceDefinition.Kind, WorldStreamingResources.Runtime.Id) is not null &&
            world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime) is { } streaming &&
            streaming.Tracked.Count > 0)
        {
            var activeTracked = new List<(Entity Entity, SubSceneLifecycle Tracked)>();
            foreach (var (subEnt, tracked) in streaming.Tracked)
            {
                if (world.Alive(subEnt) && tracked.IsActive) activeTracked.Add((subEnt, tracked));
            }
            activeTracked.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));
            foreach (var (subEnt, tracked) in activeTracked)
            {
                var sceneId = world.TryLocate(subEnt, out var arch, out _, out _) && arch.Has(CoreComponents.SceneId)
                    ? world.GetObject<string>(subEnt, CoreComponents.SceneId)
                    : null;
                var referrer = new AssetReferrer(Entity: subEnt, SceneId: sceneId, Component: WorldStreamingComponents.SubScene.Id, Field: "scene");
                foreach (var h in tracked.HeldHandles) Add(h, referrer);
            }
        }

        var assets = AssetStore.Of(world);
        if (assets is not null)
        {
            foreach (var info in assets.GetEntries())
            {
                foreach (var dep in assets.DependsOn(info.Handle))
                    Add(dep, new AssetReferrer(Asset: info.Ref));
            }
        }

        return refs;
    }

    public static IReadOnlyList<AssetReferrer> GetReferrers(World world, uint handle) =>
        GetReferences(world).TryGetValue(handle, out var list) ? list : [];

    public static IReadOnlyList<string> GetUnreferenced(World world, string? kind = null)
    {
        var assets = AssetStore.Of(world);
        if (assets is null) return [];
        var referred = GetReferences(world);
        return assets.GetEntries(kind)
            .Where(info => info.State == AssetState.Ready && !referred.ContainsKey(info.Handle))
            .Select(static info => info.Ref)
            .OrderBy(static r => r, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Releases <paramref name="reference"/> and every transitive dependency whose sole referrers belong to the release chain.
    /// Returns queued references (root first, then dependents sorted ascending).
    /// </summary>
    public static IReadOnlyList<string> CascadeRelease(World world, string reference)
    {
        var assets = AssetStore.Of(world);
        if (assets is null) return [];
        var rootOpt = assets.Lookup(reference);
        if (!rootOpt.HasValue) return [];
        return CascadeReleaseHandles(world, assets, [rootOpt.Value]);
    }

    internal static IReadOnlyList<string> CascadeReleaseHandles(
        World world,
        AssetStore assets,
        IReadOnlyList<uint> rootHandles,
        Dictionary<uint, List<AssetReferrer>>? precomputedReferences = null)
    {
        if (rootHandles.Count == 0) return [];
        var references = precomputedReferences ?? GetReferences(world);
        var chain = new HashSet<uint>();
        var order = new List<uint>(rootHandles.Count);
        for (var i = 0; i < rootHandles.Count; i++)
        {
            var h = rootHandles[i];
            if (h != 0u && chain.Add(h)) order.Add(h);
        }
        var rootCount = order.Count;
        if (rootCount == 0) return [];

        bool InChain(AssetReferrer r) =>
            r.Asset is not null && assets.Lookup(r.Asset) is uint h && chain.Contains(h);

        for (var i = 0; i < order.Count; i++)
        {
            var parent = order[i];
            foreach (var dep in assets.DependsOn(parent))
            {
                if (!chain.Contains(dep) &&
                    references.TryGetValue(dep, out var referrers) &&
                    referrers.All(InChain))
                {
                    chain.Add(dep);
                    order.Add(dep);
                }
            }
        }

        var rootInfos = new List<AssetInfo>(rootCount);
        for (var i = 0; i < rootCount; i++)
        {
            if (assets.GetInfo(order[i]) is { } ri) rootInfos.Add(ri);
        }
        if (rootInfos.Count == 0) return [];

        var rest = order.Skip(rootCount)
            .Select(h => assets.GetInfo(h))
            .Where(static info => info is not null)
            .Cast<AssetInfo>()
            .OrderBy(static info => info.Ref, StringComparer.Ordinal);

        var queued = new List<string>();
        foreach (var info in rootInfos.Concat(rest))
        {
            if (assets.Release(info.Ref)) queued.Add(info.Ref);
        }
        return queued;
    }
}

public sealed record BrokenAssetRef(string File, string Ref, string Reason);

/// <summary>High-level authoring helpers: read document, broken refs, configure, move, copy, delete, and extract.</summary>
public static class AssetAuthoring
{
    /// <summary>The Asset Path of a file that a param <paramref name="key"/> gives by its path or its Asset Id.</summary>
    public static string FilePath(AssetStore store, string given, string key = "path")
    {
        string path;
        try { path = AssetPath.Normalize(given); }
        catch (ArgumentOutOfRangeException ex) { throw IcicleError.InvalidParams(key, $"is invalid: {ex.Message}"); }
        if (path.Contains('#')) throw IcicleError.InvalidParams(key, "names an Asset inside a file, not a file");
        return AssetId.IsValid(path) ? store.Index.PathOf(path) ?? throw IcicleError.UnknownName("Asset Id", path, [], key) : path;
    }

    /// <summary>Reads a document: TOML without its Asset Id line, or a <c>.json</c> file.</summary>
    public static async Task<JsonNode?> ReadDocumentAsync(AssetStore store, string path, CancellationToken cancellationToken = default)
    {
        var isJson = AssetId.EndsIn(path, ".json");
        if (!isJson && !store.IsToml(path))
            throw IcicleError.InvalidParams("path", "is not a document: no authored Asset, Import Settings, .toml or .json file");
        var text = Encoding.UTF8.GetString(await store.ReadFileAsync(path, cancellationToken).ConfigureAwait(false));
        try
        {
            return isJson ? JsonNode.Parse(text) : TomlParser.Parse(AssetId.WithoutAssetId(text));
        }
        catch (Exception ex) when (ex is JsonException or TomlSyntaxError)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot read \"{path}\": {ex.Message}");
        }
    }

    public static async Task<IReadOnlyList<BrokenAssetRef>> FindBrokenRefsAsync(AssetStore store)
    {
        store.RefreshIds();
        var files = await store.ListFilesAsync().ConfigureAwait(false);
        var fileSet = new HashSet<string>(files, StringComparer.Ordinal);
        var broken = new List<BrokenAssetRef>();

        foreach (var file in files)
        {
            if (!AssetId.MayHoldAssetId(file, store.AuthoredEndings)) continue;
            JsonNode? doc;
            try
            {
                doc = await ReadDocumentAsync(store, file).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }
            var strings = new HashSet<string>(StringComparer.Ordinal);
            AssetReference.CollectStrings(doc, strings);
            foreach (var s in strings)
            {
                var parts = AssetReference.TryParseParts(s);
                if (parts is null) continue;
                var kind = store.FindKind(parts.Kind);
                if (kind is null)
                {
                    broken.Add(new BrokenAssetRef(file, s, "unknown_kind"));
                    continue;
                }
                string? targetPath;
                if (AssetId.IsValid(parts.Target))
                {
                    var holders = store.Index.HoldersOf(parts.Target);
                    if (holders.Count == 0)
                    {
                        broken.Add(new BrokenAssetRef(file, s, "unknown_id"));
                        continue;
                    }
                    if (holders.Count > 1 && store.Index.PathOf(parts.Target) is null)
                    {
                        broken.Add(new BrokenAssetRef(file, s, "duplicate_id"));
                        continue;
                    }
                    targetPath = store.Index.PathOf(parts.Target) ?? holders[0];
                }
                else
                {
                    targetPath = parts.Target;
                    if (!fileSet.Contains(targetPath))
                    {
                        broken.Add(new BrokenAssetRef(file, s, "missing_file"));
                        continue;
                    }
                    if (store.Index.IdOf(targetPath) is not null)
                    {
                        broken.Add(new BrokenAssetRef(file, s, "path_ref"));
                        continue;
                    }
                }

                var fileKind = store.FindKindForFile(targetPath);
                var imp = store.FindImporterForFile(targetPath);
                if (fileKind is not null && fileKind.Id != parts.Kind)
                {
                    broken.Add(new BrokenAssetRef(file, s, "wrong_kind"));
                }
                else if (imp is not null && !imp.Produces.Contains(parts.Kind, StringComparer.Ordinal))
                {
                    broken.Add(new BrokenAssetRef(file, s, "wrong_kind"));
                }
                else if (fileKind is null && imp is null)
                {
                    broken.Add(new BrokenAssetRef(file, s, "missing_asset"));
                }
            }
        }
        return broken;
    }

    /// <summary>
    /// Applies a JSON Merge Patch to the Import Settings in effect of a source file, keeps those that are not defaults in
    /// its <c>.import</c>, and reloads the Assets the file makes. Returns the settings in effect after it.
    /// </summary>
    public static async Task<(JsonObject Settings, IReadOnlyList<AssetInfo> Reloaded)> ConfigureAsync(AssetStore store, string path, JsonObject patch)
    {
        var file = FilePath(store, path);
        var importer = store.FindImporterForFile(file) ?? throw IcicleError.InvalidParams("path", "is a file no Importer claims");
        await store.Rewriting.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = await ImportPipeline.ReadImportSettingsAsync(importer, file, p => store.ReadFileAsync(p)).ConfigureAwait(false);
            var patched = (JsonObject)AssetReference.WithCanonicalRefs(MergePatch(before, patch, "patch"), store.CanonicalRef)!;
            var own = new JsonObject();
            foreach (var (key, value) in patched)
                if (!importer.Defaults.TryGetPropertyValue(key, out var usual) || !JsonNode.DeepEquals(value, usual)) own[key] = value?.DeepClone();
            var settings = JsonUtil.ShallowMerge(importer.Defaults, own);
            if (JsonSchemaValidator.Validate(settings, importer.SettingsSchema) is { } mismatch)
                throw IcicleError.InvalidParams($"patch.{mismatch.Path}", mismatch.Message);
            return (settings, await store.WriteFileAsync(file + AssetSuffixes.Import, Encoding.UTF8.GetBytes(TomlEmitter.Emit(own))).ConfigureAwait(false));
        }
        finally
        {
            store.Rewriting.Release();
        }
    }

    public static async Task<IReadOnlyList<string>> MoveAsync(AssetStore store, string from, string to)
    {
        var normFrom = AssetPath.Normalize(from);
        var normTo = AssetPath.Normalize(to);
        var changed = new List<string> { normFrom, normTo };
        await store.MoveFileAsync(normFrom, normTo).ConfigureAwait(false);
        // Move sidecars alongside if present.
        foreach (var suffix in AssetSuffixes.Sidecars)
        {
            try { await store.MoveFileAsync(normFrom + suffix, normTo + suffix).ConfigureAwait(false); }
            catch (NotFoundError) { continue; }
            changed.AddRange([normFrom + suffix, normTo + suffix]);
        }
        // What an import makes may hold the file's own path.
        store.FilesChanged(changed);
        // Rewrite path-based references in authored TOML files.
        var rewritten = new List<string>();
        foreach (var file in await store.ListFilesAsync().ConfigureAwait(false))
        {
            if (!AssetId.MayHoldAssetId(file, store.AuthoredEndings)) continue;
            var text = Encoding.UTF8.GetString(await store.ReadFileAsync(file).ConfigureAwait(false));
            var updated = AssetReference.RewriteStrings(text, s =>
            {
                var p = AssetReference.TryParseParts(s);
                return p is not null && string.Equals(p.Target, normFrom, StringComparison.Ordinal)
                    ? $"{p.Kind}:{normTo}{p.Name}"
                    : null;
            });
            if (updated is not null)
            {
                await store.WriteFileAsync(file, Encoding.UTF8.GetBytes(updated)).ConfigureAwait(false);
                rewritten.Add(file);
            }
        }
        return rewritten;
    }

    /// <summary>
    /// Copies a file with those beside it; the copy gets an Asset Id of its own. Fails with a Conflict, copying nothing,
    /// when one of the new names is taken.
    /// </summary>
    public static async Task CopyAsync(AssetStore store, string from, string to)
    {
        var normFrom = AssetPath.Normalize(from);
        var normTo = AssetPath.Normalize(to);
        store.RefreshIds();
        var copies = new List<(string To, byte[] Bytes)>();
        // What is beside it first, so the copy imports with it.
        foreach (var suffix in AssetSuffixes.Sidecars)
        {
            try { copies.Add((normTo + suffix, await store.ReadFileAsync(normFrom + suffix).ConfigureAwait(false))); }
            catch (NotFoundError) { }
        }
        copies.Add((normTo, await store.ReadFileAsync(normFrom).ConfigureAwait(false)));
        var taken = await store.ListFilesAsync().ConfigureAwait(false);
        if (copies.Select(static c => c.To).FirstOrDefault(taken.Contains) is { } name)
            throw IcicleError.Conflict(name, "already exists");
        foreach (var (path, bytes) in copies)
            await store.WriteFileAsync(path, bytes, create: true).ConfigureAwait(false);
    }

    public static async Task<(IReadOnlyList<string> Removed, IReadOnlyList<AssetInfo> Reloaded)> DeleteAsync(AssetStore store, string path, bool dryRun = false)
    {
        var norm = AssetPath.Normalize(path);
        var removed = new List<string> { norm };
        if (!dryRun) await store.RemoveFileAsync(norm).ConfigureAwait(false);
        foreach (var suffix in AssetSuffixes.Sidecars)
        {
            var side = norm + suffix;
            try
            {
                _ = await store.ReadFileAsync(side).ConfigureAwait(false);
                removed.Add(side);
                if (!dryRun) await store.RemoveFileAsync(side).ConfigureAwait(false);
            }
            catch (NotFoundError) { }
        }
        return (removed, dryRun ? [] : store.FilesChanged(removed));
    }

    /// <summary>Extracts an imported sub-asset (<c>&lt;kind&gt;:&lt;source&gt;#&lt;sub&gt;</c>) into a standalone authored file and remaps <c>.import</c> when supported.</summary>
    public static async Task<(string Path, string Ref, string Id)> ExtractAsync(
        AssetStore store,
        string reference,
        string destinationPath)
    {
        var (kindId, rawPath) = AssetReference.Parse(reference);
        var (target, subWithHash) = AssetReference.SplitName(rawPath);
        if (subWithHash.Length == 0)
            throw new IcicleError(IcicleErrorCodes.InvalidParams, $"\"{reference}\" is not a sub-asset reference.");
        var sourcePath = store.ResolveFilePath(target);
        var subName = subWithHash[1..];
        var importer = store.FindImporterForFile(sourcePath)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, $"No importer claims \"{sourcePath}\".");
        var kind = store.FindKind(kindId)
            ?? throw IcicleError.UnknownName("Asset Kind", kindId, store.Kinds.Select(static k => k.Id), "ref");

        var imported = await ImportPipeline.ImportAssetAsync(
            importer,
            sourcePath,
            p => store.ReadFileAsync(p),
            store.Registry.GetEntries(MaterialMapperDefinition.Kind).Where(static e => e.Enabled).Select(static e => e.Value).ToArray(),
            k => store.FindKind(k)?.BakedVersion ?? 0).ConfigureAwait(false);

        if (!imported.Assets.TryGetValue(subName, out var subBytes))
            throw new NotFoundError($"Importer \"{importer.Id}\" produced no sub-asset \"#{subName}\" for \"{sourcePath}\".");

        var destNorm = AssetPath.Normalize(destinationPath);
        byte[] authoredBytes;
        if (kind.Author is not null)
        {
            var rawText = Encoding.UTF8.GetString(subBytes);
            JsonNode? parsed = rawText.TrimStart().StartsWith('{')
                ? JsonNode.Parse(rawText)
                : TomlParser.Parse(rawText);
            authoredBytes = kind.Author(parsed, store.Registry);
        }
        else
        {
            authoredBytes = subBytes;
        }

        var id = AssetId.Derive(destNorm, authoredBytes, store.Index.Knows);
        var text = AssetId.WithAssetId(Encoding.UTF8.GetString(authoredBytes), id);
        await store.WriteFileAsync(destNorm, Encoding.UTF8.GetBytes(text), create: true).ConfigureAwait(false);
        var newRef = $"{kindId}:{id}";

        if (importer.Remap is not null)
        {
            var patch = importer.Remap(subName, newRef);
            if (patch is not null)
                await ConfigureAsync(store, sourcePath, patch).ConfigureAwait(false);
        }

        return (destNorm, newRef, id);
    }

    // A JSON Merge Patch, except that an object patches an array item by item, keyed by index.
    private static JsonNode? MergePatch(JsonNode? target, JsonNode? patch, string path)
    {
        if (patch is not JsonObject changes) return patch?.DeepClone();
        if (target is JsonArray)
        {
            var items = (JsonArray)target.DeepClone();
            foreach (var (key, value) in changes)
            {
                var at = $"{path}[{key}]";
                if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i >= items.Count)
                    throw IcicleError.InvalidParams(at, $"is not an item of the array of {items.Count}");
                items[i] = MergePatch(items[i], value, at);
            }
            return items;
        }
        var merged = target is JsonObject ? (JsonObject)target.DeepClone() : new JsonObject();
        foreach (var (key, value) in changes)
        {
            if (value is null) merged.Remove(key);
            else merged[key] = MergePatch(merged[key], value, $"{path}.{key}");
        }
        return merged;
    }
}
