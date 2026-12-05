namespace Icicle.Editor;

/// <summary>Asset Path and system path manipulation helpers.</summary>
public static class Paths
{
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>The file or folder name at the end of an Asset Path or system path.</summary>
    public static string BaseName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : path;
    }

    /// <summary>The folder containing an Asset Path; empty string for the Project root.</summary>
    public static string FolderOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var idx = path.LastIndexOf('/');
        return idx <= 0 ? string.Empty : path[..idx];
    }

    /// <summary>The file part of an Asset Path without any sub-Asset <c>#name</c> fragment.</summary>
    public static string FileOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var idx = path.IndexOf('#', StringComparison.Ordinal);
        return idx < 0 ? path : path[..idx];
    }

    /// <summary>The path portion of an <c>&lt;Asset Kind&gt;:&lt;Asset Path&gt;</c> reference.</summary>
    public static string RefPath(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return reference[(reference.IndexOf(':', StringComparison.Ordinal) + 1)..];
    }

    /// <summary>Normalizes slashes to <c>/</c> and resolves <c>.</c> and <c>..</c> segments for relative Asset Paths.</summary>
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var stack = new List<string>();
        foreach (var raw in path.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == ".") continue;
            if (raw == ".." && stack.Count > 0 && stack[^1] != "..")
            {
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(raw);
        }
        return string.Join('/', stack);
    }

    /// <summary>Joins Asset Path segments with <c>/</c> and normalizes separators.</summary>
    public static string Join(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return Normalize(string.Join('/', segments.Where(static s => !string.IsNullOrEmpty(s))));
    }
}
