using Icicle.Editor.Commands;

namespace Icicle.Editor.Undo;

/// <summary>
/// What one <see cref="UndoableDrag{T}"/> edits. The delegates belong to the App or file the drag began in, whatever
/// the Editor shows by then. <paramref name="Prepare"/> runs once before the first write; when it answers
/// <see langword="false"/>, having told the user, the drag is cancelled.
/// </summary>
public sealed record DragTarget<T>(
    UndoLabel Label,
    UndoStack Undo,
    Func<T, IUndoRecorder, Task> Preview,
    Func<T, IUndoRecorder, Task> Write,
    Func<Task> Revert,
    Action<EditorToast> Toast,
    Func<IUndoRecorder, Task<bool>>? Prepare = null);

/// <summary>
/// One pointer drag as one Undo Group, from press to release. It shows the newest value, one write at a time, writes
/// the last value on release, and puts everything back when it, or the whole <see cref="UndoStack"/>, is cancelled.
/// A release or cancel that arrives while something is under way takes effect right after it. The first refused write
/// is told to the user, and so is a cancel that finds what it would put back changed elsewhere.
/// </summary>
public sealed class UndoableDrag<T>
{
    private readonly DragTarget<T> _target;
    private readonly IUndoGesture _group;
    private Task _work = Task.CompletedTask;
    private bool _busy;
    private bool _moved;
    private bool _unsent;
    private bool _told;
    private bool _cancelled;
    private T _newest = default!;

    /// <summary>Whether the drag goes on: neither released nor cancelled.</summary>
    public bool Active { get; private set; } = true;

    public UndoableDrag(DragTarget<T> target)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _group = target.Undo.Begin(target.Label, new UndoBeginOptions(Stop: StopAsync, Toast: target.Toast));
        if (target.Prepare is { } prepare) _work = PrepareAsync(prepare);
    }

    public void Move(T value)
    {
        if (!Active) return;
        _newest = value;
        _moved = _unsent = true;
        if (!_busy) _work = PreviewAsync();
    }

    /// <summary>Ends the drag at <paramref name="last"/>.</summary>
    public Task ReleaseAsync(T last)
    {
        if (Active) (_newest, _moved) = (last, true);
        return ReleaseAsync();
    }

    /// <summary>Ends the drag where it is; one that never moved writes nothing.</summary>
    public Task ReleaseAsync()
    {
        if (!Active) return Task.CompletedTask;
        Active = false;
        var written = FinishAsync();
        _group.End(written);
        return written;
    }

    public Task CancelAsync() => Active ? _group.CancelAsync() : Task.CompletedTask;

    private async Task PrepareAsync(Func<IUndoRecorder, Task<bool>> prepare)
    {
        _busy = true;
        var ready = false;
        try { ready = await prepare(_group); }
        catch (Exception ex) { Tell(ex); }
        // The group waits for this work before it puts back what was prepared, so this cannot wait for the group.
        if (!ready) EditorAsync.Track(_group.CancelAsync(), "drag.prepare");
        await PreviewAsync();
    }

    private async Task PreviewAsync()
    {
        _busy = true;
        while (_unsent && Active)
        {
            _unsent = false;
            await SendAsync(_target.Preview);
        }
        _busy = false;
    }

    private async Task FinishAsync()
    {
        await _work;
        if (_moved && !_cancelled && !_group.Dropped) await SendAsync(_target.Write);
    }

    private async Task StopAsync()
    {
        Active = false;
        _cancelled = true;
        await _work;
        await _target.Revert();
    }

    private async Task SendAsync(Func<T, IUndoRecorder, Task> write)
    {
        try { await write(_newest, _group); }
        catch (Exception ex) { Tell(ex); }
    }

    // A write cut off by what cancelled the drag, such as its App stopping, is no news.
    private void Tell(Exception ex)
    {
        if (_told || _cancelled || _group.Dropped) return;
        _told = true;
        _target.Toast(EditorToast.Failed(_target.Label.Invoke, ex.Message));
    }
}
