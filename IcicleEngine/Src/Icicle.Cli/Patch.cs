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

        var assetSelectors = ContentPackPatch.ParseAssetSelectors(rawAssets, codeDirRel);
        var selectedAssemblies = ContentPackPatch.ParseAssemblySelectors(rawAssemblies);
        var explicitDeletes = ContentPackPatch.ParseDeleteSelectors(rawDeletes, codeDirRel);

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
            ? key => ContentPackPatch.MatchesAny(assetSelectors, key)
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
                assetFilter,
                openedProject: opened).ConfigureAwait(false);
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

        PreparedProjectBuild? prepared = null;
        if (buildAssemblies)
        {
            var repoRoot = options.RepoRoot ?? Publish.FindRepoRoot()
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
            prepared = await PreparedProjectBuild.PrepareAsync(
                projectDir,
                opened,
                repoRoot,
                includeImporters: false,
                includeFonts: options.IncludeFonts,
                cancellationToken).ConfigureAwait(false);
        }

        // A patch brings code and assets, never an engine module.
        if (baseManifest?.Modules is { } carried)
        {
            var features = Publish.DetectFeatures(
                prepared?.ScanSources ?? [],
                collectAssets ? PreparedProjectBuild.ContentDirs(projectDir, opened) : [],
                includeFonts: options.IncludeFonts,
                include: assetFilter is null ? null : file => assetFilter(Path.GetRelativePath(projectDir, file).Replace('\\', '/')));
            var missing = Publish.OptionalModules(features).Except(carried, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"The patch needs {string.Join(", ", missing)}, which the published Game does not carry.",
                    hint: "Publish the Game again.");
        }

        Dictionary<string, byte[]>? curAssemblies = null;
        ContentGameEntry? curGameEntry = null;
        if (prepared is not null)
        {
            (curAssemblies, curGameEntry) = await prepared.BuildCustomerAssembliesAsync(
                bundleName,
                options.RunProcess,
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

        var delta = ContentPackPatch.ComputeDelta(new ContentPackDeltaInput
        {
            BuildTimestamp = buildTimestamp,
            BaseManifest = baseManifest,
            CurrentAssets = collected?.Assets,
            CurrentIds = collected?.Ids,
            CurrentChunks = collected?.Chunks,
            CurrentAssemblies = curAssemblies,
            CurrentGameEntry = curGameEntry,
            AssetFilter = assetFilter,
            SelectiveAssemblies = selectedAssemblies.Count > 0,
            ExplicitDeletes = explicitDeletes.Count > 0 ? explicitDeletes : null,
        });

        _ = await ContentPackStore.WritePackAtomicAsync(
            outPackPath,
            delta.WriteRequest,
            cancellationToken).ConfigureAwait(false);

        return new BuildPatchResult(
            buildTimestamp,
            outPackPath,
            delta.AddedAssets,
            delta.ChangedAssets,
            delta.DeletedEntries,
            delta.UpdatedAssemblies,
            delta.UnchangedSkipped);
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
            if (string.Equals(outFile, baseFile, PathCase.Comparison))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Patch output file \"{outFile}\" must not overwrite a base content pack.");
        }

        return outFile;
    }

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
