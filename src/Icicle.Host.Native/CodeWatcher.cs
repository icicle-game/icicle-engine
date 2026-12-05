using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

namespace Icicle.Host.Native;

/// <summary>Compact value-type file identity (<c>Length</c>, <c>LastWriteUtcTicks</c>) avoiding per-poll <see cref="FileInfo"/> and string allocations.</summary>
public readonly record struct FileStamp(long Length, long LastWriteUtcTicks)
{
    public static readonly FileStamp Missing = new(-1, 0);

    public bool Exists => Length >= 0;

    public string ToStampString() => Exists ? $"{LastWriteUtcTicks}:{Length}" : "none";

    public static FileStamp Parse(string? value)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(value, "none", StringComparison.Ordinal))
            return Missing;
        var sep = value.IndexOf(':');
        if (sep <= 0 || sep >= value.Length - 1)
            return Missing;
        var span = value.AsSpan();
        return long.TryParse(span[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) &&
               long.TryParse(span[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)
            ? new FileStamp(length, ticks)
            : Missing;
    }

    public static FileStamp Of(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new FileStamp(RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks);
        }
        catch
        {
            return Missing;
        }
    }
}

/// <summary>Tracks source file revisions loaded for one App build and settled edit count.</summary>
public sealed class LoadedCode
{
    private readonly Lock _gate = new();
    private readonly HashSet<int> _revisions = [];
    private int _changes;

    public LoadedCode(int? initialRevision = null)
    {
        if (initialRevision.HasValue)
            _revisions.Add(initialRevision.Value);
    }

    public int Changes
    {
        get => Volatile.Read(ref _changes);
        internal set => Volatile.Write(ref _changes, value);
    }

    public void AddRevision(int revision)
    {
        lock (_gate) _revisions.Add(revision);
    }

    public int[] SnapshotRevisions()
    {
        lock (_gate) return [.. _revisions];
    }

    internal void IncrementChanges() => Interlocked.Increment(ref _changes);
}

/// <summary>Records per-revision source file stamps (<c>mtimeTicks:size</c> or <c>none</c>) for change tracking.</summary>
public sealed class CodeRevisionTracker
{
    private int _nextRevision;
    private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, string>> _files = new();
    private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, FileStamp>> _stamps = new();

    internal event Action? Recorded;

    public int NextRevision() => Interlocked.Increment(ref _nextRevision);

    public void Record(int revision, IReadOnlyDictionary<string, string> files)
    {
        _files[revision] = files;
        var parsed = new Dictionary<string, FileStamp>(files.Count, StringComparer.Ordinal);
        foreach (var (path, raw) in files)
            parsed[path] = FileStamp.Parse(raw);
        _stamps[revision] = parsed;
        Recorded?.Invoke();
    }

    public IReadOnlyDictionary<string, string> FilesOf(int revision) =>
        _files.TryGetValue(revision, out var map) ? map : EmptyMap;

    internal IReadOnlyDictionary<string, FileStamp> StampsOf(int revision) =>
        _stamps.TryGetValue(revision, out var map) ? map : EmptyStampMap;

    public static string StampOf(string path) => FileStamp.Of(path).ToStampString();

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, FileStamp> EmptyStampMap =
        new Dictionary<string, FileStamp>(StringComparer.Ordinal);
}

/// <summary>
/// Watches loaded Game code revisions via a single recursive <see cref="FileSystemWatcher"/>
/// over their common ancestor directory with debounce, falling back to stat polling only when
/// OS directory watching cannot be created or overflows.
/// </summary>
public sealed class CodeWatcher : IDisposable
{
    public const int IdleMs = 500;
    public const int SettleMs = 150;

    private readonly CodeRevisionTracker _tracker;
    private readonly Func<IEnumerable<LoadedCode>> _loaded;
    private readonly Action _onChanged;
    private readonly int _idleMs;
    private readonly int _settleMs;
    private readonly ConditionalWeakTable<LoadedCode, Dictionary<string, FileStamp>> _seen = new();
    private readonly HashSet<LoadedCode> _unsettled = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _gate = new();
    private readonly Lock _pollLock = new();
    private readonly Timer _timer;
    private FileSystemWatcher? _fsWatcher;
    private string? _watchRoot;
    private bool _fsWatcherActive;
    private long _fsGeneration;
    private bool _stopped;

    public CodeWatcher(
        CodeRevisionTracker tracker,
        Func<IEnumerable<LoadedCode>> loaded,
        Action onChanged,
        int idleMs = IdleMs,
        int settleMs = SettleMs)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(onChanged);
        _tracker = tracker;
        _loaded = loaded;
        _onChanged = onChanged;
        _idleMs = idleMs;
        _settleMs = settleMs;
        _timer = new Timer(OnTimerTick, null, Timeout.Infinite, Timeout.Infinite);
        _tracker.Recorded += OnTrackerRecorded;

        var initialPaths = CollectTrackedPaths(_loaded().ToArray());
        lock (_gate)
        {
            if (!_stopped)
            {
                EnsureFsWatcherLocked(FindCommonRoot(initialPaths));
                if (!_fsWatcherActive)
                    _timer.Change(_idleMs, Timeout.Infinite);
            }
        }
    }

    private void OnTrackerRecorded()
    {
        try
        {
            var paths = CollectTrackedPaths(_loaded().ToArray());
            var root = FindCommonRoot(paths);
            lock (_gate)
            {
                if (_stopped) return;
                EnsureFsWatcherLocked(root);
                if (!_fsWatcherActive && _unsettled.Count == 0)
                    _timer.Change(_idleMs, Timeout.Infinite);
            }
        }
        catch
        {
            // Next poll will retry watcher attachment.
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        lock (_gate)
        {
            if (_stopped) return;
            _fsGeneration++;
            _timer.Change(_settleMs, Timeout.Infinite);
        }
    }

    private void OnFsError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_stopped) return;
            DisposeFsWatcherLocked();
            _fsGeneration++;
            _timer.Change(_settleMs, Timeout.Infinite);
        }
    }

    private void OnTimerTick(object? _)
    {
        if (!_pollLock.TryEnter()) return;
        bool notify;
        try { notify = PollCore(); }
        finally { _pollLock.Exit(); }
        if (notify) _onChanged();
    }

    /// <summary>Runs one poll iteration (also usable directly for deterministic tests).</summary>
    public void PollOnce()
    {
        bool notify;
        lock (_pollLock)
        {
            notify = PollCore();
        }
        if (notify) _onChanged();
    }

    private bool PollCore()
    {
        long genAtStart;
        lock (_gate)
        {
            if (_stopped) return false;
            genAtStart = _fsGeneration;
        }

        var notify = false;
        var hasUnsettled = false;
        string? commonRoot = null;
        try
        {
            var snapshot = _loaded().ToArray();
            var paths = CollectTrackedPaths(snapshot);
            commonRoot = FindCommonRoot(paths);

            var now = ReadStamps(paths);

            lock (_gate)
            {
                if (_stopped) return false;
                EnsureFsWatcherLocked(commonRoot);
                var found = false;
                foreach (var code in snapshot)
                {
                    if (!Look(code, now)) continue;
                    found = true;
                    _unsettled.Add(code);
                }

                if (!found && _unsettled.Count > 0)
                {
                    foreach (var code in snapshot)
                    {
                        if (_unsettled.Contains(code))
                        {
                            code.IncrementChanges();
                            notify = true;
                        }
                    }
                    _unsettled.Clear();
                }

                hasUnsettled = _unsettled.Count > 0;
            }
        }
        finally
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    var nextDelay = hasUnsettled || _fsGeneration != genAtStart
                        ? _settleMs
                        : (_fsWatcherActive ? Timeout.Infinite : _idleMs);
                    _timer.Change(nextDelay, Timeout.Infinite);
                }
            }
        }

        return notify;
    }

    private HashSet<string> CollectTrackedPaths(LoadedCode[] snapshot)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in snapshot)
        {
            foreach (var rev in code.SnapshotRevisions())
            {
                foreach (var p in _tracker.StampsOf(rev).Keys)
                    paths.Add(p);
            }
        }
        return paths;
    }

    private static Dictionary<string, FileStamp> ReadStamps(HashSet<string> paths)
    {
        var now = new Dictionary<string, FileStamp>(paths.Count, StringComparer.Ordinal);
        if (paths.Count == 0) return now;

        var byDir = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            now[path] = FileStamp.Missing;
            var dir = Path.GetDirectoryName(path);
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
            {
                now[path] = FileStamp.Of(path);
                continue;
            }
            if (!byDir.TryGetValue(dir, out var names))
            {
                names = new Dictionary<string, string>(StringComparer.Ordinal);
                byDir[dir] = names;
            }
            names[name] = path;
        }

        foreach (var (dir, names) in byDir)
        {
            try
            {
                var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
                var enumerable = new FileSystemEnumerable<(string FullPath, FileStamp Stamp)>(
                    dir,
                    (ref FileSystemEntry entry) =>
                    {
                        var fullPath = lookup[entry.FileName];
                        var stamp = (entry.Attributes & FileAttributes.ReparsePoint) != 0
                            ? FileStamp.Of(fullPath)
                            : new FileStamp(entry.Length, entry.LastWriteTimeUtc.Ticks);
                        return (fullPath, stamp);
                    },
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                        !entry.IsDirectory && lookup.ContainsKey(entry.FileName),
                };

                foreach (var (fullPath, stamp) in enumerable)
                    now[fullPath] = stamp;
            }
            catch
            {
                foreach (var fullPath in names.Values)
                    now[fullPath] = FileStamp.Of(fullPath);
            }
        }

        return now;
    }

    private bool Look(LoadedCode code, Dictionary<string, FileStamp> now)
    {
        var last = _seen.GetOrCreateValue(code);
        var found = false;
        foreach (var rev in code.SnapshotRevisions())
        {
            foreach (var (path, initialStamp) in _tracker.StampsOf(rev))
            {
                if (!now.TryGetValue(path, out var current)) continue;
                var previous = last.TryGetValue(path, out var seenStamp) ? seenStamp : initialStamp;
                if (current == previous) continue;
                last[path] = current;
                found = true;
            }
        }
        return found;
    }

    private void EnsureFsWatcherLocked(string? root)
    {
        if (string.Equals(root, _watchRoot, StringComparison.Ordinal) && _fsWatcher is not null)
            return;

        DisposeFsWatcherLocked();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return;

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += OnFsEvent;
            watcher.Created += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnFsEvent;
            watcher.Error += OnFsError;
            watcher.EnableRaisingEvents = true;
            _fsWatcher = watcher;
            _watchRoot = root;
            _fsWatcherActive = true;
        }
        catch
        {
            DisposeFsWatcherLocked();
        }
    }

    private void DisposeFsWatcherLocked()
    {
        var w = _fsWatcher;
        _fsWatcher = null;
        _watchRoot = null;
        _fsWatcherActive = false;
        if (w is null) return;
        try
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
        catch
        {
            // Ignore teardown errors when directory disappeared.
        }
    }

    private static string? FindCommonRoot(HashSet<string> paths)
    {
        string? common = null;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var p in paths)
        {
            string? dir;
            try { dir = Path.GetDirectoryName(Path.GetFullPath(p)); }
            catch { return null; }
            if (string.IsNullOrEmpty(dir)) return null;

            if (common is null)
            {
                common = dir;
                continue;
            }

            if (!string.Equals(Path.GetPathRoot(common), Path.GetPathRoot(dir), comparison))
                return null;

            while (!string.IsNullOrEmpty(common) && !IsSameOrParentDir(common, dir, comparison))
                common = Path.GetDirectoryName(common);

            if (string.IsNullOrEmpty(common))
                return null;
        }
        return common;
    }

    private static bool IsSameOrParentDir(string parent, string child, StringComparison comparison)
    {
        if (string.Equals(parent, child, comparison)) return true;
        if (!child.StartsWith(parent, comparison)) return false;
        if (parent.EndsWith(Path.DirectorySeparatorChar) || parent.EndsWith(Path.AltDirectorySeparatorChar))
            return true;
        var next = child[parent.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    public void Dispose()
    {
        _tracker.Recorded -= OnTrackerRecorded;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            DisposeFsWatcherLocked();
        }
        _timer.Dispose();
    }
}
