using Icicle.Core;

namespace Icicle.IO;

/// <summary>Configuration options for <see cref="RootFs"/>.</summary>
public sealed record RootFsOptions(
    string Label = "root",
    Func<IReadOnlyList<string>>? PruneStop = null);

/// <summary>
/// Root-confined filesystem operations: rejects root itself, path traversal, and symlink escapes;
/// writes atomically via <see cref="AtomicFile.WriteWholeAsync"/>; returns sorted forward-slash
/// paths skipping hidden directories, <c>node_modules</c>, <c>bin</c>, and <c>obj</c>; and prunes
/// empty parent directories on move and remove.
/// </summary>
public sealed class RootFs : IHostFiles
{
    private const int MaxSymlinkDepth = 40;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly char[] PathSeparators =
        Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
            ? [Path.DirectorySeparatorChar]
            : [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private readonly string _top;
    private readonly string _label;
    private readonly Func<IReadOnlyList<string>> _pruneStop;

    public RootFs(string root, RootFsOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        _top = NormalizeFullPath(root);
        _label = options?.Label ?? "root";
        _pruneStop = options?.PruneStop ?? (() => [_top]);
    }

    public string Root => _top;

    /// <summary>
    /// Resolves <paramref name="relativePath"/> under <see cref="Root"/> after verifying neither
    /// the path nor any symbolic link along its existing prefix leaves the root.
    /// </summary>
    public string Inside(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var target = NormalizeFullPath(string.IsNullOrEmpty(relativePath) ? _top : Path.GetFullPath(relativePath, _top));
        if (string.Equals(target, _top, PathComparison) || !IsWithin(_top, target))
            throw OutsideError(relativePath);

        if (EntryExistsIncludingBrokenLink(_top))
        {
            var realRoot = TryRealPath(_top) ?? throw OutsideError(relativePath);
            var existing = target;
            while (!string.Equals(existing, _top, PathComparison) && !EntryExistsIncludingBrokenLink(existing))
            {
                var parent = Path.GetDirectoryName(existing);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, PathComparison))
                    break;
                existing = parent;
            }

            var real = TryRealPath(existing);
            if (real is null || !IsWithin(realRoot, real))
                throw OutsideError(relativePath);
        }

        return target;
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var file = Inside(path);
        try
        {
            return await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NotFoundError($"No file \"{path}\".", ex);
        }
    }

    public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        AtomicFile.WriteWholeAsync(Inside(path), bytes, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(string dir = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dir);
        cancellationToken.ThrowIfCancellationRequested();

        var target = NormalizeFullPath(string.IsNullOrEmpty(dir) ? _top : Path.GetFullPath(dir, _top));
        if (!string.Equals(target, _top, PathComparison) && !IsWithin(_top, target))
            throw OutsideError(dir);

        var real = TryRealPath(target);
        if (real is null)
        {
            if (EntryExistsIncludingBrokenLink(target))
                throw OutsideError(dir);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var realRoot = TryRealPath(_top);
        if (realRoot is null || (!string.Equals(real, realRoot, PathComparison) && !IsWithin(realRoot, real)))
            throw OutsideError(dir);

        if (!Directory.Exists(real))
            return Task.FromResult<IReadOnlyList<string>>([]);

        var found = new List<string>();
        Walk(real, string.Empty, found, cancellationToken);
        found.Sort(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<string>>(found);
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = Inside(from);
        var target = Inside(to);

        // shortcut: a concurrent create between this check and Move is caught by overwrite: false on files.
        if (EntryExistsIncludingBrokenLink(target))
            throw new IOException($"\"{to}\" already exists.");
        if (!EntryExistsIncludingBrokenLink(source))
            throw new NotFoundError($"No file \"{from}\".");

        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        try
        {
            if (Directory.Exists(source) && !IsSymlink(source))
                Directory.Move(source, target);
            else
                File.Move(source, target, overwrite: false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NotFoundError($"No file \"{from}\".", ex);
        }

        PruneEmpty(_pruneStop(), Path.GetDirectoryName(source));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = Inside(path);
        if (!EntryExistsIncludingBrokenLink(file))
            throw new NotFoundError($"No file \"{path}\".");

        try
        {
            if (Directory.Exists(file) && (OperatingSystem.IsWindows() || !IsSymlink(file)))
                Directory.Delete(file, recursive: false);
            else
                File.Delete(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NotFoundError($"No file \"{path}\".", ex);
        }

        PruneEmpty(_pruneStop(), Path.GetDirectoryName(file));
        return Task.CompletedTask;
    }

    internal static bool IsPassedOverDirectory(string name) =>
        AssetId.IsPassedOver(name) ||
        string.Equals(name, "bin", StringComparison.Ordinal) ||
        string.Equals(name, "obj", StringComparison.Ordinal);

    private ArgumentOutOfRangeException OutsideError(string path) =>
        new(nameof(path), $"\"{path}\" is outside the {_label}.");

    private static string NormalizeFullPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsWithin(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path);
        return rel != ".." &&
            !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !rel.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(rel);
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool EntryExistsIncludingBrokenLink(string path) =>
        File.Exists(path) || Directory.Exists(path) || IsSymlink(path);

    /// <summary>
    /// Expands symbolic links across every path segment using <see cref="FileSystemInfo.ResolveLinkTarget"/>,
    /// returning <see langword="null"/> when the path does not exist, is a broken link, or exceeds hop limits.
    /// </summary>
    private static string? TryRealPath(string fullPath)
    {
        var normalized = NormalizeFullPath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
            return null;

        var pending = new Stack<string>();
        PushSegments(pending, normalized[root.Length..]);
        var resolved = root;
        var hops = 0;

        while (pending.Count > 0)
        {
            var segment = pending.Pop();
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                resolved = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(resolved)) ?? root;
                continue;
            }

            var candidate = Path.Combine(resolved, segment);
            FileSystemInfo? linkTarget;
            try
            {
                FileSystemInfo info = Directory.Exists(candidate)
                    ? new DirectoryInfo(candidate)
                    : new FileInfo(candidate);
                linkTarget = info.ResolveLinkTarget(returnFinalTarget: true);
            }
            catch
            {
                return null;
            }

            if (linkTarget is not null)
            {
                if (++hops > MaxSymlinkDepth)
                    return null;
                var targetFull = NormalizeFullPath(linkTarget.FullName);
                var targetRoot = Path.GetPathRoot(targetFull);
                if (string.IsNullOrEmpty(targetRoot))
                    return null;
                PushSegments(pending, targetFull[targetRoot.Length..]);
                resolved = targetRoot;
                continue;
            }

            resolved = candidate;
        }

        resolved = Path.TrimEndingDirectorySeparator(resolved);
        return File.Exists(resolved) || Directory.Exists(resolved) ? resolved : null;
    }

    private static void PushSegments(Stack<string> pending, string relative)
    {
        if (relative.Length == 0)
            return;
        var parts = relative.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
            pending.Push(parts[i]);
    }

    private static void Walk(string realRoot, string under, List<string> found, CancellationToken cancellationToken)
    {
        var dirInfo = new DirectoryInfo(string.IsNullOrEmpty(under) ? realRoot : Path.Combine(realRoot, under));
        foreach (var entry in dirInfo.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            var rel = $"{under}{entry.Name}";
            if (entry is DirectoryInfo)
            {
                if (!IsPassedOverDirectory(entry.Name))
                    Walk(realRoot, $"{rel}/", found, cancellationToken);
            }
            else
            {
                found.Add(rel);
            }
        }
    }

    private static void PruneEmpty(IReadOnlyList<string> stops, string? dir)
    {
        if (string.IsNullOrEmpty(dir))
            return;

        var current = NormalizeFullPath(dir);
        string? top = null;
        foreach (var stop in stops)
        {
            var resolvedStop = NormalizeFullPath(stop);
            if (IsWithin(resolvedStop, current))
            {
                top = resolvedStop;
                break;
            }
        }

        if (top is null)
            return;

        while (!string.Equals(current, top, PathComparison))
        {
            try
            {
                Directory.Delete(current, recursive: false);
            }
            catch
            {
                return;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                return;
            current = parent;
        }
    }
}
