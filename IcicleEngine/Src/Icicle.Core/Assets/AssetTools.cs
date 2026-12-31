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

/// <summary>What assigning ids did; <see cref="Rewritten"/> are the files whose references by path are by id now.</summary>
public sealed record AssignIdsResult(
    IReadOnlyList<AssignedId> Assigned,
    IReadOnlyList<AssetIdProblem> Problems)
{
    public IReadOnlyList<string> Rewritten { get; init; } = [];
}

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

    public static Task<AssignIdsResult> AssignIdsAsync(AssetStore store, AssignIdsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.RewritingAsync(() => AssignAsync(store, options));
    }

    /// <summary><see cref="AssignIdsAsync"/> inside an operation that rewrites files.</summary>
    internal static async Task<AssignIdsResult> AssignAsync(AssetStore store, AssignIdsOptions? options)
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

        if (world.FindObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime) is { } streaming &&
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

/// <summary>What a move did: each file's paths, the documents whose references it made ones by id, and the lines of code that name an old path, which it never changes.</summary>
public sealed record AssetMove(
    IReadOnlyList<(string From, string To)> Moved,
    IReadOnlyList<string> Rewritten,
    bool Project,
    IReadOnlyList<CodeLine> Mentions,
    IReadOnlyList<UnreadableFile> Unreadable);

/// <summary>What a delete removed, or would, with the references left to it and the lines of code that name it.</summary>
public sealed record AssetDelete(
    IReadOnlyList<string> Deleted,
    IReadOnlyList<(string File, string Ref)> Broken,
    IReadOnlyList<CodeLine> Mentions,
    IReadOnlyList<UnreadableFile> Unreadable,
    IReadOnlyList<AssetInfo> Reloaded);

/// <summary>The file an Asset was extracted to, the documents whose references name it now, and the Import Settings of its source file when they do.</summary>
public sealed record AssetExtract(string Path, string Ref, string Id, IReadOnlyList<string> Rewritten, JsonObject? Settings);

/// <summary>Everything an authored Asset names, and the Asset Kind it is of; empty when it does not say.</summary>
public sealed record AuthoredNames(string File, string Kind, IReadOnlySet<string> Names);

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

    /// <summary>
    /// What keeps the references in authored Assets, Import Settings, the Project Manifest and the Game's code from naming
    /// an Asset, the files that share an Asset Id, and the documents that cannot be read.
    /// </summary>
    public static Task<IReadOnlyList<BrokenAssetRef>> FindBrokenRefsAsync(AssetStore store) => AssetRefScan.FindBrokenAsync(store);

    /// <summary>What each authored Asset names, for finding those that use a Component, a Resource or an Asset Kind.</summary>
    public static async Task<IReadOnlyList<AuthoredNames>> FindNamesAsync(AssetStore store)
    {
        var found = new List<AuthoredNames>();
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            if (holder.Document is not { } document || holder.File == ProjectManifestCodec.FileName) continue;
            var names = new HashSet<string>(StringComparer.Ordinal);
            AssetReference.CollectStrings(document, names);
            names.UnionWith(holder.Refs.Select(static reference => AssetReference.TryParseParts(reference)!.Kind));
            Keys(document);
            names.ExceptWith(SceneCodec.IdleResources(document));
            var format = JsonSchemaValidator.TryGetString(document["format"], out var text) ? text : "";
            found.Add(new(holder.File, format[..Math.Max(0, format.IndexOf('@'))], names));

            void Keys(JsonNode? node)
            {
                if (node is JsonArray items)
                {
                    foreach (var item in items) Keys(item);
                }
                foreach (var (key, value) in node as JsonObject ?? [])
                {
                    names.Add(key);
                    Keys(value);
                }
            }
        }
        return found;
    }

    /// <summary>
    /// What the Scenes, State Trees and cutscenes that <paramref name="include"/> takes name and <paramref name="app"/> cannot load: a line
    /// for each Component and Resource that no Plugin registers or that has another version, and one for each Plugin that is off.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindUnregisteredAsync(App app, Func<string, bool> include)
    {
        var problems = new List<string>();
        foreach (var holder in await RefHolder.ReadAllAsync(app.Assets).ConfigureAwait(false))
        {
            if (holder.Document is not { } document || !include(holder.File)) continue;
            var (what, errors) = AssetId.EndsIn(holder.File, AssetSuffixes.Scene) ? ("Scene", SceneCodec.CheckVersions(document, app.Registry))
                : AssetId.EndsIn(holder.File, AssetSuffixes.StateTree) ? ("State Tree", StateTree.CheckComponents(document, app.Registry))
                : AssetId.EndsIn(holder.File, AssetSuffixes.Cutscene) ? ("Cutscene", StateTree.CheckComponents(KeyedComponents(document), app.Registry))
                : default;
            foreach (var error in (errors ?? []).DistinctBy(static e => (object?)e.TurnOn.FirstOrDefault() ?? e))
            {
                var told = error.InFile($"{what} \"{holder.File}\"");
                problems.Add(told.Hint is { } hint ? $"{told.Message} {hint}" : told.Message);
            }
        }
        return problems;

        // A key names <Component>.<field>; anything else is the file's own mistake, which loading it tells.
        static IEnumerable<string> KeyedComponents(JsonObject cutscene) =>
            from keys in cutscene["keys"] as JsonArray ?? []
            let path = JsonSchemaValidator.TryGetString(keys?["path"], out var text) ? text : ""
            where path.Contains('.')
            select path[..path.LastIndexOf('.')];
    }

    /// <summary>
    /// Gives files their Asset Ids, then makes the references by path in every document that can be written ones by id.
    /// With <see cref="AssignIdsOptions.Paths"/> or <see cref="AssignIdsOptions.DryRun"/> it leaves the references.
    /// </summary>
    public static Task<AssignIdsResult> AssignIdsAsync(AssetStore store, AssignIdsOptions? options = null) => store.RewritingAsync(async () =>
    {
        var given = await AssetAssigner.AssignAsync(store, options).ConfigureAwait(false);
        if (options is { DryRun: true } or { Paths: not null }) return given;
        var problems = given.Problems.ToList();
        var rewritten = new List<string>();
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            if (store.FindSource(holder.File) is { Source.CanWrite: false }) continue;
            try
            {
                if (holder.Rewritten(r => !AssetId.IsValid(r.Target) && store.Index.IdOf(r.Target) is { } id ? $"{r.Kind}:{id}{r.Name}" : null) is not { } text) continue;
                await ReplaceAsync(store, holder.File, holder.Text, text).ConfigureAwait(false);
                rewritten.Add(holder.File);
            }
            catch (Exception ex)
            {
                // A file whose text is the problem already is told of.
                if (!problems.Exists(p => p.Path == holder.File)) problems.Add(new AssetIdProblem(holder.File, $"keeps its references: {ex.Message}"));
            }
        }
        if (rewritten.Count > 0) store.FilesChanged(rewritten);
        return given with { Problems = problems, Rewritten = rewritten };
    });

    /// <summary>
    /// Runs steps that change <paramref name="files"/> and each return what undoes them. When one fails, those before it are
    /// undone, last first, and the failure is told.
    /// </summary>
    private static async Task WholeAsync(AssetStore store, string verb, IReadOnlyCollection<string> files, IEnumerable<Func<Task<Func<Task>>>> steps)
    {
        var undo = new Stack<Func<Task>>();
        try
        {
            foreach (var step in steps) undo.Push(await step().ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            var left = new List<string>();
            while (undo.TryPop(out var back))
            {
                try { await back().ConfigureAwait(false); }
                catch (Exception e) { left.Add(e.Message); }
            }
            // A load meanwhile may have read what is undone, and what could not be undone is as it is now.
            store.RefreshIds();
            store.FilesChanged(files);
            var code = (ex as IcicleError)?.Code ?? IcicleErrorCodes.BadState;
            throw left.Count == 0
                ? new IcicleError(code, $"The {verb} failed and changed nothing: {ex.Message}", innerException: ex)
                : new IcicleError(code, $"The {verb} failed: {ex.Message} Not all it did could be undone: {string.Join(" ", left)}",
                    hint: "asset.broken_refs lists the references left to fix.", innerException: ex);
        }
    }

    // Replaces a document that still says what the new text was made from: what another saved meanwhile is not overwritten.
    private static async Task ReplaceAsync(AssetStore store, string file, string was, string text)
    {
        var now = file == ProjectManifestCodec.FileName
            ? await store.HostFiles!.ReadAsync(file).ConfigureAwait(false)
            : await store.ReadFileAsync(file).ConfigureAwait(false);
        if (Encoding.UTF8.GetString(now) != was) throw IcicleError.Conflict(file, "was changed meanwhile");
        // The Project Manifest is no Asset: the Host has it.
        var bytes = Encoding.UTF8.GetBytes(text);
        await (file == ProjectManifestCodec.FileName ? store.HostFiles!.WriteAsync(file, bytes) : store.WriteSourceAsync(file, bytes)).ConfigureAwait(false);
    }

    private static Func<Task<Func<Task>>> Writing(AssetStore store, string file, string was, string text) => async () =>
    {
        await ReplaceAsync(store, file, was, text).ConfigureAwait(false);
        return () => ReplaceAsync(store, file, text, was);
    };

    private static Func<Task<Func<Task>>> Creating(AssetStore store, string file, string text) => async () =>
    {
        await store.WriteSourceAsync(file, Encoding.UTF8.GetBytes(text), create: true).ConfigureAwait(false);
        return () => store.RemoveSourceAsync(file);
    };

    // The last segment of a file's path names no directory.
    internal static void RefusePassedOver(string path, bool isDirectory, string key)
    {
        if (path.Split('/')[..^(isDirectory ? 0 : 1)].FirstOrDefault(AssetId.IsPassedOver) is { } unseen)
            throw IcicleError.InvalidParams(key, $"is in a \"{unseen}\" directory, where no Asset is found");
    }

    /// <summary>The files an operation on <paramref name="path"/> takes: a file with those beside it, or all under a directory.</summary>
    private static (IReadOnlyList<string> Files, bool IsDirectory) FilesAt(AssetStore store, IReadOnlySet<string> all, string path, string given, string key)
    {
        if (all.Contains(path)) return ([path, .. AssetSuffixes.Sidecars.Select(s => path + s).Where(all.Contains)], false);
        var under = all.Where(f => f.StartsWith(path + "/", StringComparison.Ordinal)).ToArray();
        if (under.Length == 0) throw IcicleError.UnknownName("file or directory", given, all, key);
        if (store.Sources.Any(s => s.Prefix == path + "/"))
            throw IcicleError.InvalidParams(key, "is a directory the Project's Assets are in, which stays");
        return (under, true);
    }

    /// <summary>
    /// Applies a JSON Merge Patch to the Import Settings in effect of a source file, keeps those that are not defaults in
    /// its <c>.import</c>, and reloads the Assets the file makes. Returns the settings in effect after it.
    /// </summary>
    public static Task<(JsonObject Settings, IReadOnlyList<AssetInfo> Reloaded)> ConfigureAsync(AssetStore store, string path, JsonObject patch)
    {
        var file = FilePath(store, path);
        var importer = store.FindImporterForFile(file) ?? throw IcicleError.InvalidParams("path", "is a file no Importer claims");
        return store.RewritingAsync(() => PatchSettingsAsync(store, importer, file, patch));
    }

    private static async Task<(JsonObject Settings, IReadOnlyList<AssetInfo> Reloaded)> PatchSettingsAsync(AssetStore store, ImporterDefinition importer, string file, JsonObject patch)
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

    /// <summary>
    /// Moves a file, with those beside it, or a directory. Its Asset Id, which a file without one gets first, goes with it;
    /// references to it by path become ones by id. It changes everything or, when a write or a move fails, nothing.
    /// </summary>
    public static Task<AssetMove> MoveAsync(AssetStore store, string from, string to) => store.RewritingAsync(async () =>
    {
        store.RefreshIds();
        var all = new SortedSet<string>(await store.ListFilesAsync().ConfigureAwait(false), StringComparer.Ordinal);
        var source = FilePath(store, from, "from");
        var target = FilePath(store, to, "to");
        var (files, isDirectory) = FilesAt(store, all, source, from, "from");
        if (target == source || target.StartsWith(source + "/", StringComparison.Ordinal))
            throw IcicleError.InvalidParams("to", "is where it is, or inside it");
        RefusePassedOver(target, isDirectory, "to");

        string MovedTo(string file) => target + file[source.Length..];
        void RefuseTaken(string path)
        {
            if (all.Contains(path) || all.Any(f => f.StartsWith(path + "/", StringComparison.Ordinal))) throw IcicleError.Conflict(path, "already exists");
        }
        RefuseTaken(target);
        foreach (var file in files)
        {
            var into = MovedTo(file);
            RefuseTaken(into);
            var (was, now) = (store.FindKindForFile(file)?.Id ?? store.FindImporterForFile(file)?.Id, store.FindKindForFile(into)?.Id ?? store.FindImporterForFile(into)?.Id);
            if (was != now)
                throw IcicleError.InvalidParams("to", $"would make \"{file}\", {was ?? "no Asset"} now, {now ?? "no Asset"}");
            if (store.FindSource(file) is not { Source: { CanMove: true } at } || !ReferenceEquals(store.FindSource(into)?.Source, at))
                throw new IcicleError(IcicleErrorCodes.BadState, $"No Asset Source can move \"{file}\" to \"{into}\".");
        }

        // What each document says and what it becomes, written where it is before anything moves.
        var writes = new Dictionary<string, (string Was, string Text)>(StringComparer.Ordinal);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var lacking = files.Where(f => store.IdHolderOf(f) is not null && store.Index.IdOf(f) is null).ToArray();
        if (lacking.Length > 0)
        {
            var plan = await AssetAssigner.AssignAsync(store, new AssignIdsOptions(Paths: lacking, DryRun: true)).ConfigureAwait(false);
            foreach (var (path, id, _, _) in plan.Assigned)
            {
                var holder = store.IdHolderOf(path)!;
                ids[path] = id;
                var was = await store.ReadTextOrEmptyAsync(holder).ConfigureAwait(false);
                writes[holder] = (was, AssetId.WithAssetId(was, id));
            }
            if (lacking.FirstOrDefault(f => !ids.ContainsKey(f)) is { } without)
                throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot give \"{without}\" the Asset Id it moves with: {string.Join("; ", plan.Problems.Select(static p => $"\"{p.Path}\" {p.Problem}"))}.");
        }
        var created = writes.Keys.Where(f => !all.Contains(f)).ToArray();
        var moving = new HashSet<string>(files, StringComparer.Ordinal);
        var rewritten = new List<string>();
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            // A document that never spells the path needs no parsing, so one that is torn does not keep files from moving.
            var (was, text) = writes.GetValueOrDefault(holder.File, (holder.Text, holder.Text));
            if (holder.Unreadable is null && !text.Contains(source, StringComparison.Ordinal)) continue;
            if (holder.Rewritten(r => moving.Contains(r.Target) ? $"{r.Kind}:{ids.GetValueOrDefault(r.Target) ?? store.Index.IdOf(r.Target) ?? MovedTo(r.Target)}{r.Name}" : null, text) is not { } next) continue;
            writes[holder.File] = (was, next);
            rewritten.Add(holder.File);
        }

        string Now(string file) => moving.Contains(file) ? MovedTo(file) : file;
        var named = isDirectory ? source + "/" : source;
        var (mentions, unreadable) = await AssetRefScan.CodeLinesAsync(store, all, line => line.Contains(named, StringComparison.Ordinal)).ConfigureAwait(false);

        // The id beside code goes ahead of it, so code looked for by its id is never at its old path.
        var moves = files.Concat(created).OrderBy(static f => !AssetId.IsSidecar(f)).ThenBy(static f => f, StringComparer.Ordinal)
            .Select(f => (From: f, To: MovedTo(f))).ToArray();
        var touched = new HashSet<string>([.. writes.Keys, .. moves.SelectMany(static m => new[] { m.From, m.To })], StringComparer.Ordinal);
        await WholeAsync(store, "move", touched,
        [
            .. writes.Select(w => created.Contains(w.Key) ? Creating(store, w.Key, w.Value.Text) : Writing(store, w.Key, w.Value.Was, w.Value.Text)),
            .. moves.Select(m => (Func<Task<Func<Task>>>)(async () =>
            {
                await store.MoveSourceAsync(m.From, m.To).ConfigureAwait(false);
                return () => store.MoveSourceAsync(m.To, m.From);
            })),
        ]).ConfigureAwait(false);
        foreach (var (was, now) in moves) store.RenameTrackedFile(was, now);
        store.RefreshIds();
        // What an import makes may hold the file's own path.
        store.FilesChanged(touched);

        return new AssetMove(
            moves,
            [.. rewritten.Where(static f => f != ProjectManifestCodec.FileName).Select(Now).Order(StringComparer.Ordinal)],
            rewritten.Contains(ProjectManifestCodec.FileName),
            [.. mentions.Select(m => m with { File = Now(m.File) })],
            [.. unreadable.Select(u => u with { File = Now(u.File) })]);
    });

    /// <summary>
    /// Copies a file with those beside it; the copy gets an Asset Id of its own. Fails with a Conflict, copying nothing,
    /// when one of the new names is taken.
    /// </summary>
    public static async Task CopyAsync(AssetStore store, string from, string to)
    {
        store.RefreshIds();
        var normFrom = FilePath(store, from, "from");
        var normTo = FilePath(store, to, "to");
        RefusePassedOver(normTo, isDirectory: false, "to");
        var taken = await store.ListFilesAsync().ConfigureAwait(false);
        if (!taken.Contains(normFrom)) throw IcicleError.UnknownName("file", from, taken, "from");
        var copies = new List<(string To, byte[] Bytes)>();
        // What is beside it first, so the copy imports with it.
        foreach (var suffix in AssetSuffixes.Sidecars)
        {
            try { copies.Add((normTo + suffix, await store.ReadFileAsync(normFrom + suffix).ConfigureAwait(false))); }
            catch (NotFoundError) { }
        }
        copies.Add((normTo, await store.ReadFileAsync(normFrom).ConfigureAwait(false)));
        if (copies.Select(static c => c.To).FirstOrDefault(taken.Contains) is { } name)
            throw IcicleError.Conflict(name, "already exists");
        foreach (var (path, bytes) in copies)
            await store.WriteFileAsync(path, bytes, create: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a file, with those beside it, or a directory, and tells of the references in other documents and the lines
    /// of code that this breaks. With <paramref name="dryRun"/> it only tells. The requested Assets of the files reload, and so fail.
    /// </summary>
    public static Task<AssetDelete> DeleteAsync(AssetStore store, string path, bool dryRun = false) => store.RewritingAsync(async () =>
    {
        store.RefreshIds();
        var all = new SortedSet<string>(await store.ListFilesAsync().ConfigureAwait(false), StringComparer.Ordinal);
        var file = FilePath(store, path);
        var (files, isDirectory) = FilesAt(store, all, file, path, "path");
        if (files.FirstOrDefault(f => store.FindSource(f) is not { Source.CanRemove: true }) is { } kept)
            throw new IcicleError(IcicleErrorCodes.BadState, $"No Asset Source can delete \"{kept}\".");
        var gone = new HashSet<string>(files, StringComparer.Ordinal);

        // An id goes with the file that holds it, also when the file it belongs to stays.
        var ids = files.Select(f => store.Index.IdOf(AssetId.IdFileOf(f))).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var broken = new List<(string File, string Ref)>();
        var unreadable = new List<UnreadableFile>();
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            if (gone.Contains(holder.File)) continue;
            if (holder.Problem is { } problem) unreadable.Add(new UnreadableFile(holder.File, problem));
            broken.AddRange(holder.Refs
                .Where(r => AssetReference.TryParseParts(r)!.Target is var target && (ids.Contains(target) || gone.Contains(target)))
                .Select(r => (holder.File, r)));
        }
        string[] names = [isDirectory ? file + "/" : file, .. ids];
        var (mentions, unreadCode) = await AssetRefScan.CodeLinesAsync(store, all.Except(gone), line => names.Any(n => line.Contains(n, StringComparison.Ordinal))).ConfigureAwait(false);
        AssetDelete Told(IReadOnlyList<AssetInfo> reloaded) => new(files, broken, mentions, [.. unreadable, .. unreadCode], reloaded);
        if (dryRun) return Told([]);

        var done = new List<string>();
        try
        {
            foreach (var f in files)
            {
                await store.RemoveSourceAsync(f).ConfigureAwait(false);
                done.Add(f);
            }
        }
        catch (Exception ex)
        {
            store.RefreshIds();
            store.FilesChanged(done);
            throw new IcicleError(
                IcicleErrorCodes.BadState, $"The delete stopped part way: {ex.Message}", new JsonObject { ["done"] = JsonUtil.StringArray(done) }, innerException: ex);
        }
        store.RefreshIds();
        return Told(store.FilesChanged(gone));
    });

    /// <summary>
    /// Writes an imported Asset (<c>&lt;kind&gt;:&lt;source&gt;#&lt;name&gt;</c>) as an authored file and points the references to it, and
    /// its source file's import where the Importer can, at the file. It changes everything or, when a write fails, nothing.
    /// </summary>
    public static Task<AssetExtract> ExtractAsync(AssetStore store, string reference, string destinationPath) => store.RewritingAsync(async () =>
    {
        store.RefreshIds();
        if (AssetReference.TryParseParts(reference) is not { Name.Length: > 1 } parts)
            throw IcicleError.InvalidParams("ref", "names no Asset imported from a source file");
        var kind = store.FindKind(parts.Kind) ?? throw IcicleError.UnknownName("Asset Kind", parts.Kind, store.Kinds.Select(static k => k.Id), "ref");
        if (kind.Author is null || kind.Extensions.Count == 0)
            throw IcicleError.InvalidParams("ref", $"is of kind \"{kind.Id}\", which has no authored file format");
        var file = FilePath(store, parts.Target, "ref");
        var path = FilePath(store, destinationPath);
        if (store.FindKindForFile(path) != kind)
            throw IcicleError.InvalidParams("path", $"must end with {string.Join(" or ", kind.Extensions.Select(static e => $"\"{e}\""))}, as \"{kind.Id}\" files do");
        RefusePassedOver(path, isDirectory: false, "path");
        if ((await store.ListFilesAsync().ConfigureAwait(false)).Contains(path)) throw IcicleError.Conflict(path, "already exists");

        var found = await store.ImportFileAsync(file).ConfigureAwait(false) ?? throw IcicleError.InvalidParams("ref", "names no Asset imported from a source file");
        if (found.Result is not { } result) throw IcicleError.InvalidParams("ref", $"names a file that does not import: {found.Error}");
        var name = parts.Name[1..];
        if (!result.Assets.TryGetValue(name, out var bytes) || found.Importer.ResolveKind(name) != kind.Id)
        {
            throw IcicleError.UnknownName("Asset", reference,
                result.Assets.Keys.Where(n => found.Importer.ResolveKind(n) == kind.Id).Select(n => $"{kind.Id}:{parts.Target}#{n}"), "ref");
        }
        byte[] authored;
        try
        {
            var text = Encoding.UTF8.GetString(bytes);
            authored = kind.Author(text.TrimStart().StartsWith('{') ? JsonNode.Parse(text) : TomlParser.Parse(text), store.Registry);
        }
        catch (Exception ex)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot write \"{reference}\" as a \"{kind.Id}\" file: {ex.Message}", innerException: ex);
        }

        var id = AssetId.Derive(path, authored, store.Index.Knows);
        var made = $"{kind.Id}:{id}";
        var writes = new Dictionary<string, (string Was, string Text)>(StringComparer.Ordinal);
        foreach (var holder in await RefHolder.ReadAllAsync(store).ConfigureAwait(false))
        {
            if (holder.Unreadable is null && !holder.Text.Contains(parts.Name, StringComparison.Ordinal)) continue;
            if (holder.Rewritten(r => r.Kind == kind.Id && r.Name == parts.Name && AssetRefScan.FileOf(store, r.Target) == file ? made : null) is { } text)
                writes[holder.File] = (holder.Text, text);
        }
        JsonObject? settings = null;
        var import = file + AssetSuffixes.Import;
        await WholeAsync(store, "extract", [path, .. writes.Keys, import],
        [
            Creating(store, path, AssetId.WithAssetId(Encoding.UTF8.GetString(authored), id)),
            .. writes.Select(w => Writing(store, w.Key, w.Value.Was, w.Value.Text)),
            async () =>
            {
                if (found.Importer.Remap?.Invoke(name, made) is { } patch)
                    (settings, _) = await PatchSettingsAsync(store, found.Importer, file, patch).ConfigureAwait(false);
                // The last step: nothing after it can fail.
                return static () => Task.CompletedTask;
            },
        ]).ConfigureAwait(false);
        store.RefreshIds();
        store.FilesChanged([path, .. writes.Keys]);
        return new AssetExtract(path, made, id, [.. writes.Keys.Order(StringComparer.Ordinal)], settings);
    });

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
