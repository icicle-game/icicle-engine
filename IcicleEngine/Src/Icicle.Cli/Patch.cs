using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Host.Native;

namespace Icicle.Cli;

/// <summary>A patch as it was asked for, and what it works with.</summary>
public sealed record BuildPatchOptions : PatchProjectRequest
{
    public BuildPatchOptions() { }

    public BuildPatchOptions(PatchProjectRequest request) : base(request) { }

    public required string ProjectDir { get; init; }
    public string? RepoRoot { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public EnginePlugins? Engine { get; init; }
    public PublishProcessRunner? RunProcess { get; init; }
}

/// <summary>Builds incremental or selective <c>.icpak</c> packs stamped with positive 64-bit build timestamps (code is packaged strictly per <c>.dll</c> assembly).</summary>
public static class Patch
{
    /// <summary>Builds a single immutable incremental or selective <c>.icpak</c> archive.</summary>
    public static async Task<PatchProjectResult> BuildPatchAsync(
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

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var opened = await GameLoader.OpenProjectAsync(projectDir, baked: false, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.InvalidInput, $"\"{options.ProjectDir}\" is not a Project directory.");
        var codeDirRel = opened.Manifest.CodeDir.Replace('\\', '/').Trim('/');
        RequestFlags.Refuse(PatchProjectRequest.Settings, options.Conflict(codeDirRel));

        var hasBase = options.BasePath is not null;
        var rawAssets = options.IncludeAssets ?? [];
        var rawAssemblies = options.IncludeAssemblies ?? [];
        var rawDeletes = options.DeleteEntries ?? [];
        var hasExplicitSelection = rawAssets.Count > 0 || rawAssemblies.Count > 0 || rawDeletes.Count > 0;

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

        // A patch brings code and assets. What the engine consists of and the options of its Plugins stay as they were published.
        if (baseManifest is not null)
        {
            var published = baseManifest.Plugins ?? new JsonObject();
            var listed = opened.Manifest.Plugins ?? new JsonObject();
            var changed = listed.Concat(published).Select(static table => table.Key).Distinct(StringComparer.Ordinal)
                .Where(id => !JsonNode.DeepEquals(listed[id], published[id])).Order(StringComparer.Ordinal).ToArray();
            if (changed.Length > 0)
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"{ProjectManifestCodec.FileName} has other [plugins] than the published Game: {string.Join(", ", changed)}.",
                    hint: "Publish the Game again.");
        }

        var outPackPath = ResolveOutputPackPath(options.OutPath ?? Path.Combine(projectDir, "patches"), buildTimestamp, basePackPaths);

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
            collected = await ProjectBaker.CollectContentAsync(
                projectDir,
                options.Engine ?? CliEnginePlugins.Default,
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
            Code = prepared?.CodeHash,
        });

        _ = await ContentPackStore.WritePackAtomicAsync(
            outPackPath,
            delta.WriteRequest,
            cancellationToken).ConfigureAwait(false);

        return new PatchProjectResult(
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
