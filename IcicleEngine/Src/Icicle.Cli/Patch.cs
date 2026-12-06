using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli;

public sealed record BuildPatchOptions
{
    public required string ProjectDir { get; init; }
    /// <summary>Base published bundle directory (containing <c>content/*.icpak</c>), directory of <c>*.icpak</c> files, or single <c>.icpak</c> file.</summary>
    public required string BasePath { get; init; }
    /// <summary>Output directory (writes <c>patch-&lt;timestamp&gt;.icpak</c>) or explicit destination <c>.icpak</c> file path.</summary>
    public required string OutPath { get; init; }
    /// <summary>Optional positive 64-bit build timestamp (defaults to current UTC Unix ms); must be strictly greater than the base highest build timestamp.</summary>
    public long? BuildTimestamp { get; init; }
    public string? Name { get; init; }
    public bool AssetsOnly { get; init; }
    public bool IncludeFonts { get; init; }
    public string? RepoRoot { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public IReadOnlyList<PluginRef>? ExtraPlugins { get; init; }
    public PublishProcessRunner? RunProcess { get; init; }
}

public sealed record BuildPatchResult(
    long BuildTimestamp,
    string PackPath,
    int AddedAssets,
    int ChangedAssets,
    int DeletedEntries,
    int UpdatedAssemblies,
    int UnchangedSkipped)
{
    public JsonObject ToJson() => new()
    {
        ["ok"] = true,
        ["buildTimestamp"] = BuildTimestamp,
        ["packPath"] = PackPath,
        ["addedAssets"] = AddedAssets,
        ["changedAssets"] = ChangedAssets,
        ["deletedEntries"] = DeletedEntries,
        ["updatedAssemblies"] = UpdatedAssemblies,
        ["unchangedSkipped"] = UnchangedSkipped,
    };
}

/// <summary>Builds incremental <c>.icpak</c> delta packs stamped with positive 64-bit build timestamps.</summary>
public static class Patch
{
    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Builds a single immutable delta <c>.icpak</c> archive against the merged state of <see cref="BuildPatchOptions.BasePath"/>.</summary>
    public static async Task<BuildPatchResult> BuildPatchAsync(
        BuildPatchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var buildTimestamp = options.BuildTimestamp ?? ContentPack.CurrentBuildTimestamp();
        if (buildTimestamp <= 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Invalid 64-bit build timestamp {buildTimestamp}; expected a positive Int64 integer.");
        }

        if (string.IsNullOrWhiteSpace(options.BasePath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--base is required.");
        if (string.IsNullOrWhiteSpace(options.OutPath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--out is required.");

        AssetManifest baseManifest;
        long baseHighest;
        string[] basePackPaths;
        try
        {
            using var baseSet = ContentPackSet.OpenPath(options.BasePath);
            baseManifest = baseSet.MergedManifest;
            baseHighest = baseSet.HighestBuildTimestamp;
            basePackPaths = baseSet.PacksAscending.Select(static p => p.FilePath).ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid base content packs \"{options.BasePath}\": {ex.Message}");
        }

        if (buildTimestamp <= baseHighest)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Patch build timestamp {buildTimestamp} must be strictly greater than base highest build timestamp {baseHighest}.");
        }

        var outPackPath = ResolveOutputPackPath(options.OutPath, buildTimestamp, basePackPaths);

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{options.ProjectDir}\" is not a Project directory.");

        var bundleName = ResolveBundleName(options.Name, baseManifest, projectDir);
        Publish.ValidateBundleName(bundleName);

        var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;
        var collected = await ProjectBaker.CollectContentAsync(projectDir, extraPlugins, options.GamePlugin, cancellationToken).ConfigureAwait(false);
        if (collected.Problems.Count > 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join(Environment.NewLine, collected.Problems));

        Dictionary<string, byte[]>? curAssemblies = null;
        ContentGameEntry? curGameEntry = null;
        if (!options.AssetsOnly)
        {
            var repoRoot = options.RepoRoot ?? Publish.FindRepoRoot()
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
            var codeDir = Path.Combine(projectDir, opened.Manifest.CodeDir);
            var entryRel = await opened.GetGamePathAsync().ConfigureAwait(false);
            var entryFull = Path.GetFullPath(Path.Combine(projectDir, entryRel));
            if (!File.Exists(entryFull))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Game entry \"{entryRel}\" does not exist.");

            var sources = Publish.CollectCSharpSources(codeDir);
            var userRefs = Publish.DiscoverUserProjectReferences(projectDir, repoRoot);
            var allScanSources = Publish.CollectScanSources(sources, userRefs);
            var assetsDir = Path.Combine(projectDir, opened.Manifest.AssetsDir);
            var features = Publish.DetectFeatures(allScanSources, assetsDir, includeImporters: false, includeFonts: options.IncludeFonts);
            var runner = options.RunProcess ?? Publish.DefaultProcessRunner;

            (curAssemblies, curGameEntry) = await Publish.BuildCustomerAssembliesAsync(
                bundleName,
                projectDir,
                repoRoot,
                codeDir,
                sources,
                entryFull,
                features,
                userRefs,
                runner,
                cancellationToken).ConfigureAwait(false);
        }

        var patchAssets = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var patchChunks = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchAssemblies = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var deleted = new SortedSet<string>(StringComparer.Ordinal);

        int addedAssets = 0, changedAssets = 0, updatedAssemblies = 0, unchangedSkipped = 0;

        foreach (var (key, bytes) in collected.Assets)
        {
            var sha = Sha256Hex(bytes);
            if (!baseManifest.Assets.TryGetValue(key, out var baseSha))
            {
                addedAssets++;
                patchAssets[key] = bytes;
            }
            else if (!string.Equals(sha, baseSha, StringComparison.Ordinal))
            {
                changedAssets++;
                patchAssets[key] = bytes;
            }
            else
            {
                unchangedSkipped++;
            }
        }
        foreach (var key in baseManifest.Assets.Keys)
        {
            if (!collected.Assets.ContainsKey(key))
                deleted.Add(key);
        }

        foreach (var (key, bytes) in collected.Chunks)
        {
            var sha = Sha256Hex(bytes);
            if (baseManifest.Chunks is null ||
                !baseManifest.Chunks.TryGetValue(key, out var baseSha) ||
                !string.Equals(sha, baseSha, StringComparison.Ordinal))
            {
                patchChunks[key] = bytes;
            }
            else
            {
                unchangedSkipped++;
            }
        }
        if (baseManifest.Chunks is not null)
        {
            foreach (var key in baseManifest.Chunks.Keys)
            {
                if (!collected.Chunks.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                    deleted.Add(key);
            }
        }

        foreach (var (key, id) in collected.Ids)
        {
            if (!baseManifest.Ids.TryGetValue(key, out var baseId) || !string.Equals(id, baseId, StringComparison.Ordinal))
                patchIds[key] = id;
        }
        foreach (var key in baseManifest.Ids.Keys)
        {
            if (!collected.Ids.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                deleted.Add(key);
        }

        // Preserve any surviving sub-key (`file#sub`) whose parent key was tombstoned in the same pack.
        if (deleted.Count > 0)
        {
            foreach (var (key, bytes) in collected.Assets)
            {
                if (!patchAssets.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchAssets[key] = bytes;
            }
            foreach (var (key, bytes) in collected.Chunks)
            {
                if (!patchChunks.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchChunks[key] = bytes;
            }
            foreach (var (key, id) in collected.Ids)
            {
                if (!patchIds.ContainsKey(key) && AssetManifest.IsDeletedKey(deleted, key))
                    patchIds[key] = id;
            }
        }

        ContentGameEntry? patchGameEntry = null;
        if (curAssemblies is not null)
        {
            foreach (var (asmName, bytes) in curAssemblies)
            {
                var sha = Sha256Hex(bytes);
                if (baseManifest.Assemblies is not null &&
                    baseManifest.Assemblies.TryGetValue(asmName, out var baseEntry) &&
                    string.Equals(sha, baseEntry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    bytes.LongLength == baseEntry.Bytes)
                {
                    unchangedSkipped++;
                }
                else
                {
                    updatedAssemblies++;
                    patchAssemblies[asmName] = bytes;
                }
            }
            if (baseManifest.Assemblies is not null)
            {
                foreach (var asmName in baseManifest.Assemblies.Keys)
                {
                    if (!curAssemblies.ContainsKey(asmName))
                        deleted.Add(asmName);
                }
            }
            if (curGameEntry is not null && curGameEntry != baseManifest.GameEntry)
                patchGameEntry = curGameEntry;
        }

        _ = await ContentPackStore.WritePackAtomicAsync(
            outPackPath,
            new ContentPackWriteRequest
            {
                BuildTimestamp = buildTimestamp,
                Assets = patchAssets,
                Ids = patchIds.Count > 0 ? patchIds : null,
                Chunks = patchChunks.Count > 0 ? patchChunks : null,
                Assemblies = patchAssemblies.Count > 0 ? patchAssemblies : null,
                GameEntry = patchGameEntry,
                Deleted = deleted.Count > 0 ? deleted.ToArray() : null,
            },
            cancellationToken).ConfigureAwait(false);

        return new BuildPatchResult(
            buildTimestamp,
            outPackPath,
            addedAssets,
            changedAssets,
            deleted.Count,
            updatedAssemblies,
            unchangedSkipped);
    }

    private static string ResolveOutputPackPath(string rawOutPath, long buildTimestamp, string[] basePackPaths)
    {
        var fullOut = Path.GetFullPath(rawOutPath);
        string outFile;
        if (fullOut.EndsWith(ContentPack.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(fullOut))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output path \"{rawOutPath}\" is a directory.");
            outFile = fullOut;
            var fileName = Path.GetFileName(outFile);
            if (!ContentPack.IsSafePackFileName(fileName))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid content pack file name \"{fileName}\".");
            if (Path.GetDirectoryName(outFile) is null)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output path \"{rawOutPath}\" has no parent directory.");
        }
        else
        {
            if (File.Exists(fullOut))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output directory \"{rawOutPath}\" is an existing file; use a directory or a *{ContentPack.FileExtension} file path.");
            outFile = Path.Combine(fullOut, $"patch-{buildTimestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)}{ContentPack.FileExtension}");
        }

        foreach (var baseFile in basePackPaths)
        {
            if (string.Equals(outFile, baseFile, PathCmp))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output file \"{outFile}\" must not overwrite a base content pack.");
        }

        return outFile;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string ResolveBundleName(string? explicitName, AssetManifest baseManifest, string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName.Trim();
        var asm = baseManifest.GameEntry?.Assembly;
        if (!string.IsNullOrEmpty(asm) && asm.EndsWith(".Game.dll", StringComparison.OrdinalIgnoreCase) && asm.Length > 9)
            return asm[..^9];
        return Path.GetFileName(projectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
