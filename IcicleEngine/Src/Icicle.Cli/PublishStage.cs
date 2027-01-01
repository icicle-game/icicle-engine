using Icicle.Core;
using Icicle.Host.Native;
using Icicle.Net;
using PublishStep = Icicle.Editor.PublishStep;

namespace Icicle.Cli;

public sealed record PublishStageOptions(
    string ProjectDir,
    string OutDir,
    string Suffix,
    string? Name = null,
    bool Bake = true,
    IPlugin? GamePlugin = null,
    EnginePlugins? Engine = null);

public sealed class PublishStageContext(
    string projectDir,
    OpenedProject opened,
    string name,
    string outRoot,
    string outputDir,
    string stagingDir,
    bool shouldBake,
    IPlugin? gamePlugin,
    EnginePlugins? engine)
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

    /// <summary>Writes the base Content Pack of a release into <see cref="StagingDir"/>.</summary>
    /// <param name="packs">How the program of the release finds it.</param>
    /// <param name="buildCode">Builds the assemblies that go into the pack, once the content is known to be good; null for a program that has the code in it.</param>
    internal async Task<BakeResult> BakeAsync(
        PreparedProjectBuild build,
        PublishMeter meter,
        ContentPackLookup packs,
        long? buildTimestamp,
        CancellationToken cancellationToken,
        Func<Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)>>? buildCode = null)
    {
        meter.Begin(PublishStep.Content);
        var result = await ProjectBaker.BakeAsync(
            ProjectDir,
            StagingDir,
            engine,
            gamePlugin,
            cancellationToken,
            buildTimestamp,
            buildCode,
            packs,
            Opened,
            build.CodeHash,
            meter.Part,
            build.Features.Fonts).ConfigureAwait(false);
        Refuse(result.Problems);
        return result;
    }

    /// <summary>Fails for a Scene or a State Tree that the Game cannot load, for a publish that does not bake.</summary>
    public async Task CheckContentAsync(CancellationToken cancellationToken) =>
        Refuse(await ProjectBaker.CheckAsync(ProjectDir, engine, gamePlugin, Opened, cancellationToken).ConfigureAwait(false));

    private static void Refuse(IReadOnlyList<string> problems)
    {
        if (problems.Count > 0) throw new IcicleError(IcicleErrorCodes.InvalidInput, string.Join('\n', problems));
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
            projectDir, opened, name, outRoot, outputDir, stagingDir, options.Bake, options.GamePlugin, options.Engine);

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

/// <summary>What <see cref="Publish"/> and <see cref="Patch"/> build the code of a Project from: its sources, library projects and entry, and what of the engine goes along.</summary>
public sealed class PreparedProjectBuild
{
    private readonly GameSource _game;

    private PreparedProjectBuild(
        string projectDir,
        string repoRoot,
        GameSource game,
        IReadOnlyList<string> sources,
        IReadOnlyList<string> userProjectRefs,
        PublishFeatures features,
        GameEntry entry,
        string? codeHash)
    {
        ProjectDir = projectDir;
        RepoRoot = repoRoot;
        _game = game;
        Sources = sources;
        UserProjectRefs = userProjectRefs;
        Features = features;
        Entry = entry;
        CodeHash = codeHash;
    }

    public string ProjectDir { get; }
    public string RepoRoot { get; }
    public string CodeDir => _game.CodeRoot;
    public IReadOnlyList<string> Sources { get; }
    public IReadOnlyList<string> UserProjectRefs { get; }
    public PublishFeatures Features { get; }
    public GameEntry Entry { get; }

    /// <summary>What the players of a Game for several compare, to be sure that they have the same; <see langword="null"/> for any other Game.</summary>
    public string? CodeHash { get; }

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
        var libraries = game.CollectLibraries();
        var features = new PublishFeatures(
            opened.Manifest.Plugins?.Select(static table => table.Key).ToArray() ?? [],
            Text: includeFonts || Publish.PrintsText(sources.Concat(libraries.SelectMany(static library => GameSource.FilesUnder(library.Directory)))),
            includeImporters,
            devConsole);
        var entry = RoslynGameLoader.FindEntry(game);
        CliEnginePlugins.CheckCode(entry, features);
        return new PreparedProjectBuild(projectDir, repoRoot, game, sources, [.. libraries.Select(static library => library.ProjectFile)], features, entry,
            features.Has(NetPlugin.Instance.Name) ? game.Hash() : null);
    }

    internal Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)> BuildCustomerAssembliesAsync(
        string bundleName,
        PublishProcessRunner? runner = null,
        CancellationToken cancellationToken = default,
        PublishMeter? meter = null) =>
        Publish.BuildCustomerAssembliesAsync(this, bundleName, runner ?? Publish.DefaultProcessRunner, cancellationToken, meter);
}
