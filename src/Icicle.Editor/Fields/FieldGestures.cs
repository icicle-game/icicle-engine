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
    void Preview(TNext next, IUndoRecorder group);
    Task WriteAsync(TNext next, IUndoRecorder group);
    Task RevertAsync();
}

/// <summary>
/// Coordinates field edits against <see cref="UndoStack"/>: whole edits and drags produce single Undo Groups,
/// repeated keyboard steps within the burst window merge, and active drags revert cleanly on cancel.
/// </summary>
public sealed class FieldGestures
{
    private interface IActiveDrag
    {
        string Key { get; }
        IUndoGesture Group { get; }
    }

    private sealed record ActiveDrag<T, TStart, TNext>(
        IFieldTarget<T, TStart, TNext> Target,
        TStart From,
        IUndoGesture Group) : IActiveDrag
    {
        public string Key => Target.Key;
    }

    private readonly Func<string, string> _joinOf;
    private IActiveDrag? _drag;

    public bool Active => _drag is not null;

    public FieldGestures(Func<double> nowMs, Func<double>? keyBurstMs = null)
    {
        _joinOf = KeyBurstTracker.Create(nowMs, keyBurstMs);
    }

    public Task CancelAsync() => _drag?.Group.CancelAsync() ?? Task.CompletedTask;

    public Task EditAsync<T, TStart, TNext>(
        IFieldTarget<T, TStart, TNext> target,
        FieldEdit<T> edit,
        IUndoRecorder? into = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(edit);

        var held = _drag is ActiveDrag<T, TStart, TNext> active &&
            string.Equals(active.Key, target.Key, StringComparison.Ordinal)
            ? active
            : null;

        if (edit.Phase == FieldPhase.Cancel)
            return held?.Group.CancelAsync() ?? Task.CompletedTask;

        if (edit.Phase is FieldPhase.Set or FieldPhase.Step)
        {
            Task Write(IUndoRecorder group) => target.WriteAsync(target.Next(target.Start(), edit.Apply), group);
            if (into is not null) return Write(into);
            return target.Undo.GroupAsync(
                target.Label,
                Write,
                edit.Phase == FieldPhase.Step ? _joinOf(target.Key) : null);
        }

        var current = held ?? Begin(target);
        var next = current.Target.Next(current.From, edit.Apply);
        if (edit.Phase == FieldPhase.Drag)
        {
            current.Target.Preview(next, current.Group);
            return Task.CompletedTask;
        }

        _drag = null;
        var written = current.Target.WriteAsync(next, current.Group);
        current.Group.End(written);
        return written;
    }

    private ActiveDrag<T, TStart, TNext> Begin<T, TStart, TNext>(IFieldTarget<T, TStart, TNext> target)
    {
        if (_drag is not null) EditorAsync.Track(_drag.Group.CancelAsync(), "field.cancel_drag");
        var from = target.Start();
        IUndoGesture? groupRef = null;
        var group = target.Undo.Begin(target.Label, new UndoBeginOptions(
            Stop: () =>
            {
                if (_drag is not null && ReferenceEquals(_drag.Group, groupRef))
                    _drag = null;
                return target.RevertAsync();
            }));
        groupRef = group;
        var started = new ActiveDrag<T, TStart, TNext>(target, from, group);
        _drag = started;
        return started;
    }
}
