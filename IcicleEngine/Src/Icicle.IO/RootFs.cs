using Icicle.Core;

namespace Icicle.IO;

/// <summary>Configuration options for <see cref="RootFs"/>.</summary>
public sealed record RootFsOptions(
    string Label = "root",
    Func<IReadOnlyList<string>>? PruneStop = null);

/// <summary>
/// Root-confined filesystem operations: rejects root itself and path traversal;
/// writes atomically via <see cref="AtomicFile.WriteWholeAsync"/>; returns sorted forward-slash
/// paths skipping hidden directories, <c>node_modules</c>, <c>bin</c>, and <c>obj</c>; and prunes
/// empty parent directories on move and remove.
/// </summary>
public sealed class RootFs : IHostFiles
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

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

    /// <summary>Resolves <paramref name="relativePath"/> under <see cref="Root"/> after verifying it does not leave the root.</summary>
    public string Inside(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var target = NormalizeFullPath(string.IsNullOrEmpty(relativePath) ? _top : Path.GetFullPath(relativePath, _top));
        if (string.Equals(target, _top, PathComparison) || !IsWithin(_top, target))
            throw OutsideError(relativePath);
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

    /// <summary>Writes a new file whole; <see langword="false"/>, leaving what is there, when the path is taken.</summary>
    public Task<bool> CreateAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        AtomicFile.CreateWholeAsync(Inside(path), bytes, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(string dir = "", CancellationToken cancellationToken = default) =>
        Task.FromResult(List(dir, cancellationToken));

    public IReadOnlyList<string> List(string dir = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dir);
        cancellationToken.ThrowIfCancellationRequested();

        var target = NormalizeFullPath(string.IsNullOrEmpty(dir) ? _top : Path.GetFullPath(dir, _top));
        if (!string.Equals(target, _top, PathComparison) && !IsWithin(_top, target))
            throw OutsideError(dir);

        if (!Directory.Exists(target))
            return [];

        var found = new List<string>();
        Walk(target, string.Empty, found, cancellationToken);
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = Inside(from);
        var target = Inside(to);

        // shortcut: a concurrent create between this check and Move is caught by overwrite: false on files.
        if (Path.Exists(target))
            throw new IOException($"\"{to}\" already exists.");
        if (!Path.Exists(source))
            throw new NotFoundError($"No file \"{from}\".");

        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        try
        {
            if (Directory.Exists(source))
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
        if (!Path.Exists(file))
            throw new NotFoundError($"No file \"{path}\".");

        try
        {
            if (Directory.Exists(file))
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

    /// <summary>Tests lexical containment, including the root itself, using the platform's path rules.</summary>
    public static bool IsWithin(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path);
        return rel != ".." &&
            !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !rel.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(rel);
    }

    private static void Walk(string rootDir, string under, List<string> found, CancellationToken cancellationToken)
    {
        var dirInfo = new DirectoryInfo(string.IsNullOrEmpty(under) ? rootDir : Path.Combine(rootDir, under));
        foreach (var entry in dirInfo.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rel = $"{under}{entry.Name}";
            if (entry is DirectoryInfo)
            {
                if (!IsPassedOverDirectory(entry.Name))
                    Walk(rootDir, $"{rel}/", found, cancellationToken);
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
