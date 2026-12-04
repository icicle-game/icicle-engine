using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Icicle.Host.Native;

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

/// <summary>Records per-revision source file stamps (<c>mtimeTicks:size</c> or <c>none</c>) for stat polling.</summary>
public sealed class CodeRevisionTracker
{
    private int _nextRevision;
    private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, string>> _files = new();

    public int NextRevision() => Interlocked.Increment(ref _nextRevision);

    public void Record(int revision, IReadOnlyDictionary<string, string> files) =>
        _files[revision] = files;

    public IReadOnlyDictionary<string, string> FilesOf(int revision) =>
        _files.TryGetValue(revision, out var map) ? map : EmptyMap;

    public static string StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "none";
        }
        catch
        {
            return "none";
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// Stat-polling watcher over loaded Game code revisions (avoids exhausting OS inotify instances).
/// Polls every <see cref="IdleMs"/> ms when idle and switches to <see cref="SettleMs"/> ms after a
/// change until edits settle before incrementing <see cref="LoadedCode.Changes"/>.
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
    private readonly ConditionalWeakTable<LoadedCode, Dictionary<string, string>> _seen = new();
    private readonly HashSet<LoadedCode> _unsettled = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _gate = new();
    private readonly Lock _pollLock = new();
    private readonly Timer _timer;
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
        _timer = new Timer(OnTimerTick, null, _idleMs, Timeout.Infinite);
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
        lock (_gate)
        {
            if (_stopped) return false;
        }

        var notify = false;
        var nextDelay = _idleMs;
        try
        {
            var snapshot = _loaded().ToArray();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var code in snapshot)
            {
                foreach (var rev in code.SnapshotRevisions())
                {
                    foreach (var p in _tracker.FilesOf(rev).Keys)
                        paths.Add(p);
                }
            }

            var now = new Dictionary<string, string>(paths.Count, StringComparer.Ordinal);
            foreach (var p in paths)
                now[p] = CodeRevisionTracker.StampOf(p);

            lock (_gate)
            {
                if (_stopped) return false;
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

                nextDelay = _unsettled.Count > 0 ? _settleMs : _idleMs;
            }
        }
        finally
        {
            lock (_gate)
            {
                if (!_stopped)
                    _timer.Change(nextDelay, Timeout.Infinite);
            }
        }

        return notify;
    }

    private bool Look(LoadedCode code, Dictionary<string, string> now)
    {
        var last = _seen.GetOrCreateValue(code);
        var found = false;
        foreach (var rev in code.SnapshotRevisions())
        {
            foreach (var (path, initialStamp) in _tracker.FilesOf(rev))
            {
                if (!now.TryGetValue(path, out var current)) continue;
                var previous = last.TryGetValue(path, out var seenStamp) ? seenStamp : initialStamp;
                if (string.Equals(current, previous, StringComparison.Ordinal)) continue;
                last[path] = current;
                found = true;
            }
        }
        return found;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
        }
        _timer.Dispose();
    }
}
