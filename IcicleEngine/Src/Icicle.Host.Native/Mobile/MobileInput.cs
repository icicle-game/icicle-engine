using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Physical pixel input for the single mobile window. The first finger alone drives UI clicks.</summary>
public sealed class MobileInput : IHostInput
{
    private readonly HostInputQueue _queue = new();
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (double X, double Y)> _touches = [];
    private int? _primary;
    private bool _composing, _focused;
    private HostImeState? _ime;

    public event Action<HostImeState?>? ImeChanged;
    public IReadOnlyList<HostInputEvent> Drain() => _queue.Drain();

    internal void Focus(bool focused, bool background)
    {
        _focused = focused;
        if (!focused)
        {
            CancelTouches();
            foreach (var (code, key) in _keys) _queue.Push(new KeyInputEvent("main", KeyPhase.Up, code, key));
            _keys.Clear();
            CancelComposition();
            SetImeState("main", null);
        }
        _queue.Push(new FocusInputEvent("main", focused, background));
    }

    public void Touch(int id, TouchPhase phase, double x, double y)
    {
        if (!_focused || !double.IsFinite(x) || !double.IsFinite(y)) return;
        if (phase == TouchPhase.Start)
        {
            if (_touches.ContainsKey(id)) return;
            if (_touches.Count == 0) _primary = id;
        }
        else if (!_touches.ContainsKey(id)) return;
        bool ended = phase is TouchPhase.End or TouchPhase.Cancel;
        if (ended) _touches.Remove(id);
        else _touches[id] = (x, y);
        _queue.Push(new TouchInputEvent("main", phase, id, x, y));
        if (id != _primary) return;
        var pointer = phase switch
        {
            TouchPhase.Start => PointerPhase.Down,
            TouchPhase.Move => PointerPhase.Move,
            TouchPhase.End => PointerPhase.Up,
            _ => PointerPhase.Cancel,
        };
        _queue.Push(new PointerInputEvent("main", pointer, id, x, y, 0, ended ? 0 : 1));
        if (ended) _primary = null;
    }

    public void CancelTouches()
    {
        foreach (var (id, position) in _touches)
        {
            _queue.Push(new TouchInputEvent("main", TouchPhase.Cancel, id, position.X, position.Y));
            if (id == _primary) _queue.Push(new PointerInputEvent("main", PointerPhase.Cancel, id, position.X, position.Y, 0, 0));
        }
        _primary = null;
        _touches.Clear();
    }

    public void SetImeState(string window, HostImeState? state)
    {
        if (window != "main" || _ime == state) return;
        _ime = state;
        if (state is null) CancelComposition();
        ImeChanged?.Invoke(state);
    }

    public void Compose(string text, int cursor)
    {
        if (!_focused) return;
        if (!_composing) _queue.Push(new ImeInputEvent("main", ImePhase.Start, ""));
        _composing = true;
        _queue.Push(new ImeInputEvent("main", ImePhase.Update, text, Math.Clamp(cursor, 0, text.Length)));
    }

    public void CancelComposition()
    {
        if (_composing) _queue.Push(new ImeInputEvent("main", ImePhase.Cancel, ""));
        _composing = false;
    }

    public void Commit(string text)
    {
        if (!_focused) return;
        if (_composing) _queue.Push(new ImeInputEvent("main", ImePhase.Commit, text));
        else if (text.Length > 0) _queue.Push(new TextInputEvent("main", text));
        _composing = false;
    }

    public void Key(KeyPhase phase, string code, string key, bool repeat = false)
    {
        if (!_focused) return;
        if (phase == KeyPhase.Down) _keys[code] = key;
        else if (!_keys.Remove(code)) return;
        _queue.Push(new KeyInputEvent("main", phase, code, key, repeat));
    }
}
