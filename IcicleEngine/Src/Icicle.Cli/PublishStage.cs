using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli;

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
    string stagingDir,
    bool shouldBake,
    IPlugin? gamePlugin,
    IReadOnlyList<PluginRef>? extraPlugins)
{
    public string ProjectDir { get; } = projectDir;
    public OpenedProject Opened { get; } = opened;
    public string Name { get; } = name;
    public string OutRoot { get; } = outRoot;
    /// <summary>Final release directory; replaced by <see cref="StagingDir"/> only after the publish succeeds.</summary>
    public string OutputDir { get; } = outputDir;
    /// <summary>Empty sibling directory of <see cref="OutputDir"/> that the publish writes into.</summary>
    public string StagingDir { get; } = stagingDir;
    public bool ShouldBake { get; } = shouldBake;

    /// <param name="features">What the published Game carries, so that a patch can tell whether it needs more.</param>
    public async Task<BakeResult> BakeIntoAsync(
        string destDir,
        PublishFeatures features,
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
            writePackIndex: writePackIndex,
            openedProject: Opened,
            modules: [.. Publish.OptionalModules(features)]).ConfigureAwait(false);
        if (result.Problems.Count > 0)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join('\n', result.Problems));
        return result;
    }
}

/// <summary>Validates a publish target, builds into a staging directory, and swaps it in only on success so a failed publish leaves any previous release untouched.</summary>
public static class PublishStage
{
    public static bool ContainsPath(string parent, string child) => RootFs.IsWithin(parent, child);

    private const string StagingTag = ".staging-";
    private const string PreviousTag = ".previous-";

    /// <summary>A fresh name for the sibling directory that a publish of <paramref name="release"/> builds into.</summary>
    public static string StagingName(string release) => $".{release}{StagingTag}{Guid.NewGuid():N}";

    /// <summary>A fresh name for the sibling directory the old <paramref name="release"/> moves to while the new one swaps in.</summary>
    public static string PreviousName(string release) => $".{release}{PreviousTag}{Guid.NewGuid():N}";

    /// <summary>Whether <paramref name="name"/> is a <see cref="StagingName"/> or <see cref="PreviousName"/> of any release, as an interrupted publish leaves behind.</summary>
    public static bool IsLeftover(string name)
    {
        if (name.Length <= 33 || name[0] != '.' || !Guid.TryParseExact(name.AsSpan(name.Length - 32), "N", out _))
            return false;
        var head = name.AsSpan(1, name.Length - 33);
        return head.EndsWith(StagingTag, PathCase.Comparison) || head.EndsWith(PreviousTag, PathCase.Comparison);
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
        if (!ContentPackPatch.IsSafeBundleName(name))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Invalid bundle name \"{name}\": use a single filename segment without path separators, \"..\", or invalid characters.");
        }
        if (!ContentPackPatch.IsSafeBundleName(options.Suffix))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid publish suffix \"{options.Suffix}\".");
        var outRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutDir));
        var outputDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(outRoot, $"{name}-{options.Suffix}")));

        if (ContainsPath(outputDir, projectDir))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Output directory \"{outputDir}\" cannot contain the Project directory.");
        }

        var hadOutRoot = Directory.Exists(outRoot);
        var stagingDir = Path.Combine(outRoot, StagingName($"{name}-{options.Suffix}"));
        var stage = new PublishStageContext(
            projectDir, opened, name, outRoot, outputDir, stagingDir, options.Bake, options.GamePlugin, options.ExtraPlugins);

        try
        {
            Directory.CreateDirectory(stagingDir);
            var result = await run(stage).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            SwapIntoPlace(stagingDir, outputDir);
            return result;
        }
        catch
        {
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
            }
            catch
            {
                // Preserve original publish error during rollback.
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

    private static void SwapIntoPlace(string stagingDir, string outputDir)
    {
        if (!Directory.Exists(outputDir))
        {
            Directory.Move(stagingDir, outputDir);
            return;
        }
        var previousDir = Path.Combine(Path.GetDirectoryName(outputDir)!, PreviousName(Path.GetFileName(outputDir)));
        Directory.Move(outputDir, previousDir);
        try
        {
            Directory.Move(stagingDir, outputDir);
        }
        catch
        {
            Directory.Move(previousDir, outputDir);
            throw;
        }
        try
        {
            Directory.Delete(previousDir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"The new release is in \"{outputDir}\", but the previous release moved to \"{previousDir}\" could not be deleted: {e.Message}");
        }
    }
}

/// <summary>Prepared Project source scan, user <c>&lt;ProjectReference&gt;</c> list, and detected engine features shared by <see cref="Publish"/> and <see cref="Patch"/>.</summary>
public sealed class PreparedProjectBuild
{
    private readonly GameSource _game;

    private PreparedProjectBuild(
        string projectDir,
        string repoRoot,
        GameSource game,
        IReadOnlyList<string> sources,
        IReadOnlyList<string> userProjectRefs,
        PublishFeatures features)
    {
        ProjectDir = projectDir;
        RepoRoot = repoRoot;
        _game = game;
        Sources = sources;
        UserProjectRefs = userProjectRefs;
        Features = features;
    }

    public string ProjectDir { get; }
    public string RepoRoot { get; }
    public string CodeDir => _game.CodeRoot;
    public IReadOnlyList<string> Sources { get; }
    public IReadOnlyList<string> UserProjectRefs { get; }
    public PublishFeatures Features { get; }

    public static async Task<PreparedProjectBuild> PrepareAsync(
        string projectDir,
        OpenedProject opened,
        string repoRoot,
        bool includeImporters,
        bool includeFonts,
        CancellationToken cancellationToken = default,
        bool devConsole = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectDir);
        ArgumentNullException.ThrowIfNull(opened);
        ArgumentException.ThrowIfNullOrEmpty(repoRoot);

        var entryRel = await opened.GetGamePathAsync().ConfigureAwait(false);
        var game = GameSource.Of(opened, entryRel);
        if (!File.Exists(game.EntryScript))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Game entry \"{entryRel}\" does not exist.");

        var sources = game.CollectFiles();
        var userRefs = game.CollectLibraries().Select(static library => library.ProjectFile).ToArray();
        var allScanSources = Publish.CollectScanSources(sources, userRefs);
        var features = Publish.DetectFeatures(allScanSources, ContentDirs(projectDir, opened), includeImporters, includeFonts, devConsole);
        return new PreparedProjectBuild(projectDir, repoRoot, game, sources, userRefs, features) { ScanSources = allScanSources };
    }

    /// <summary>The folders whose files a pack takes: all of the assets, and the authored files among the code.</summary>
    public static string[] ContentDirs(string projectDir, OpenedProject opened) =>
        [Path.Combine(projectDir, opened.Manifest.AssetsDir), Path.Combine(projectDir, opened.Manifest.CodeDir)];

    /// <summary>The Game's code and that of the library projects it references.</summary>
    public required IReadOnlyList<string> ScanSources { get; init; }

    public GameEntry FindEntry() => RoslynGameLoader.FindEntry(_game);

    public Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)> BuildCustomerAssembliesAsync(
        string bundleName,
        PublishProcessRunner? runner = null,
        CancellationToken cancellationToken = default) =>
        Publish.BuildCustomerAssembliesAsync(this, bundleName, runner ?? Publish.DefaultProcessRunner, cancellationToken);
}
