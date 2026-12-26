using Icicle.Editor.Commands;
using Icicle.Editor.Undo;

namespace Icicle.Editor.Fields;

/// <summary>Adapter describing one editable field target participating in <see cref="FieldGestures"/>.</summary>
public interface IFieldTarget<T, TStart, TNext>
{
    string Key { get; }
    UndoLabel Label { get; }
    UndoStack Undo { get; }
    TStart Start();
    TNext Next(TStart from, Func<T, T> apply);
    Task PreviewAsync(TNext next, IUndoRecorder group);
    Task WriteAsync(TNext next, IUndoRecorder group);
    Task RevertAsync();
}

/// <summary>
/// Coordinates field edits against <see cref="UndoStack"/>: whole edits and drags produce single Undo Groups,
/// repeated keyboard steps within the burst window merge, and a refused write is told through <paramref name="toast"/>.
/// </summary>
public sealed class FieldGestures(Func<double> nowMs, Action<EditorToast> toast, Func<double>? keyBurstMs = null)
{
    private interface IFieldDrag
    {
        bool Active { get; }
        Task CancelAsync();
    }

    private sealed record FieldDrag<T, TStart, TNext>(
        IFieldTarget<T, TStart, TNext> Target,
        TStart From,
        UndoableDrag<TNext> Drag) : IFieldDrag
    {
        public bool Active => Drag.Active;
        public Task CancelAsync() => Drag.CancelAsync();
    }

    private readonly Func<string, string> _joinOf = KeyBurstTracker.Create(nowMs, keyBurstMs);
    private IFieldDrag? _drag;

    public bool Active => _drag is { Active: true };

    public Task CancelAsync() => _drag?.CancelAsync() ?? Task.CompletedTask;

    public Task EditAsync<T, TStart, TNext>(
        IFieldTarget<T, TStart, TNext> target,
        FieldEdit<T> edit,
        IUndoRecorder? into = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(edit);

        var held = _drag is FieldDrag<T, TStart, TNext> { Active: true } active &&
            string.Equals(active.Target.Key, target.Key, StringComparison.Ordinal)
            ? active
            : null;

        if (edit.Phase == FieldPhase.Cancel)
            return held?.CancelAsync() ?? Task.CompletedTask;

        if (edit.Phase is FieldPhase.Set or FieldPhase.Step)
        {
            async Task Write(IUndoRecorder group)
            {
                try { await target.WriteAsync(target.Next(target.Start(), edit.Apply), group); }
                catch (Exception ex) { toast(EditorToast.Failed(target.Label.Invoke, ex.Message)); }
            }
            if (into is not null) return Write(into);
            return target.Undo.GroupAsync(
                target.Label,
                Write,
                edit.Phase == FieldPhase.Step ? _joinOf(target.Key) : null);
        }

        var current = held ?? Begin(target);
        var next = current.Target.Next(current.From, edit.Apply);
        if (edit.Phase != FieldPhase.Drag) return current.Drag.ReleaseAsync(next);
        current.Drag.Move(next);
        return Task.CompletedTask;
    }

    private FieldDrag<T, TStart, TNext> Begin<T, TStart, TNext>(IFieldTarget<T, TStart, TNext> target)
    {
        EditorAsync.Track(CancelAsync(), "field.cancel_drag");
        var started = new FieldDrag<T, TStart, TNext>(target, target.Start(), new UndoableDrag<TNext>(new DragTarget<TNext>(
            target.Label, target.Undo, target.PreviewAsync, target.WriteAsync, target.RevertAsync, toast)));
        _drag = started;
        return started;
    }
}
