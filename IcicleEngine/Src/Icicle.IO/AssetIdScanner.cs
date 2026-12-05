using System.Buffers;
using System.IO.Enumeration;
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
    public const int MaxHeadBytes = 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly EnumerationOptions EnumOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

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
        var buffer = ArrayPool<byte>.Shared.Rent(HeadBytes);
        try
        {
            var headBuf = buffer.AsSpan(0, HeadBytes);
            foreach (var dir in _dirs)
            {
                var prefix = string.IsNullOrEmpty(dir) ? string.Empty : $"{dir.TrimEnd('/', '\\')}/";
                Walk(prefix, authoredEndings, found, ordered, headBuf);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        _heads = found;
        return [.. AssetId.AssetIdsIn(ordered, authoredEndings, static entry => entry.Text)];
    }

    private void Walk(
        string dir,
        IReadOnlyList<string> authoredEndings,
        Dictionary<string, CachedHead> found,
        List<(string Path, CachedHead Head)> ordered,
        Span<byte> headBuffer)
    {
        var fullDir = string.IsNullOrEmpty(dir) ? _root : Path.Combine(_root, dir);
        List<ScannedEntry> entries;
        try
        {
            var enumerable = new FileSystemEnumerable<ScannedEntry>(
                fullDir,
                (ref FileSystemEntry entry) =>
                {
                    var name = entry.FileName.ToString();
                    if (entry.IsDirectory)
                    {
                        return RootFs.IsPassedOverDirectory(name)
                            ? default
                            : new ScannedEntry(name, $"{dir}{name}", IsDirectory: true, default);
                    }
                    var rel = $"{dir}{name}";
                    if (!AssetId.MayHoldAssetId(rel, authoredEndings))
                        return default;
                    var stamp = new FileStamp(entry.LastWriteTimeUtc.Ticks, entry.CreationTimeUtc.Ticks, entry.Length);
                    return new ScannedEntry(name, rel, IsDirectory: false, stamp);
                },
                EnumOptions)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                    (entry.Attributes & FileAttributes.ReparsePoint) == 0,
            };

            entries = [];
            foreach (var item in enumerable)
            {
                if (item.Name is not null)
                    entries.Add(item);
            }
        }
        catch
        {
            return;
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.IsDirectory)
            {
                Walk($"{entry.RelativePath}/", authoredEndings, found, ordered, headBuffer);
                continue;
            }

            try
            {
                var cached = _heads.TryGetValue(entry.RelativePath, out var known) && known.Stamp == entry.Stamp
                    ? known
                    : new CachedHead(entry.Stamp, ReadHead(Path.Combine(fullDir, entry.Name), headBuffer));
                if (found.TryAdd(entry.RelativePath, cached))
                    ordered.Add((entry.RelativePath, cached));
            }
            catch
            {
                // Gone or unreadable since directory listing: treat as having no id.
            }
        }
    }

    private static string ReadHead(string fullPath, Span<byte> buffer)
    {
        using var handle = File.OpenHandle(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var read = ReadAtLeast(handle, buffer, fileOffset: 0);
        var text = Utf8NoBom.GetString(buffer[..read]);
        if (read == buffer.Length && EndsInCommentOrPartialFirstLineRegex().IsMatch(text))
        {
            var length = RandomAccess.GetLength(handle);
            var capacity = (int)Math.Min(Math.Max(length, read), MaxHeadBytes);
            var full = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                buffer[..read].CopyTo(full);
                var offset = read;
                while (offset < MaxHeadBytes)
                {
                    if (offset == full.Length)
                    {
                        var nextSize = Math.Min(checked(full.Length * 2), MaxHeadBytes);
                        var next = ArrayPool<byte>.Shared.Rent(nextSize);
                        full.AsSpan(0, offset).CopyTo(next);
                        ArrayPool<byte>.Shared.Return(full);
                        full = next;
                    }
                    var toRead = Math.Min(full.Length - offset, MaxHeadBytes - offset);
                    var n = RandomAccess.Read(handle, full.AsSpan(offset, toRead), offset);
                    if (n == 0) break;
                    offset += n;
                }
                return Utf8NoBom.GetString(full.AsSpan(0, offset));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(full);
            }
        }
        return text;
    }

    private static int ReadAtLeast(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> destination, long fileOffset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = RandomAccess.Read(handle, destination[total..], fileOffset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private readonly record struct ScannedEntry(string Name, string RelativePath, bool IsDirectory, FileStamp Stamp);

    private readonly record struct FileStamp(long LastWriteTicks, long CreationTicks, long Size);

    private readonly record struct CachedHead(FileStamp Stamp, string Text);
}
