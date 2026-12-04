using System.Text;
using System.Text.RegularExpressions;
using Icicle.Core;

namespace Icicle.IO;

/// <summary>
/// Recursively scans directories under a root for Asset Ids, reading only the first
/// <see cref="AssetId.HeadBytes"/> (4096) bytes unless leading TOML comments or an incomplete first
/// non-comment line reach the buffer end, and caching file heads by <c>(mtime, ctime, size)</c>.
/// </summary>
public sealed partial class AssetIdScanner
{
    public const int HeadBytes = AssetId.HeadBytes;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly string _root;
    private readonly IReadOnlyList<string> _dirs;
    private Dictionary<string, CachedHead> _heads = new(StringComparer.Ordinal);

    public AssetIdScanner(string root, IReadOnlyList<string>? dirs = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        _root = root;
        _dirs = dirs ?? [string.Empty];
    }

    [GeneratedRegex(@"^\uFEFF?(?:[ \t]*(?:#[^\n]*)?\r?\n)*[^\n]*$")]
    private static partial Regex EndsInCommentOrPartialFirstLineRegex();

    /// <summary>
    /// Scans configured subdirectories for files matching <paramref name="authoredEndings"/> or
    /// sidecar suffixes, returning <c>(assetPath, id)</c> pairs in deterministic ordinal order.
    /// </summary>
    public IReadOnlyList<(string Path, string Id)> Scan(IReadOnlyList<string> authoredEndings)
    {
        ArgumentNullException.ThrowIfNull(authoredEndings);
        var found = new Dictionary<string, CachedHead>(StringComparer.Ordinal);
        var ordered = new List<(string Path, CachedHead Head)>();
        var buffer = new byte[HeadBytes];

        foreach (var dir in _dirs)
        {
            var prefix = string.IsNullOrEmpty(dir) ? string.Empty : $"{dir.TrimEnd('/', '\\')}/";
            Walk(prefix, authoredEndings, found, ordered, buffer);
        }

        _heads = found;
        return [.. AssetId.AssetIdsIn(ordered, authoredEndings, static entry => entry.Text)];
    }

    private void Walk(
        string dir,
        IReadOnlyList<string> authoredEndings,
        Dictionary<string, CachedHead> found,
        List<(string Path, CachedHead Head)> ordered,
        byte[] buffer)
    {
        FileSystemInfo[] entries;
        try
        {
            var fullDir = string.IsNullOrEmpty(dir) ? _root : Path.Combine(_root, dir);
            entries = new DirectoryInfo(fullDir).GetFileSystemInfos();
        }
        catch
        {
            return;
        }

        Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        foreach (var entry in entries)
        {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            var rel = $"{dir}{entry.Name}";
            if (entry is DirectoryInfo)
            {
                if (!RootFs.IsPassedOverDirectory(entry.Name))
                    Walk($"{rel}/", authoredEndings, found, ordered, buffer);
                continue;
            }

            if (entry is not FileInfo file || !AssetId.MayHoldAssetId(rel, authoredEndings))
                continue;

            try
            {
                var stamp = new FileStamp(file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks, file.Length);
                var cached = _heads.TryGetValue(rel, out var known) && known.Stamp == stamp
                    ? known
                    : new CachedHead(stamp, ReadHead(file.FullName, buffer));
                if (found.TryAdd(rel, cached))
                    ordered.Add((rel, cached));
            }
            catch
            {
                // Gone or unreadable since directory listing: treat as having no id.
            }
        }
    }

    private static string ReadHead(string fullPath, byte[] buffer)
    {
        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var text = Utf8NoBom.GetString(buffer, 0, read);
        if (read == buffer.Length && EndsInCommentOrPartialFirstLineRegex().IsMatch(text))
        {
            using var ms = new MemoryStream(checked((int)Math.Min(Math.Max(stream.Length, read), int.MaxValue)));
            ms.Write(buffer, 0, read);
            stream.CopyTo(ms);
            return Utf8NoBom.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        return text;
    }

    private readonly record struct FileStamp(long LastWriteTicks, long CreationTicks, long Size);

    private readonly record struct CachedHead(FileStamp Stamp, string Text);
}
