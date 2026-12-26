using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>
/// What a Game is compiled from: every <c>.cs</c> file under <paramref name="CodeRoot"/> (a directory, or the one file of a
/// Game without a Project) and the <paramref name="EntryScript"/> that names it.
/// </summary>
public sealed record GameSource(string CodeRoot, string EntryScript)
{
    /// <summary>The Game of <paramref name="project"/>, whose entry script is <paramref name="gamePath"/> relative to the Project root.</summary>
    public static GameSource Of(OpenedProject project, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new GameSource(
            Path.GetFullPath(project.Manifest.CodeDir, project.Root),
            Path.GetFullPath(gamePath, project.Root));
    }

    public static GameSource OfFile(string file)
    {
        var full = Path.GetFullPath(file);
        return new GameSource(full, full);
    }

    /// <summary>The sorted paths of the files to compile.</summary>
    public IReadOnlyList<string> CollectFiles() =>
        [.. CollectStamps().Keys.Order(StringComparer.Ordinal)];

    /// <summary>The files to compile, each with the stamp that changes when it is edited; a missing entry script has the stamp <c>none</c>.</summary>
    internal Dictionary<string, string> CollectStamps()
    {
        var files = StampsUnder(CodeRoot);
        files[EntryScript] = CodeRevisionTracker.StampOf(EntryScript);
        return files;
    }

    /// <summary>The sorted <c>.cs</c> files under <paramref name="dir"/>, skipping hidden, <c>bin</c>, and <c>obj</c> directories.</summary>
    public static IReadOnlyList<string> FilesUnder(string dir) =>
        [.. StampsUnder(dir).Keys.Order(StringComparer.Ordinal)];

    private static Dictionary<string, string> StampsUnder(string dir)
    {
        var files = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (Directory.Exists(dir)) Walk(new DirectoryInfo(dir), files);
        return files;
    }

    private static void Walk(DirectoryInfo dir, Dictionary<string, string> files)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo sub)
            {
                if (!AssetId.IsPassedOver(sub.Name) && sub.Name is not ("bin" or "obj"))
                    Walk(sub, files);
            }
            else if (entry is FileInfo file && file.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                files[file.FullName] = $"{file.LastWriteTimeUtc.Ticks}:{file.Length}";
            }
        }
    }
}
