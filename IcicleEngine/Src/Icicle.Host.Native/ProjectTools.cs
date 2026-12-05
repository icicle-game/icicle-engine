using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Host.Native;

public sealed record ProjectIdsResult(
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Problems);

public sealed record BakeResult(
    IReadOnlyList<string> Problems,
    int Assets,
    string? PackPath = null,
    string? HeaderSha256 = null,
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

/// <summary>Inspects, assigns, and verifies Project Asset Ids offline without starting the GPU.</summary>
public static class ProjectIds
{
    public static Task<IReadOnlyList<(string Id, string Path)>> ListAssetIdsAsync(
        string dir,
        IPlugin? gamePlugin = null,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        CancellationToken cancellationToken = default) =>
        WithProjectAppAsync(dir, gamePlugin, extraPlugins, async (app, own) =>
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

    public static Task<ProjectIdsResult> AssignProjectIdsAsync(
        string dir,
        bool fix = false,
        IPlugin? gamePlugin = null,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        CancellationToken cancellationToken = default) =>
        WithProjectAppAsync(dir, gamePlugin, extraPlugins, async (app, own) =>
        {
            var res = await AssetAssigner.AssignIdsAsync(app.Assets, new AssignIdsOptions(Fix: fix)).ConfigureAwait(false);
            var rewritten = await RewritePathRefsAsync(app.Assets, own, cancellationToken).ConfigureAwait(false);

            var changes = new List<string>();
            foreach (var a in res.Assigned)
            {
                if (!own(a.Path)) continue;
                var suffix = a.CopyOf is not null ? $" (a copy of {a.CopyOf})" : string.Empty;
                changes.Add($"{a.Id} {a.Path}{suffix}");
            }
            foreach (var file in rewritten)
                changes.Add($"Rewrote the references in {file}");

            var problems = res.Problems
                .Where(p => own(p.Path))
                .Select(static p => $"{p.Path}: {p.Problem}.")
                .ToArray();

            return new ProjectIdsResult(changes, problems);
        }, cancellationToken);

    public static Task<IReadOnlyList<string>> CheckProjectIdsAsync(
        string dir,
        IPlugin? gamePlugin = null,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        CancellationToken cancellationToken = default) =>
        WithProjectAppAsync(dir, gamePlugin, extraPlugins, async (app, own) =>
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
                if (broken.Any(b => b.Reason == "duplicate_id" && string.Equals(b.File, p.Path, StringComparison.Ordinal)))
                    continue;
                issues.Add($"{p.Path}: {p.Problem}.");
            }
            foreach (var b in broken)
                issues.Add(ProjectBaker.BrokenRefText(b));

            return (IReadOnlyList<string>)issues;
        }, cancellationToken);

    internal static async Task<List<string>> RewritePathRefsAsync(
        AssetStore store,
        Func<string, bool> own,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<string>();
        var files = await store.ListFilesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var file in files)
        {
            if (!own(file) || !AssetId.MayHoldAssetId(file, store.AuthoredEndings))
                continue;
            string text;
            try
            {
                text = Encoding.UTF8.GetString(await store.ReadFileAsync(file, cancellationToken).ConfigureAwait(false));
            }
            catch
            {
                continue;
            }
            var updated = AssetReference.RewriteStrings(text, s =>
            {
                var parts = AssetReference.TryParseParts(s);
                if (parts is null || AssetId.IsValid(parts.Target))
                    return null;
                var id = store.Index.IdOf(parts.Target);
                return id is null ? null : $"{parts.Kind}:{id}{parts.Name}";
            });
            if (updated is not null && !string.Equals(updated, text, StringComparison.Ordinal))
            {
                await store.WriteFileAsync(file, Encoding.UTF8.GetBytes(updated), cancellationToken).ConfigureAwait(false);
                rewritten.Add(file);
            }
        }
        return rewritten;
    }

    internal static async Task<T> WithProjectAppAsync<T>(
        string dir,
        IPlugin? gamePlugin,
        IReadOnlyList<PluginRef>? extraPlugins,
        Func<App, Func<string, bool>, Task<T>> use,
        CancellationToken cancellationToken)
    {
        var project = await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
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
                var codeDir = Path.Combine(project.Root, project.Manifest.CodeDir);
                loaded = GameLoader.LoadFromSource(codeDir, Path.Combine(project.Root, gameRel));
                plugin = loaded.Plugin;
            }

            var plugins = new List<PluginRef>
            {
                AssetDirectoryPlugin.Create(AssetMounts.ProjectMounts(project.Root, project.Manifest)),
                PluginRef.From(plugin),
            };
            if (extraPlugins is not null)
                plugins.AddRange(extraPlugins);

            await using var app = App.Create(new AppOptions(
                plugins,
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

    public static string BrokenRefText(BrokenAssetRef b)
    {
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
        return $"{b.File}: \"{b.Ref}\" {reason}.";
    }

    /// <summary>Imports and collects all Project assets, chunks, and Asset Ids in memory without writing loose files.</summary>
    public static async Task<CollectedContent> CollectContentAsync(
        string dir,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        IPlugin? gamePlugin = null,
        CancellationToken cancellationToken = default)
    {
        var project = await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        return await ProjectIds.WithProjectAppAsync(dir, gamePlugin, extraPlugins, async (app, own) =>
        {
            var broken = (await AssetAuthoring.FindBrokenRefsAsync(app.Assets).ConfigureAwait(false))
                .Where(b => own(b.File))
                .ToArray();
            if (broken.Length > 0)
            {
                return new CollectedContent(
                    broken.Select(BrokenRefText).ToArray(),
                    new Dictionary<string, byte[]>(),
                    new Dictionary<string, byte[]>(),
                    new Dictionary<string, string>());
            }

            var store = app.Assets;
            var allFiles = await store.ListFilesAsync(cancellationToken).ConfigureAwait(false);
            var assetsPrefix = $"{project.Manifest.AssetsDir}/";
            var codePrefix = $"{project.Manifest.CodeDir}/";

            var files = new List<string>();
            foreach (var f in allFiles)
            {
                if (f.StartsWith(assetsPrefix, StringComparison.Ordinal))
                    files.Add(f);
                else if (f.StartsWith(codePrefix, StringComparison.Ordinal) && store.IdHolderOf(f) is not null)
                    files.Add(f);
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
                catch (Exception ex)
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
            if (RuntimeFeature.IsMultithreadingSupported && Environment.ProcessorCount > 1 && files.Count > 1)
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, files.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                        CancellationToken = cancellationToken,
                    },
                    async (index, ct) =>
                    {
                        outcomes[index] = await BakeOneAsync(files[index], ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
            }
            else
            {
                for (var i = 0; i < files.Count; i++)
                    outcomes[i] = await BakeOneAsync(files[i], cancellationToken).ConfigureAwait(false);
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

            if (problems.Count > 0)
            {
                return new CollectedContent(
                    problems,
                    new Dictionary<string, byte[]>(),
                    new Dictionary<string, byte[]>(),
                    new Dictionary<string, string>());
            }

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
        }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<BakeResult> BakeAsync(
        string dir,
        string? outDir = null,
        IReadOnlyList<PluginRef>? extraPlugins = null,
        IPlugin? gamePlugin = null,
        CancellationToken cancellationToken = default,
        long? buildTimestamp = null,
        IReadOnlyDictionary<string, byte[]>? assemblies = null,
        ContentGameEntry? gameEntry = null,
        bool writePackIndex = false)
    {
        var timestamp = buildTimestamp ?? ContentPack.CurrentBuildTimestamp();
        if (timestamp <= 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid 64-bit build timestamp {timestamp} (must be positive).");

        var project = await GameLoader.OpenProjectAsync(dir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        var collected = await CollectContentAsync(dir, extraPlugins, gamePlugin, cancellationToken).ConfigureAwait(false);
        if (collected.Problems.Count > 0)
            return new BakeResult(collected.Problems, 0);

        var outputRoot = Path.GetFullPath(outDir ?? Path.Combine(project.Root, "dist"));
        var contentDir = Path.Combine(outputRoot, AssetManifest.ContentDirName);
        ContentPackStore.RejectDirectorySymlink(new DirectoryInfo(outputRoot), outputRoot);
        ContentPackStore.RejectDirectorySymlink(new DirectoryInfo(contentDir), contentDir);

        var packFileName = $"base-{timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)}{ContentPack.FileExtension}";
        var packPath = Path.Combine(contentDir, packFileName);
        var priorBasePacks = Directory.Exists(contentDir)
            ? Directory.GetFiles(contentDir, $"base-*{ContentPack.FileExtension}", SearchOption.TopDirectoryOnly)
            : [];

        var (header, _) = await ContentPackStore.WritePackAtomicAsync(
            packPath,
            new ContentPackWriteRequest
            {
                BuildTimestamp = timestamp,
                Assets = collected.Assets,
                Ids = collected.Ids,
                Chunks = collected.Chunks.Count > 0 ? collected.Chunks : null,
                Assemblies = assemblies is { Count: > 0 } ? assemblies : null,
                GameEntry = gameEntry,
            },
            privateKeyPem: null,
            cancellationToken).ConfigureAwait(false);

        // Remove superseded base-*.icpak archives after atomic write so re-baking cannot revive deleted assets.
        var pathCmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var oldPack in priorBasePacks)
        {
            if (string.Equals(Path.GetFullPath(oldPack), packPath, pathCmp))
                continue;
            File.Delete(oldPack);
            var oldSig = oldPack + ContentPack.SignatureExtension;
            if (File.Exists(oldSig))
                File.Delete(oldSig);
        }

        if (writePackIndex)
        {
            var indexPath = Path.Combine(contentDir, ContentPack.IndexFileName);
            ContentPackStore.RejectSymlink(indexPath, "content pack index");
            var indexJson = ContentPack.FormatPackIndex([packFileName]);
            await AtomicFile.WriteWholeAsync(indexPath, Utf8NoBom.GetBytes(indexJson), cancellationToken).ConfigureAwait(false);
        }

        return new BakeResult([], collected.Assets.Count, packPath, header.HeaderSha256Hex, timestamp);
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
        if (normalized.Split('/').Any(AssetId.IsPassedOver))
            throw IcicleError.InvalidParams("folder", "is in a dot directory or node_modules, where no Asset is found");

        string destDir;
        try
        {
            destDir = new RootFs(root, new RootFsOptions(Label: "Project")).Inside(normalized);
        }
        catch (Exception ex)
        {
            throw IcicleError.InvalidParams("folder", $"cannot be imported into: {ex.Message.TrimEnd('.')}");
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

            Directory.CreateDirectory(destDir);
            var (stem, ext) = SplitEnding(Path.GetFileName(source), claimedEndings);
            for (var n = 1; ; n++)
            {
                var fileName = n == 1 ? $"{stem}{ext}" : $"{stem}-{n}{ext}";
                var targetPath = Path.Combine(destDir, fileName);
                try
                {
                    await using var dst = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
                    imported.Add(new ImportedFile(source, $"{normalized}/{fileName}"));
                    break;
                }
                catch (IOException) when (File.Exists(targetPath))
                {
                    continue;
                }
                catch (Exception ex)
                {
                    failed.Add(new FailedImport(source, ex.Message));
                    break;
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

public sealed record PublishStageOptions(
    string ProjectDir,
    string OutDir,
    string Suffix,
    string? Name = null,
    bool Bake = true,
    IPlugin? GamePlugin = null,
    IReadOnlyList<PluginRef>? ExtraPlugins = null);

public sealed class PublishStageContext(
    string projectDir,
    OpenedProject opened,
    string name,
    string outRoot,
    string outputDir,
    bool shouldBake,
    IPlugin? gamePlugin,
    IReadOnlyList<PluginRef>? extraPlugins)
{
    public string ProjectDir { get; } = projectDir;
    public OpenedProject Opened { get; } = opened;
    public string Name { get; } = name;
    public string OutRoot { get; } = outRoot;
    public string OutputDir { get; } = outputDir;
    public bool ShouldBake { get; } = shouldBake;

    public async Task<BakeResult> BakeIntoAsync(
        string destDir,
        CancellationToken cancellationToken = default,
        long? buildTimestamp = null,
        IReadOnlyDictionary<string, byte[]>? assemblies = null,
        ContentGameEntry? gameEntry = null,
        bool writePackIndex = false)
    {
        var result = await ProjectBaker.BakeAsync(
            ProjectDir,
            destDir,
            extraPlugins,
            gamePlugin,
            cancellationToken,
            buildTimestamp,
            assemblies,
            gameEntry,
            writePackIndex: writePackIndex).ConfigureAwait(false);
        if (result.Problems.Count > 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join('\n', result.Problems));
        return result;
    }
}

/// <summary>Validates a publish staging target and rolls back partial outputs on failure.</summary>
public static class PublishStage
{
    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool ContainsPath(string parent, string child)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
        return string.Equals(p, c, PathCmp) ||
            c.StartsWith(p + Path.DirectorySeparatorChar, PathCmp);
    }

    public static async Task<T> WithPublishTargetAsync<T>(
        PublishStageOptions options,
        Func<PublishStageContext, Task<T>> run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(run);

        var projectDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.ProjectDir));
        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{projectDir}\" is not a Project.");

        var name = string.IsNullOrEmpty(options.Name) ? Path.GetFileName(projectDir) : options.Name;
        ValidateStageSegment(name, "bundle name");
        ValidateStageSegment(options.Suffix, "publish target suffix");
        var outRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutDir));
        var outputDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(outRoot, $"{name}-{options.Suffix}")));
        if (string.Equals(outRoot, outputDir, PathCmp) || !ContainsPath(outRoot, outputDir))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Output directory \"{outputDir}\" escapes \"{outRoot}\".");
        }

        if (ContainsPath(outputDir, projectDir))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Output directory \"{outputDir}\" cannot contain the Project directory.");
        }

        var hadOutRoot = Directory.Exists(outRoot);
        var hadOutputDir = Directory.Exists(outputDir);
        var stage = new PublishStageContext(
            projectDir, opened, name, outRoot, outputDir, options.Bake, options.GamePlugin, options.ExtraPlugins);

        try
        {
            return await run(stage).ConfigureAwait(false);
        }
        catch
        {
            if (!hadOutputDir)
            {
                try
                {
                    if (Directory.Exists(outputDir))
                        Directory.Delete(outputDir, recursive: true);
                }
                catch
                {
                    // Preserve original publish error during rollback.
                }
            }
            if (!hadOutRoot)
            {
                try
                {
                    if (Directory.Exists(outRoot) && !Directory.EnumerateFileSystemEntries(outRoot).Any())
                        Directory.Delete(outRoot, recursive: false);
                }
                catch
                {
                    // Preserve original publish error during rollback.
                }
            }
            throw;
        }
    }

    private static void ValidateStageSegment(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value is "." or ".." ||
            value.Contains("..", StringComparison.Ordinal) ||
            value.Contains('/', StringComparison.Ordinal) ||
            value.Contains('\\', StringComparison.Ordinal) ||
            value.Contains('\0', StringComparison.Ordinal))
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid {label} \"{value}\".");
        }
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
                    var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri.Replace(",", "%2C", StringComparison.Ordinal);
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
