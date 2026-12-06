using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli;

public sealed record BuildPatchOptions
{
    public required string ProjectDir { get; init; }
    /// <summary>Optional base published bundle directory (containing <c>content/*.icpak</c>), directory of <c>*.icpak</c> files, or single <c>.icpak</c> file. Required when no explicit selectors are supplied.</summary>
    public string? BasePath { get; init; }
    /// <summary>Output directory (writes <c>patch-&lt;timestamp&gt;.icpak</c>) or explicit destination <c>.icpak</c> file path.</summary>
    public required string OutPath { get; init; }
    /// <summary>Optional positive 64-bit build timestamp (defaults to current UTC Unix ms); when <see cref="BasePath"/> is set, must be strictly greater than the base highest build timestamp.</summary>
    public long? BuildTimestamp { get; init; }
    public string? Name { get; init; }
    /// <summary>Optional asset file paths or directory prefixes to pack selectively (source <c>.cs</c> files are rejected; code must be selected per assembly).</summary>
    public IReadOnlyList<string>? IncludeAssets { get; init; }
    /// <summary>Optional compiled customer assembly file names (<c>*.dll</c>) to pack selectively at assembly granularity.</summary>
    public IReadOnlyList<string>? IncludeAssemblies { get; init; }
    /// <summary>Optional explicit <c>deleted</c> tombstones (asset paths or <c>*.dll</c> assembly names; source <c>.cs</c> files are rejected).</summary>
    public IReadOnlyList<string>? DeleteEntries { get; init; }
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

/// <summary>Builds incremental or selective <c>.icpak</c> packs stamped with positive 64-bit build timestamps (code is packaged strictly per <c>.dll</c> assembly).</summary>
public static class Patch
{
    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly record struct AssetSelector(string Raw, string Normalized, bool DirectoryOnly)
    {
        public bool MatchesKey(string key)
        {
            var hashIdx = key.IndexOf('#');
            var file = hashIdx < 0 ? key : key[..hashIdx];
            if (DirectoryOnly)
                return file.StartsWith(Normalized + "/", StringComparison.Ordinal);
            return string.Equals(file, Normalized, StringComparison.Ordinal) ||
                   file.StartsWith(Normalized + "/", StringComparison.Ordinal);
        }
    }

    /// <summary>Builds a single immutable incremental or selective <c>.icpak</c> archive.</summary>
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

        if (string.IsNullOrWhiteSpace(options.OutPath))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--out is required.");

        var hasBase = !string.IsNullOrWhiteSpace(options.BasePath);
        var rawAssets = options.IncludeAssets is { Count: > 0 } ia ? ia : [];
        var rawAssemblies = options.IncludeAssemblies is { Count: > 0 } im ? im : [];
        var rawDeletes = options.DeleteEntries is { Count: > 0 } de ? de : [];
        var hasExplicitSelection = rawAssets.Count > 0 || rawAssemblies.Count > 0 || rawDeletes.Count > 0;

        if (!hasBase && !hasExplicitSelection)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "Specify --base <path> for a full diff, or at least one of --asset, --assembly, or --delete for a selective pack.");
        }
        if (options.AssetsOnly && rawAssemblies.Count > 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "--assets-only cannot be combined with --assembly.");
        }

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{options.ProjectDir}\" is not a Project directory.");
        var codeDirRel = opened.Manifest.CodeDir.Replace('\\', '/').Trim('/');

        var assetSelectors = ParseAssetSelectors(rawAssets, codeDirRel);
        var selectedAssemblies = ParseAssemblySelectors(rawAssemblies);
        var explicitDeletes = ParseDeleteSelectors(rawDeletes, codeDirRel);

        AssetManifest? baseManifest = null;
        string[] basePackPaths = [];
        if (hasBase)
        {
            long baseHighest;
            try
            {
                using var baseSet = ContentPackSet.OpenPath(options.BasePath!);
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
        }

        var outPackPath = ResolveOutputPackPath(options.OutPath, buildTimestamp, basePackPaths);

        var bundleName = ResolveBundleName(options.Name, baseManifest, projectDir);
        Publish.ValidateBundleName(bundleName);

        var collectAssets = !hasExplicitSelection || assetSelectors.Length > 0;
        var buildAssemblies = !options.AssetsOnly && (!hasExplicitSelection || selectedAssemblies.Count > 0);
        Func<string, bool>? assetFilter = assetSelectors.Length > 0
            ? key => MatchesAny(assetSelectors, key)
            : null;

        CollectedContent? collected = null;
        if (collectAssets)
        {
            var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;
            collected = await ProjectBaker.CollectContentAsync(
                projectDir,
                extraPlugins,
                options.GamePlugin,
                cancellationToken,
                assetFilter).ConfigureAwait(false);
            if (collected.Problems.Count > 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join(Environment.NewLine, collected.Problems));

            foreach (var sel in assetSelectors)
            {
                var matched = collected.Assets.Keys.Any(sel.MatchesKey) ||
                              (baseManifest is not null &&
                               (baseManifest.Assets.Keys.Any(sel.MatchesKey) ||
                                (baseManifest.Chunks is not null && baseManifest.Chunks.Keys.Any(sel.MatchesKey))));
                if (!matched)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Asset selector \"{sel.Raw}\" matched no files.");
            }
        }

        Dictionary<string, byte[]>? curAssemblies = null;
        ContentGameEntry? curGameEntry = null;
        if (buildAssemblies)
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

            if (selectedAssemblies.Count > 0)
            {
                var filtered = new Dictionary<string, byte[]>(selectedAssemblies.Count, StringComparer.Ordinal);
                foreach (var asmName in selectedAssemblies)
                {
                    if (!curAssemblies.TryGetValue(asmName, out var bytes))
                    {
                        var available = string.Join(", ", curAssemblies.Keys.OrderBy(static k => k, StringComparer.Ordinal));
                        throw new IcicleError(
                            IcicleErrorCodes.InvalidInput,
                            $"Assembly \"{asmName}\" was not produced by the build (available: {available}).");
                    }
                    filtered[asmName] = bytes;
                }
                curAssemblies = filtered;
                if (curGameEntry is not null && !filtered.ContainsKey(curGameEntry.Assembly))
                    curGameEntry = null;
            }
        }

        var patchAssets = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var patchChunks = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchAssemblies = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var deleted = new SortedSet<string>(explicitDeletes, StringComparer.Ordinal);

        int addedAssets = 0, changedAssets = 0, updatedAssemblies = 0, unchangedSkipped = 0;

        if (collected is not null)
        {
            foreach (var (key, bytes) in collected.Assets)
            {
                if (explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key))
                    continue;
                var sha = Sha256Hex(bytes);
                if (baseManifest is null || !baseManifest.Assets.TryGetValue(key, out var baseSha))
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
            if (baseManifest is not null)
            {
                foreach (var key in baseManifest.Assets.Keys)
                {
                    if ((assetFilter is null || assetFilter(key)) && !collected.Assets.ContainsKey(key))
                        deleted.Add(key);
                }
            }

            foreach (var (key, bytes) in collected.Chunks)
            {
                if (explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key))
                    continue;
                var sha = Sha256Hex(bytes);
                if (baseManifest?.Chunks is null ||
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
            if (baseManifest?.Chunks is not null)
            {
                foreach (var key in baseManifest.Chunks.Keys)
                {
                    if ((assetFilter is null || assetFilter(key)) && !collected.Chunks.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                        deleted.Add(key);
                }
            }

            foreach (var (key, id) in collected.Ids)
            {
                if (explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key))
                    continue;
                if (baseManifest is null || !baseManifest.Ids.TryGetValue(key, out var baseId) || !string.Equals(id, baseId, StringComparison.Ordinal))
                    patchIds[key] = id;
            }
            if (baseManifest is not null)
            {
                foreach (var key in baseManifest.Ids.Keys)
                {
                    if ((assetFilter is null || assetFilter(key)) && !collected.Ids.ContainsKey(key) && !collected.Assets.ContainsKey(key))
                        deleted.Add(key);
                }
            }

            // Preserve any surviving sub-key (`file#sub`) whose parent key was tombstoned in the same pack.
            if (deleted.Count > 0)
            {
                foreach (var (key, bytes) in collected.Assets)
                {
                    if (!patchAssets.ContainsKey(key) &&
                        !(explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key)) &&
                        AssetManifest.IsDeletedKey(deleted, key))
                    {
                        patchAssets[key] = bytes;
                    }
                }
                foreach (var (key, bytes) in collected.Chunks)
                {
                    if (!patchChunks.ContainsKey(key) &&
                        !(explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key)) &&
                        AssetManifest.IsDeletedKey(deleted, key))
                    {
                        patchChunks[key] = bytes;
                    }
                }
                foreach (var (key, id) in collected.Ids)
                {
                    if (!patchIds.ContainsKey(key) &&
                        !(explicitDeletes.Count > 0 && AssetManifest.IsDeletedKey(explicitDeletes, key)) &&
                        AssetManifest.IsDeletedKey(deleted, key))
                    {
                        patchIds[key] = id;
                    }
                }
            }
        }

        ContentGameEntry? patchGameEntry = null;
        if (curAssemblies is not null)
        {
            foreach (var (asmName, bytes) in curAssemblies)
            {
                if (explicitDeletes.Contains(asmName))
                    continue;
                var sha = Sha256Hex(bytes);
                if (baseManifest?.Assemblies is not null &&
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
            if (baseManifest?.Assemblies is not null && selectedAssemblies.Count == 0)
            {
                foreach (var asmName in baseManifest.Assemblies.Keys)
                {
                    if (!curAssemblies.ContainsKey(asmName))
                        deleted.Add(asmName);
                }
            }
            if (curGameEntry is not null &&
                !explicitDeletes.Contains(curGameEntry.Assembly) &&
                curGameEntry != baseManifest?.GameEntry)
            {
                patchGameEntry = curGameEntry;
            }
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

    private static AssetSelector[] ParseAssetSelectors(IReadOnlyList<string> raw, string codeDirRel)
    {
        if (raw.Count == 0) return [];
        var result = new AssetSelector[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var item = raw[i];
            var slashed = (item ?? string.Empty).Trim().Replace('\\', '/');
            var dirOnly = slashed.EndsWith('/');
            var trimmed = slashed.TrimEnd('/');
            if (trimmed.Length == 0 || !AssetPath.TryNormalize(trimmed, out var norm) || norm.Contains('#', StringComparison.Ordinal))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --asset path \"{item}\".");
            if (IsCodeSourcePath(norm, codeDirRel))
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Code cannot be packaged per source file (\"{item}\"); select compiled assemblies with --assembly <Name.dll> instead.");
            }
            result[i] = new AssetSelector(item!, norm, dirOnly);
        }
        return result;
    }

    private static SortedSet<string> ParseAssemblySelectors(IReadOnlyList<string> raw)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var trimmed = (item ?? string.Empty).Trim();
            if (trimmed.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Code cannot be packaged per source file (\"{item}\"); pass a compiled assembly name ending in .dll.");
            }
            if (!AssetManifest.IsSafeAssemblyName(trimmed))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --assembly name \"{item}\" (expected <Name>.dll).");
            set.Add(trimmed);
        }
        return set;
    }

    private static SortedSet<string> ParseDeleteSelectors(IReadOnlyList<string> raw, string codeDirRel)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var trimmed = (item ?? string.Empty).Trim().Replace('\\', '/');
            if (AssetManifest.IsSafeAssemblyName(trimmed))
            {
                set.Add(trimmed);
                continue;
            }
            if (AssetPath.TryNormalize(trimmed, out var norm))
            {
                if (IsCodeSourcePath(norm, codeDirRel))
                {
                    throw new IcicleError(
                        IcicleErrorCodes.InvalidInput,
                        $"Code cannot be tombstoned per source file (\"{item}\"); specify a compiled assembly name ending in .dll.");
                }
                set.Add(norm);
                continue;
            }
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid --delete entry \"{item}\".");
        }
        return set;
    }

    private static bool IsCodeSourcePath(string normalizedPath, string codeDirRel) =>
        normalizedPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
        (codeDirRel.Length > 0 &&
         (string.Equals(normalizedPath, codeDirRel, StringComparison.Ordinal) ||
          normalizedPath.StartsWith(codeDirRel + "/", StringComparison.Ordinal)));

    private static bool MatchesAny(AssetSelector[] selectors, string key)
    {
        for (var i = 0; i < selectors.Length; i++)
        {
            if (selectors[i].MatchesKey(key))
                return true;
        }
        return false;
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

    private static string ResolveBundleName(string? explicitName, AssetManifest? baseManifest, string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName.Trim();
        var asm = baseManifest?.GameEntry?.Assembly;
        if (!string.IsNullOrEmpty(asm) && asm.EndsWith(".Game.dll", StringComparison.OrdinalIgnoreCase) && asm.Length > 9)
            return asm[..^9];
        return Path.GetFileName(projectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
