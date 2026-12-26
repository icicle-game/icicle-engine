using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>
/// Tells which files under a folder were added, changed or removed, once they have been still for a while. The OS only says
/// when to look; what changed is the difference between two looks, so a folder moved in or an overflow of events loses
/// nothing. While the OS cannot watch the folder, as before it exists, it looks at intervals.
/// </summary>
internal sealed class FolderWatch : IDisposable
{
    private readonly RootFs _files;
    private readonly Action<IReadOnlyList<string>> _changed;
    private readonly Lock _gate = new();
    private readonly Lock _looking = new();
    private readonly Timer _timer;
    private FileSystemWatcher? _events;
    private Dictionary<string, FileStamp> _seen = [];
    private bool _disposed;

    public FolderWatch(RootFs files, Action<IReadOnlyList<string>> changed)
    {
        _files = files;
        _changed = changed;
        _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        lock (_looking)
        {
            // Before the first look, so that nothing falls between them.
            Listen();
            _seen = Look() ?? [];
        }
    }

    /// <summary>Calls <paramref name="touched"/> for every event under <paramref name="folder"/>; throws when the OS cannot watch it.</summary>
    public static FileSystemWatcher EventsOf(string folder, bool recursive, Action touched, Action failed)
    {
        var events = new FileSystemWatcher(folder);
        try
        {
            events.IncludeSubdirectories = recursive;
            events.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName |
                NotifyFilters.Size | NotifyFilters.CreationTime;
            events.Changed += (_, _) => touched();
            events.Created += (_, _) => touched();
            events.Deleted += (_, _) => touched();
            events.Renamed += (_, _) => touched();
            events.Error += (_, _) => failed();
            events.EnableRaisingEvents = true;
            return events;
        }
        catch
        {
            events.Dispose();
            throw;
        }
    }

    private void Listen()
    {
        FileSystemWatcher? events = null;
        try { events = EventsOf(_files.Root, recursive: true, () => LookIn(CodeWatcher.SettleMs), Deafen); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        lock (_gate)
        {
            if (_disposed) events?.Dispose();
            else _events = events;
        }
        if (events is null) LookIn(CodeWatcher.IdleMs);
    }

    private void Deafen()
    {
        lock (_gate)
        {
            _events?.Dispose();
            _events = null;
        }
        LookIn(CodeWatcher.SettleMs);
    }

    private void LookIn(int ms)
    {
        lock (_gate)
        {
            if (!_disposed) _timer.Change(ms, Timeout.Infinite);
        }
    }

    private void Tick()
    {
        // One look at a time, so that changes are told in their order.
        lock (_looking)
        {
            bool deaf;
            lock (_gate)
            {
                if (_disposed) return;
                deaf = _events is null;
            }
            if (deaf) Listen();
            if (Look() is not { } now)
            {
                LookIn(CodeWatcher.IdleMs);
                return;
            }
            var changed = now.Keys.Union(_seen.Keys)
                .Where(path => now.GetValueOrDefault(path, FileStamp.Missing) != _seen.GetValueOrDefault(path, FileStamp.Missing))
                .Order(StringComparer.Ordinal).ToArray();
            _seen = now;
            if (changed.Length > 0) _changed(changed);
        }
    }

    // Null when a folder went away during the look or cannot be read now.
    private Dictionary<string, FileStamp>? Look()
    {
        try
        {
            return _files.List().ToDictionary(static path => path, path => FileStamp.Of(Path.Combine(_files.Root, path)), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _events?.Dispose();
        }
        _timer.Dispose();
    }
}
