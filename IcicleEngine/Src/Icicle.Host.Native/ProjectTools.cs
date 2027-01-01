using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Host.Native;

public sealed record ProjectIdsResult(
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Problems);

public sealed record BakeResult(
    IReadOnlyList<string> Problems,
    int Assets,
    string? PackPath = null,
    long? BuildTimestamp = null);

public sealed record CollectedContent(
    IReadOnlyList<string> Problems,
    IReadOnlyDictionary<string, byte[]> Assets,
    IReadOnlyDictionary<string, byte[]> Chunks,
    IReadOnlyDictionary<string, string> Ids);

public sealed record ImportedFile(string Source, string Path);
public sealed record FailedImport(string Source, string Error);

public sealed record ImportFilesResult(
    IReadOnlyList<ImportedFile> Imported,
    IReadOnlyList<FailedImport> Failed)
{
    public JsonObject ToJson()
    {
        var importedArr = new JsonArray();
        foreach (var item in Imported)
            importedArr.Add((JsonNode?)new JsonObject { ["source"] = item.Source, ["path"] = item.Path });
        var failedArr = new JsonArray();
        foreach (var item in Failed)
            failedArr.Add((JsonNode?)new JsonObject { ["source"] = item.Source, ["error"] = item.Error });
        return new JsonObject { ["imported"] = importedArr, ["failed"] = failedArr };
    }
}

/// <summary>Inspects, assigns, and verifies Project Asset Ids and the Project's storage ID offline without starting the GPU.</summary>
public static class ProjectIds
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static Task<IReadOnlyList<(string Id, string Path)>> ListAssetIdsAsync(
        string dir,
        IPlugin? gamePlugin = null,
        EnginePlugins? engine = null,
        CancellationToken cancellationToken = default) =>
        WithProjectAppAsync(dir, gamePlugin, engine, async (app, own) =>
        {
            var files = await app.Assets.ListFilesAsync(cancellationToken).ConfigureAwait(false);
            var list = new List<(string Id, string Path)>();
            foreach (var path in files)
            {
                if (!own(path)) continue;
                var id = app.Assets.Index.IdOf(path);
                if (id is not null)
                    list.Add((id, path));
            }
            return (IReadOnlyList<(string Id, string Path)>)list;
        }, cancellationToken);

    /// <summary>Assigns missing Asset Ids; <paramref name="fix"/> also settles copied Asset Ids and gives a Project Manifest without <c>settings.storageId</c> a fresh one first.</summary>
    public static async Task<ProjectIdsResult> AssignProjectIdsAsync(
        string dir,
        bool fix = false,
        IPlugin? gamePlugin = null,
        EnginePlugins? engine = null,
        CancellationToken cancellationToken = default)
    {
        string? gave = null;
        if (fix && await WithStorageIdAsync(dir, cancellationToken).ConfigureAwait(false) is { } added)
        {
            await AtomicFile.WriteWholeAsync(added.Path, Utf8NoBom.GetBytes(added.Text), cancellationToken).ConfigureAwait(false);
            gave = $"Gave {ProjectManifestCodec.FileName} its settings.storageId";
        }
        var result = await AssignAssetIdsAsync(dir, fix, gamePlugin, engine, cancellationToken).ConfigureAwait(false);
        return gave is null ? result : result with { Changes = [gave, .. result.Changes] };
    }

    private static Task<ProjectIdsResult> AssignAssetIdsAsync(
        string dir,
        bool fix,
        IPlugin? gamePlugin,
        EnginePlugins? engine,
        CancellationToken cancellationToken) =>
        WithProjectAppAsync(dir, gamePlugin, engine, async (app, own) =>
        {
            var res = await AssetAuthoring.AssignIdsAsync(app.Assets, new AssignIdsOptions(Fix: fix)).ConfigureAwait(false);

            var changes = new List<string>();
            foreach (var a in res.Assigned)
            {
                if (!own(a.Path)) continue;
                var suffix = a.CopyOf is not null ? $" (a copy of {a.CopyOf})" : string.Empty;
                changes.Add($"{a.Id} {a.Path}{suffix}");
            }
            foreach (var file in res.Rewritten.Where(own))
                changes.Add($"Rewrote the references in {file}");

            var problems = res.Problems
                .Where(p => own(p.Path))
                .Select(static p => $"{p.Path}: {p.Problem}.")
                .ToArray();

            return new ProjectIdsResult(changes, problems);
        }, cancellationToken);

    /// <summary>What is left to settle; a Project Manifest without <c>settings.storageId</c> is the only problem reported, since the Project cannot open.</summary>
    public static async Task<IReadOnlyList<string>> CheckProjectIdsAsync(
        string dir,
        IPlugin? gamePlugin = null,
        EnginePlugins? engine = null,
        CancellationToken cancellationToken = default)
    {
        if (await WithStorageIdAsync(dir, cancellationToken).ConfigureAwait(false) is not null)
            return [$"{ProjectManifestCodec.FileName}: has no settings.storageId."];
        return await CheckAssetIdsAsync(dir, gamePlugin, engine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The Project Manifest's path and its text with a fresh storage ID, when it has none.</summary>
    private static async Task<(string Path, string Text)?> WithStorageIdAsync(string dir, CancellationToken cancellationToken)
    {
        var path = Path.Combine(dir, ProjectManifestCodec.FileName);
        if (!File.Exists(path)) return null;
        var text = ProjectManifestCodec.AddStorageId(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        return text is null ? null : (path, text);
    }

    private static Task<IReadOnlyList<string>> CheckAssetIdsAsync(
        string dir,
        IPlugin? gamePlugin,
        EnginePlugins? engine,
        CancellationToken cancellationToken) =>
        WithProjectAppAsync(dir, gamePlugin, engine, async (app, own) =>
        {
            var res = await AssetAssigner.AssignIdsAsync(app.Assets, new AssignIdsOptions(DryRun: true)).ConfigureAwait(false);
            var broken = (await AssetAuthoring.FindBrokenRefsAsync(app.Assets).ConfigureAwait(false))
                .Where(b => own(b.File))
                .ToArray();

            var issues = new List<string>();
            foreach (var a in res.Assigned)
            {
                if (!own(a.Path)) continue;
                issues.Add(a.CopyOf is not null
                    ? $"{a.Path}: is a copy of {a.CopyOf} with its Asset Id."
                    : $"{a.Path}: has no Asset Id.");
            }
            foreach (var p in res.Problems)
            {
                if (!own(p.Path)) continue;
                // Told as a broken reference.
                if (broken.Any(b => b.Reason is "duplicate_id" or "unreadable" && string.Equals(b.File, p.Path, StringComparison.Ordinal)))
                    continue;
                issues.Add($"{p.Path}: {p.Problem}.");
            }
            foreach (var b in broken)
            {
                if (b.Reason != "duplicate_id" || !res.Assigned.Any(a => a.CopyOf is not null && b.Candidates!.Contains(a.Path)))
                    issues.Add(ProjectBaker.BrokenRefText(b));
            }

            return (IReadOnlyList<string>)issues;
        }, cancellationToken);

    internal static async Task<T> WithProjectAppAsync<T>(
        string dir,
        IPlugin? gamePlugin,
        EnginePlugins? engine,
        Func<App, Func<string, bool>, Task<T>> use,
        CancellationToken cancellationToken,
        OpenedProject? openedProject = null)
    {
        var project = openedProject
            ?? await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        LoadedGameRevision? loaded = null;
        try
        {
            IPlugin plugin;
            if (gamePlugin is not null)
            {
                plugin = gamePlugin;
            }
            else
            {
                string gameRel;
                try
                {
                    gameRel = await project.GetGamePathAsync().ConfigureAwait(false);
                }
                catch (IcicleError err) when (err.Candidates is { Count: > 0 })
                {
                    gameRel = err.Candidates[0];
                }
                loaded = GameLoader.LoadFromSource(GameSource.Of(project, gameRel));
                plugin = loaded.Plugin;
            }

            var chosen = (engine ?? EnginePlugins.None).Choose(plugin, project.Manifest, StoragePlugin.Instance, AssetDirectoryPlugin.Create(AssetMounts.ProjectMounts(project.Root, project.Manifest)));
            await using var app = App.Create(new AppOptions(
                chosen.Plugins,
                Configure: chosen.Options,
                OffPluginsOf: chosen.OffPluginsOf,
                Host: new NativeHost(new NativeHostOptions { Root = project.Root }),
                ExecutorMode: ExecutorMode.Single));
            await app.Assets.StartIdsAsync(cancellationToken).ConfigureAwait(false);
            return await use(app, AssetMounts.OwnFile(project.Manifest)).ConfigureAwait(false);
        }
        finally
        {
            loaded?.Unload();
        }
    }
}

/// <summary>Offline asset packager producing immutable <c>content/base-&lt;timestamp&gt;.icpak</c> archives.</summary>
public static class ProjectBaker
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>A broken reference in a line: where it is, why it is broken, and what would mend it.</summary>
    public static string BrokenRefText(BrokenAssetRef b)
    {
        if (b.Problem is not null) return $"{b.File}: {b.Problem}.";
        var reason = b.Reason switch
        {
            "unknown_kind" => "names no registered Asset Kind",
            "unknown_id" => "names an Asset Id no file has",
            "duplicate_id" => "is an Asset Id several files have",
            "path_ref" => "names a file by its path",
            "missing_file" => "names a missing file",
            "missing_asset" => "names an Asset its file does not make",
            "wrong_kind" => "names an Asset of another kind",
            _ => b.Reason,
        };
        var at = b.Line is { } line ? $"{b.File}:{line}" : b.File;
        var path = b.Path is null || b.Ref!.Contains(b.Path, StringComparison.Ordinal) ? "" : $" ({b.Path})";
        var others = b.Candidates is { Count: > 0 } ? $": {string.Join(", ", b.Candidates)}" : "";
        var fix = b.Fix is null ? "" : $"; write \"{b.Fix}\"";
        return $"{at}: \"{b.Ref}\"{path} {reason}{others}{fix}.";
    }

    /// <summary>Imports and collects Project assets, chunks, and Asset Ids in memory without writing loose files.</summary>
    /// <param name="imported">Told from any thread, after each file, how many are imported and how many there are.</param>
    public static async Task<CollectedContent> CollectContentAsync(
        string dir,
        EnginePlugins? engine = null,
        IPlugin? gamePlugin = null,
        CancellationToken cancellationToken = default,
        Func<string, bool>? includeAsset = null,
        OpenedProject? openedProject = null,
        Action<int, int>? imported = null)
    {
        var project = openedProject
            ?? await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        return await ProjectIds.WithProjectAppAsync(dir, gamePlugin, engine, async (app, own) =>
        {
            bool Included(string file) => own(file) && (includeAsset is null || includeAsset(file));
            static CollectedContent Wrong(IReadOnlyList<string> problems) =>
                new(problems, new Dictionary<string, byte[]>(), new Dictionary<string, byte[]>(), new Dictionary<string, string>());

            // First, for what a Plugin that is off does not register also breaks references.
            if (await AssetAuthoring.FindUnregisteredAsync(app, Included).ConfigureAwait(false) is { Count: > 0 } unregistered)
                return Wrong(unregistered);
            var broken = (await AssetAuthoring.FindBrokenRefsAsync(app.Assets).ConfigureAwait(false)).Where(b => Included(b.File)).ToArray();
            if (broken.Length > 0) return Wrong(broken.Select(BrokenRefText).ToArray());

            var store = app.Assets;
            var allFiles = await store.ListFilesAsync(cancellationToken).ConfigureAwait(false);
            var assetsPrefix = $"{project.Manifest.AssetsDir}/";
            var codePrefix = $"{project.Manifest.CodeDir}/";

            var files = new List<string>();
            foreach (var f in allFiles)
            {
                if (f.StartsWith(assetsPrefix, StringComparison.Ordinal))
                {
                    if (includeAsset is null || includeAsset(f))
                        files.Add(f);
                }
                else if (includeAsset is null && f.StartsWith(codePrefix, StringComparison.Ordinal) && store.IdHolderOf(f) is not null)
                {
                    files.Add(f);
                }
            }

            files.Sort(StringComparer.Ordinal);

            var collectedAssets = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            var collectedChunks = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            var problems = new List<string>();
            var mappers = app.Registry.GetEntries(MaterialMapperDefinition.Kind)
                .Where(static e => e.Enabled)
                .Select(static e => e.Value)
                .ToArray();

            async Task<(List<(string Key, byte[] Bytes)>? Assets, List<(string Key, byte[] Bytes)>? Chunks, List<string>? Errors)> BakeOneAsync(
                string file,
                CancellationToken ct)
            {
                if (AssetId.IsSidecar(file)) return default;
                var kind = store.FindKindForFile(file);
                if (kind is { IsCode: true }) return default;

                var importer = store.FindImporterForFile(file);
                if (importer is null)
                {
                    var raw = await store.ReadFileAsync(file, ct).ConfigureAwait(false);
                    return ([(file, raw)], null, null);
                }

                ImportResult imported;
                try
                {
                    imported = await ImportPipeline.ImportAssetAsync(
                        importer,
                        file,
                        p => store.ReadFileAsync(p, ct),
                        mappers,
                        k => store.FindKind(k)?.BakedVersion ?? 0).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (null, null, [$"\"{file}\" failed to import: {ex.Message}"]);
                }

                var localAssets = new List<(string Key, byte[] Bytes)>(imported.Assets.Count);
                foreach (var (name, bytes) in imported.Assets)
                {
                    var key = name.Length == 0 ? file : $"{file}#{name}";
                    localAssets.Add((key, bytes));
                }

                List<(string Key, byte[] Bytes)>? localChunks = null;
                List<string>? localErrors = null;
                if (imported.ChunkIds is { Count: > 0 } chunkIds)
                {
                    localChunks = new List<(string Key, byte[] Bytes)>(chunkIds.Count);
                    foreach (var chunkId in chunkIds)
                    {
                        byte[]? chunkBytes = null;
                        if (imported.Chunks is not null)
                            imported.Chunks.TryGetValue(chunkId, out chunkBytes);
                        chunkBytes ??= await store.ReadChunkAsync(file, chunkId, ct).ConfigureAwait(false);
                        if (chunkBytes is null)
                        {
                            (localErrors ??= []).Add($"\"{file}\" is missing emitted chunk \"{chunkId}\".");
                            continue;
                        }
                        localChunks.Add(($"{file}#{chunkId}", chunkBytes));
                    }
                }

                return (localAssets, localChunks, localErrors);
            }

            var outcomes = new (List<(string Key, byte[] Bytes)>? Assets, List<(string Key, byte[] Bytes)>? Chunks, List<string>? Errors)[files.Count];
            var done = 0;
            async Task BakeAtAsync(int index, CancellationToken ct)
            {
                outcomes[index] = await BakeOneAsync(files[index], ct).ConfigureAwait(false);
                imported?.Invoke(Interlocked.Increment(ref done), files.Count);
            }

            if (RuntimeFeature.IsMultithreadingSupported && Environment.ProcessorCount > 1 && files.Count > 1)
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, files.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                        CancellationToken = cancellationToken,
                    },
                    async (index, ct) => await BakeAtAsync(index, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                for (var i = 0; i < files.Count; i++)
                    await BakeAtAsync(i, cancellationToken).ConfigureAwait(false);
            }

            foreach (var (localAssets, localChunks, localErrors) in outcomes)
            {
                if (localErrors is not null)
                    problems.AddRange(localErrors);
                if (localAssets is not null)
                {
                    foreach (var (key, bytes) in localAssets)
                        collectedAssets[key] = bytes;
                }
                if (localChunks is not null)
                {
                    foreach (var (key, bytes) in localChunks)
                        collectedChunks[key] = bytes;
                }
            }

            if (problems.Count > 0) return Wrong(problems);

            var ids = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in collectedAssets.Keys)
            {
                var hashIdx = key.IndexOf('#');
                var sourceFile = hashIdx < 0 ? key : key[..hashIdx];
                if (ids.ContainsKey(sourceFile)) continue;
                var id = store.Index.IdOf(sourceFile) ?? store.Index.HeldBy(sourceFile);
                if (id is not null)
                    ids[sourceFile] = id;
            }

            return new CollectedContent([], collectedAssets, collectedChunks, ids);
        }, cancellationToken, project).ConfigureAwait(false);
    }

    /// <summary>What the Scenes and State Trees of a Project name that its App cannot load, for a publish that ships the files as they are.</summary>
    public static Task<IReadOnlyList<string>> CheckAsync(
        string dir, EnginePlugins? engine, IPlugin? gamePlugin, OpenedProject openedProject, CancellationToken cancellationToken) =>
        ProjectIds.WithProjectAppAsync(dir, gamePlugin, engine, static (app, own) => AssetAuthoring.FindUnregisteredAsync(app, own), cancellationToken, openedProject);

    /// <param name="buildCode">Builds the assemblies that go into the pack, once the content is known to be good.</param>
    /// <param name="packs">How the program that the pack is for finds it. One that goes by the list gets that as well.</param>
    /// <param name="codeHash">The <see cref="GameSource.Hash"/> of a Game for several players.</param>
    /// <param name="fonts">Whether the program has the built-in fonts.</param>
    /// <param name="imported"><inheritdoc cref="CollectContentAsync" path="/param[@name='imported']"/></param>
    public static async Task<BakeResult> BakeAsync(
        string dir,
        string? outDir = null,
        EnginePlugins? engine = null,
        IPlugin? gamePlugin = null,
        CancellationToken cancellationToken = default,
        long? buildTimestamp = null,
        Func<Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)>>? buildCode = null,
        ContentPackLookup packs = ContentPackLookup.Folder,
        OpenedProject? openedProject = null,
        string? codeHash = null,
        Action<int, int>? imported = null,
        bool fonts = false)
    {
        var timestamp = buildTimestamp ?? ContentPack.CurrentBuildTimestamp();
        if (timestamp <= 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid 64-bit build timestamp {timestamp} (must be positive).");

        var project = openedProject
            ?? await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        var collected = await CollectContentAsync(dir, engine, gamePlugin, cancellationToken, openedProject: project, imported: imported).ConfigureAwait(false);
        if (collected.Problems.Count > 0)
            return new BakeResult(collected.Problems, 0);
        var code = buildCode is null ? default : await buildCode().ConfigureAwait(false);

        var outputRoot = Path.GetFullPath(outDir ?? Path.Combine(project.Root, "dist"));
        var contentDir = Path.Combine(outputRoot, AssetManifest.ContentDirName);

        var packFileName = $"base-{timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)}{ContentPack.FileExtension}";
        var packPath = Path.Combine(contentDir, packFileName);
        var priorBasePacks = Directory.Exists(contentDir)
            ? Directory.GetFiles(contentDir, $"base-*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly)
            : [];

        _ = await ContentPackStore.WritePackAtomicAsync(
            packPath,
            new ContentPackWriteRequest
            {
                BuildTimestamp = timestamp,
                Assets = collected.Assets,
                Ids = collected.Ids,
                Chunks = collected.Chunks.Count > 0 ? collected.Chunks : null,
                Assemblies = code.Assemblies,
                GameEntry = code.GameEntry,
                Release = new(
                    project.Manifest.Plugins ?? [],
                    typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "",
                    CodeInPacks: buildCode is not null,
                    fonts,
                    packs),
                Code = codeHash,
            },
            cancellationToken).ConfigureAwait(false);

        // Remove superseded base-*.icpak archives after atomic write so re-baking cannot revive deleted assets.
        foreach (var oldPack in priorBasePacks)
        {
            if (string.Equals(Path.GetFullPath(oldPack), packPath, PathCase.Comparison))
                continue;
            File.Delete(oldPack);
        }

        if (packs == ContentPackLookup.Listed)
            await ContentPackStore.WriteIndexAsync(contentDir, [packFileName], cancellationToken).ConfigureAwait(false);

        return new BakeResult([], collected.Assets.Count, packPath, timestamp);
    }
}

/// <summary>Copies external files into a Project directory with unique <c>-2/-3</c> collision suffixes.</summary>
public static class FileImporter
{
    public static async Task<ImportFilesResult> ImportAsync(
        string root,
        IReadOnlyList<string> dirs,
        IReadOnlyList<string> paths,
        string folder,
        IReadOnlyList<string>? claimedEndings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentNullException.ThrowIfNull(dirs);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(folder);

        var normalized = NormalizePosix(folder);
        var matchDir = dirs.FirstOrDefault(d =>
            string.Equals(normalized, d, StringComparison.Ordinal) ||
            normalized.StartsWith($"{d}/", StringComparison.Ordinal));
        if (matchDir is null)
        {
            var names = string.Join(" or ", dirs.Select(d => $"\"{d}\""));
            throw IcicleError.InvalidParams("folder", $"must be {names} or a directory in it, not \"{folder}\"");
        }
        if (normalized.Split('/').FirstOrDefault(AssetId.IsPassedOver) is { } unseen)
            throw IcicleError.InvalidParams("folder", $"is in a \"{unseen}\" directory, where no Asset is found");

        string destDir;
        if (string.Equals(normalized, matchDir, StringComparison.Ordinal))
        {
            destDir = Path.Combine(root, normalized);
        }
        else
        {
            var sub = normalized[(matchDir.Length + 1)..];
            try
            {
                destDir = new RootFs(Path.Combine(root, matchDir), new RootFsOptions(Label: "Project")).Inside(sub);
            }
            catch (Exception ex)
            {
                throw IcicleError.InvalidParams("folder", $"cannot be imported into: {ex.Message.TrimEnd('.')}");
            }
        }

        var imported = new List<ImportedFile>();
        var failed = new List<FailedImport>();
        foreach (var source in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathRooted(source))
            {
                failed.Add(new FailedImport(source, $"\"{source}\" is not an absolute path."));
                continue;
            }
            if (!File.Exists(source))
            {
                failed.Add(new FailedImport(source, $"Source file \"{source}\" does not exist."));
                continue;
            }

            // Open the source first so only a CreateNew name collision picks the next free name.
            FileStream src;
            try
            {
                src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (Exception ex)
            {
                failed.Add(new FailedImport(source, ex.Message));
                continue;
            }
            await using (src)
            {
                var (stem, ext) = SplitEnding(Path.GetFileName(source), claimedEndings);
                FileStream dst;
                string fileName, targetPath;
                try
                {
                    Directory.CreateDirectory(destDir);
                    for (var n = 1; ; n++)
                    {
                        fileName = n == 1 ? $"{stem}{ext}" : $"{stem}-{n}{ext}";
                        targetPath = Path.Combine(destDir, fileName);
                        try
                        {
                            dst = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            break;
                        }
                        catch (IOException) when (File.Exists(targetPath))
                        {
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed.Add(new FailedImport(source, ex.Message));
                    continue;
                }

                try
                {
                    await using (dst)
                        await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
                    imported.Add(new ImportedFile(source, $"{normalized}/{fileName}"));
                }
                catch (Exception ex)
                {
                    File.Delete(targetPath);
                    if (ex is OperationCanceledException) throw;
                    failed.Add(new FailedImport(source, ex.Message));
                }
            }
        }

        return new ImportFilesResult(imported, failed);
    }

    private static (string Stem, string Ext) SplitEnding(string fileName, IReadOnlyList<string>? claimedEndings)
    {
        if (claimedEndings is { Count: > 0 })
        {
            string? longest = null;
            foreach (var e in claimedEndings)
            {
                if (fileName.Length > e.Length &&
                    fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase) &&
                    (longest is null || e.Length > longest.Length))
                {
                    longest = e;
                }
            }
            if (longest is not null)
                return (fileName[..^longest.Length], fileName[^longest.Length..]);
        }

        var dot = fileName.LastIndexOf('.');
        return dot > 0 ? (fileName[..dot], fileName[dot..]) : (fileName, string.Empty);
    }

    private static string NormalizePosix(string path)
    {
        var segs = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == ".." && segs.Count > 0 && segs[^1] != "..") segs.RemoveAt(segs.Count - 1);
            else segs.Add(part);
        }
        return string.Join('/', segs);
    }
}

public sealed record ProcessLaunchResult(int? ExitCode, string Stdout);

public delegate Task<ProcessLaunchResult> ProcessLauncher(
    string command,
    IReadOnlyList<string> args,
    bool stayDetached = false,
    CancellationToken cancellationToken = default);

/// <summary>OS file manager, external code editor, and native file dialog abstraction.</summary>
public interface ISystemFiles
{
    Task RevealAsync(string path, bool isDirectory, CancellationToken cancellationToken = default);
    Task OpenCodeAsync(string path, string projectRoot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> PickFilesAsync(bool folder = false, bool multiple = false, CancellationToken cancellationToken = default);
}

/// <summary>Cross-platform <see cref="ISystemFiles"/> factory launching OS utilities without a shell.</summary>
public static class SystemFiles
{
    public static ISystemFiles Create(
        OSPlatform? platform = null,
        ProcessLauncher? launch = null,
        string? codeEditor = null) =>
        new DefaultSystemFiles(
            platform ?? CurrentPlatform(),
            launch ?? SpawnAsync,
            codeEditor ?? Environment.GetEnvironmentVariable("ICICLE_CODE_EDITOR"));

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }

    private static async Task<ProcessLaunchResult> SpawnAsync(
        string command,
        IReadOnlyList<string> args,
        bool stayDetached,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = !stayDetached,
            RedirectStandardError = false,
            CreateNoWindow = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var proc = Process.Start(psi)
            ?? throw new FileNotFoundException($"Could not start \"{command}\".");

        if (stayDetached)
            return new ProcessLaunchResult(null, string.Empty);

        using (proc)
        {
            var stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return new ProcessLaunchResult(proc.ExitCode, stdout);
        }
    }

    private sealed class DefaultSystemFiles(
        OSPlatform platform,
        ProcessLauncher launch,
        string? editor) : ISystemFiles
    {
        public async Task RevealAsync(string path, bool isDirectory, CancellationToken ct = default)
        {
            if (platform == OSPlatform.Windows)
            {
                await launch("explorer.exe", isDirectory ? [path] : ["/select,", path], false, ct).ConfigureAwait(false);
                return;
            }
            if (platform == OSPlatform.OSX)
            {
                await launch("open", isDirectory ? [path] : ["-R", path], false, ct).ConfigureAwait(false);
                return;
            }
            if (!isDirectory)
            {
                try
                {
                    var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri;
                    var res = await launch("dbus-send", [
                        "--session",
                        "--print-reply",
                        "--dest=org.freedesktop.FileManager1",
                        "/org/freedesktop/FileManager1",
                        "org.freedesktop.FileManager1.ShowItems",
                        $"array:string:{uri}",
                        "string:",
                    ], false, ct).ConfigureAwait(false);
                    if (res.ExitCode == 0) return;
                }
                catch
                {
                    // Fall back to xdg-open on the containing folder.
                }
            }
            await launch("xdg-open", [isDirectory ? path : (Path.GetDirectoryName(path) ?? path)], false, ct).ConfigureAwait(false);
        }

        public async Task OpenCodeAsync(string path, string projectRoot, CancellationToken ct = default)
        {
            if (!string.IsNullOrEmpty(editor))
            {
                await launch(editor, [path], true, ct).ConfigureAwait(false);
                return;
            }
            if (platform == OSPlatform.Windows)
            {
                await launch("rundll32.exe", ["shell32.dll,OpenAs_RunDLL", path], true, ct).ConfigureAwait(false);
                return;
            }
            try
            {
                await launch("code", [projectRoot, path], true, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNotInstalled(ex))
            {
                if (platform == OSPlatform.OSX)
                    await launch("open", ["-t", path], true, ct).ConfigureAwait(false);
                else
                    await launch("xdg-open", [path], true, ct).ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<string>> PickFilesAsync(bool folder = false, bool multiple = false, CancellationToken ct = default)
        {
            if (platform == OSPlatform.Windows)
            {
                var body = folder
                    ? "$d = New-Object System.Windows.Forms.FolderBrowserDialog; if ($d.ShowDialog() -eq 'OK') { $d.SelectedPath }"
                    : $"$d = New-Object System.Windows.Forms.OpenFileDialog; $d.Multiselect = ${(multiple ? "true" : "false")}; if ($d.ShowDialog() -eq 'OK') {{ $d.FileNames }}";
                return await RunDialogAsync("powershell.exe", [
                    "-NoProfile", "-STA", "-Command",
                    $"Add-Type -AssemblyName System.Windows.Forms; {body}",
                ], ct).ConfigureAwait(false);
            }
            if (platform == OSPlatform.OSX)
            {
                return await RunDialogAsync("osascript", [
                    "-e", folder ? "set picked to {choose folder}" : $"set picked to (choose file{(multiple ? " with multiple selections allowed" : string.Empty)})",
                    "-e", "if class of picked is not list then set picked to {picked}",
                    "-e", "set out to \"\"",
                    "-e", "repeat with p in picked",
                    "-e", "set out to out & POSIX path of p & linefeed",
                    "-e", "end repeat",
                    "-e", "out",
                ], ct).ConfigureAwait(false);
            }

            try
            {
                var zArgs = new List<string> { "--file-selection" };
                if (folder) zArgs.Add("--directory");
                else if (multiple) { zArgs.Add("--multiple"); zArgs.Add("--separator=\n"); }
                return await RunDialogAsync("zenity", zArgs, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNotInstalled(ex))
            {
                // Fall back to kdialog.
            }

            try
            {
                var kArgs = folder
                    ? new[] { "--getexistingdirectory", "." }
                    : (multiple ? new[] { "--getopenfilename", ".", "--multiple", "--separate-output" } : ["--getopenfilename", "."]);
                return await RunDialogAsync("kdialog", kArgs, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNotInstalled(ex))
            {
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    "The system has no file dialog to show: install zenity or kdialog.",
                    hint: "host.import_files copies files in by their paths without a dialog.",
                    innerException: ex);
            }
        }

        private async Task<IReadOnlyList<string>> RunDialogAsync(string cmd, IReadOnlyList<string> args, CancellationToken ct)
        {
            var res = await launch(cmd, args, false, ct).ConfigureAwait(false);
            if (res.ExitCode != 0) return [];
            return res.Stdout
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool IsNotInstalled(Exception ex) =>
            ex is FileNotFoundException or System.ComponentModel.Win32Exception;
    }
}
