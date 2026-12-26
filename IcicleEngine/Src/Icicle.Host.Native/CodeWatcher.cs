using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Icicle.Host.Native;

/// <summary>Compact value-type file identity (<c>Length</c>, <c>LastWriteUtcTicks</c>) avoiding per-poll <see cref="FileInfo"/> and string allocations.</summary>
public readonly record struct FileStamp(long Length, long LastWriteUtcTicks)
{
    public static readonly FileStamp Missing = new(-1, 0);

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

/// <summary>Remembers what every code revision was compiled from.</summary>
public sealed class CodeRevisionTracker
{
    private int _nextRevision;
    private readonly ConcurrentDictionary<int, (GameSource Source, SourceScan Scan)> _revisions = new();

    internal event Action? Recorded;

    public int NextRevision() => Interlocked.Increment(ref _nextRevision);

    /// <summary>Records the files of <paramref name="source"/> as they are now, right before <paramref name="revision"/> is compiled from them.</summary>
    public void Record(int revision, GameSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _revisions[revision] = (source, source.Scan());
        Recorded?.Invoke();
    }

    internal IEnumerable<(GameSource Source, SourceScan Scan)> Of(LoadedCode code)
    {
        foreach (var revision in code.SnapshotRevisions())
        {
            if (_revisions.TryGetValue(revision, out var recorded)) yield return recorded;
        }
    }
}

/// <summary>
/// Watches the files loaded Game code revisions were compiled from, and the directories where files can be added to them,
/// with one <see cref="FileSystemWatcher"/> per directory and debounce, falling back to stat polling only when OS directory
/// watching cannot be created or overflows.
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
    // Empty while no code is loaded and while the OS cannot watch every directory; both are polled.
    private readonly List<FileSystemWatcher> _fsWatchers = [];
    private HashSet<(string Path, bool Recursive)> _watched = [];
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
        _tracker.Recorded += WatchRecordedCode;

        WatchRecordedCode();
    }

    private void WatchRecordedCode()
    {
        var directories = _loaded().SelectMany(_tracker.Of).SelectMany(static r => r.Scan.Directories).ToHashSet();
        lock (_gate)
        {
            if (_stopped) return;
            WatchLocked(directories);
            if (_fsWatchers.Count == 0 && _unsettled.Count == 0)
                _timer.Change(_idleMs, Timeout.Infinite);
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
            StopWatchingLocked();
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
        try
        {
            var snapshot = _loaded().ToArray();
            var now = snapshot.SelectMany(_tracker.Of).Select(static r => r.Source).Distinct()
                .ToDictionary(static source => source, static source => source.Scan());

            lock (_gate)
            {
                if (_stopped) return false;
                WatchLocked(now.Values.SelectMany(static scan => scan.Directories).ToHashSet());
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
                        : (_fsWatchers.Count > 0 ? Timeout.Infinite : _idleMs);
                    _timer.Change(nextDelay, Timeout.Infinite);
                }
            }
        }

        return notify;
    }

    /// <summary>True when a file of <paramref name="code"/> was edited, added or removed since the last look.</summary>
    private bool Look(LoadedCode code, Dictionary<GameSource, SourceScan> now)
    {
        var last = _seen.GetOrCreateValue(code);
        var revisions = _tracker.Of(code).Where(revision => now.ContainsKey(revision.Source)).ToArray();
        var current = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        foreach (var (source, _) in revisions)
        {
            foreach (var (path, stamp) in now[source].Files) current[path] = stamp;
        }

        var found = false;
        foreach (var (_, loaded) in revisions)
        {
            foreach (var path in loaded.Files.Keys.Union(current.Keys).Union(last.Keys).ToArray())
            {
                var stamp = current.GetValueOrDefault(path, FileStamp.Missing);
                var previous = last.TryGetValue(path, out var seen) ? seen : loaded.Files.GetValueOrDefault(path, FileStamp.Missing);
                if (stamp == previous) continue;
                last[path] = stamp;
                found = true;
            }
        }
        return found;
    }

    private void WatchLocked(HashSet<(string Path, bool Recursive)> directories)
    {
        if (_fsWatchers.Count > 0 && _watched.SetEquals(directories)) return;

        StopWatchingLocked();
        _watched = directories;
        try
        {
            foreach (var (path, recursive) in directories) _fsWatchers.Add(Watch(path, recursive));
        }
        catch
        {
            StopWatchingLocked();
        }
    }

    private FileSystemWatcher Watch(string directory, bool recursive)
    {
        var watcher = new FileSystemWatcher(directory);
        try
        {
            watcher.IncludeSubdirectories = recursive;
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName |
                NotifyFilters.Size | NotifyFilters.CreationTime;
            watcher.Changed += OnFsEvent;
            watcher.Created += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnFsEvent;
            watcher.Error += OnFsError;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void StopWatchingLocked()
    {
        foreach (var watcher in _fsWatchers) watcher.Dispose();
        _fsWatchers.Clear();
    }

    public void Dispose()
    {
        _tracker.Recorded -= WatchRecordedCode;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            StopWatchingLocked();
        }
        _timer.Dispose();
    }
}
