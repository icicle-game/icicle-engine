using System.IO.Enumeration;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>
/// What a Game is compiled from: every <c>.cs</c> file under <paramref name="CodeRoot"/> (a directory, or the one file of a
/// Game without a Project), the <paramref name="EntryScript"/> that names it, and the libraries that the <c>.csproj</c> in
/// <paramref name="ProjectDir"/> references.
/// </summary>
public sealed record GameSource(string CodeRoot, string EntryScript, string? ProjectDir = null)
{
    /// <summary>The Game of <paramref name="project"/>, whose entry script is <paramref name="gamePath"/> relative to the Project root.</summary>
    public static GameSource Of(OpenedProject project, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new GameSource(
            Path.GetFullPath(project.Manifest.CodeDir, project.Root),
            Path.GetFullPath(gamePath, project.Root),
            project.Root);
    }

    public static GameSource OfFile(string file)
    {
        var full = Path.GetFullPath(file);
        return new GameSource(full, full);
    }

    private bool IsOneFile => CodeRoot == EntryScript;

    /// <summary>The sorted paths of the Game's own files.</summary>
    public IReadOnlyList<string> CollectFiles() =>
        IsOneFile ? [EntryScript] : [.. new SortedSet<string>(FilesUnder(CodeRoot), PathCase.Comparer) { EntryScript }];

    /// <summary>The libraries to compile before the Game, each after the ones it references itself.</summary>
    public IReadOnlyList<LibraryProject> CollectLibraries() =>
        ProjectDir is null ? [] : LibraryProject.ReferencedBy(ProjectDir);

    /// <summary>The sorted <c>.cs</c> files under <paramref name="dir"/>, skipping hidden, <c>bin</c>, and <c>obj</c> directories.</summary>
    public static IReadOnlyList<string> FilesUnder(string dir)
    {
        try
        {
            return
            [
                .. new FileSystemEnumerable<string>(
                    dir,
                    static (ref entry) => entry.ToFullPath(),
                    new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                {
                    ShouldRecursePredicate = static (ref entry) =>
                        !AssetId.IsPassedOver(entry.FileName.ToString()),
                    ShouldIncludePredicate = static (ref entry) =>
                        !entry.IsDirectory && entry.FileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase),
                }.Order(StringComparer.Ordinal),
            ];
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return [];
        }
    }

    /// <summary>What a compile depends on right now. Never fails, so a broken project file is watched until it is repaired.</summary>
    internal SourceScan Scan()
    {
        var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        var directories = new HashSet<(string Path, bool Recursive)> { (Path.GetDirectoryName(EntryScript)!, false) };
        if (!IsOneFile) directories.Add((CodeRoot, true));
        foreach (var file in CollectFiles()) files[file] = FileStamp.Of(file);

        if (ProjectDir is not null)
        {
            directories.Add((ProjectDir, false));
            // It says which Plugins and options the Game is built with.
            var manifest = Path.Combine(ProjectDir, ProjectManifestCodec.FileName);
            files[manifest] = FileStamp.Of(manifest);
            var projects = new List<string>();
            try { LibraryProject.ReferencedBy(ProjectDir, projects); }
            catch (Exception ex) when (ex is IcicleError or IOException) { /* The compile reports it; the project files read until then are what a repair changes. */ }
            foreach (var project in projects)
            {
                files[project] = FileStamp.Of(project);
                var dir = Path.GetDirectoryName(project)!;
                if (dir == ProjectDir) continue;
                var isShared = Path.GetFileName(project) == LibraryProject.SharedProps;
                directories.Add((dir, !isShared));
                if (isShared) continue;
                foreach (var file in FilesUnder(dir)) files[file] = FileStamp.Of(file);
            }
        }
        return new SourceScan(files, directories);
    }
}

/// <summary>The files a compile of a <see cref="GameSource"/> depends on, with their stamps, and the directories where new ones can appear.</summary>
internal sealed record SourceScan(IReadOnlyDictionary<string, FileStamp> Files, HashSet<(string Path, bool Recursive)> Directories);
