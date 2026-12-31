namespace Icicle.Core;

/// <summary>The buttons of a gamepad, named as on an Xbox controller; a value holds every button that is down at once.</summary>
[Flags]
public enum GamepadButton
{
    None = 0,
    A = 1,
    B = 2,
    X = 4,
    Y = 8,
    LeftBumper = 16,
    RightBumper = 32,
    Back = 64,
    Start = 128,
    Guide = 256,
    LeftStick = 512,
    RightStick = 1024,
    DpadUp = 2048,
    DpadRight = 4096,
    DpadDown = 8192,
    DpadLeft = 16384,
}

/// <summary>The sticks and triggers of a gamepad: a stick goes from -1 to 1 with right and down positive, a trigger from 0 to 1.</summary>
public enum GamepadAxis
{
    LeftX = 0,
    LeftY = 1,
    RightX = 2,
    RightY = 3,
    LeftTrigger = 4,
    RightTrigger = 5,
}

[Flags]
public enum InputModifier
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8,
}

/// <summary>What a mouse, pen or finger did.</summary>
public enum PointerPhase
{
    /// <summary>A button was pressed, or a finger touched.</summary>
    Down,
    /// <summary>It moved, with or without a button held.</summary>
    Move,
    /// <summary>A button was released, or the finger left.</summary>
    Up,
    /// <summary>The press ended without a release, as when the window loses focus.</summary>
    Cancel,
}

/// <summary>Whether a key went down or up.</summary>
public enum KeyPhase
{
    Down,
    Up,
}

public enum ImePhase
{
    Start,
    Update,
    Commit,
    Cancel,
}

/// <summary>What a finger on the screen did.</summary>
public enum TouchPhase
{
    Start,
    Move,
    End,
    /// <summary>The system took the touch away, as when the window loses focus.</summary>
    Cancel,
}

/// <param name="Latin">Only names and numbers are typed, so the Host keeps the input method off.</param>
public sealed record HostImeState(
    (float X, float Y, float Width, float Height) Rect,
    string? Text = null,
    (int Start, int End)? Selection = null,
    bool Latin = false);

/// <summary>Something the player did in a window, with a key, the pointer, a finger or a gamepad.</summary>
/// <param name="Window">The id of the window it happened in: <c>main</c> for the main one.</param>
public abstract record HostInputEvent(string Window);

/// <summary>A mouse, pen or finger moved, or one of its buttons went down or up.</summary>
/// <param name="Window">The id of the window it happened in: <c>main</c> for the main one.</param>
/// <param name="Phase">What it did.</param>
/// <param name="PointerId">Tells several fingers and pens apart.</param>
/// <param name="X">Pixels from the left edge of the window; it stays put while the pointer is locked.</param>
/// <param name="Y">Pixels from the top edge of the window; it stays put while the pointer is locked.</param>
/// <param name="Button">The button that changed: 0 left, 1 middle, 2 right, 3 and 4 the side buttons, -1 for a move.</param>
/// <param name="Buttons">Every button held after the event, added up: 1 left, 2 right, 4 middle, 8 and 16 the side buttons.</param>
/// <param name="Modifiers">The modifier keys held.</param>
/// <param name="Dx">Pixels moved to the right while the pointer is locked, otherwise null.</param>
/// <param name="Dy">Pixels moved down while the pointer is locked, otherwise null.</param>
public sealed record PointerInputEvent(
    string Window,
    PointerPhase Phase,
    int PointerId,
    double X,
    double Y,
    int Button,
    int Buttons,
    InputModifier Modifiers = InputModifier.None,
    double? Dx = null,
    double? Dy = null) : HostInputEvent(Window);

public sealed record WheelInputEvent(
    string Window,
    double X,
    double Y,
    double Dx,
    double Dy,
    InputModifier Modifiers = InputModifier.None) : HostInputEvent(Window);

/// <summary>A key went down or up.</summary>
/// <param name="Window">The id of the window it happened in: <c>main</c> for the main one.</param>
/// <param name="Phase">Whether it went down or up.</param>
/// <param name="Code">The place of the key, named after a US keyboard and the same on every layout: <c>KeyA</c>, <c>ArrowUp</c>,
/// <c>Space</c>.</param>
/// <param name="Key">What the key types on the layout of the player: <c>a</c>, <c>Enter</c>.</param>
/// <param name="Repeat">True for the further <see cref="KeyPhase.Down"/> events that a held key sends.</param>
/// <param name="Modifiers">The modifier keys held.</param>
public sealed record KeyInputEvent(
    string Window,
    KeyPhase Phase,
    string Code,
    string Key,
    bool Repeat = false,
    InputModifier Modifiers = InputModifier.None) : HostInputEvent(Window);

public sealed record TextInputEvent(string Window, string Text) : HostInputEvent(Window);

public sealed record ImeInputEvent(
    string Window,
    ImePhase Phase,
    string Text,
    int? Cursor = null) : HostInputEvent(Window);

public sealed record DropInputEvent(
    string Window,
    double X,
    double Y,
    IReadOnlyList<string> Paths) : HostInputEvent(Window);

/// <summary>A window got or lost the keyboard.</summary>
/// <param name="Window">The id of the window it happened in: <c>main</c> for the main one.</param>
/// <param name="Focused">Whether the keys of the player go to this window.</param>
/// <param name="Background">Whether the game is out of sight, as in a hidden browser tab or after the player left the app on a phone.</param>
public sealed record FocusInputEvent(string Window, bool Focused, bool Background = false) : HostInputEvent(Window);

public sealed record GamepadInputEvent(
    string Window,
    int GamepadId,
    bool Connected,
    GamepadButton Buttons,
    float[] Axes) : HostInputEvent(Window);

/// <summary>A finger touched the screen, moved on it or left it; phones and browsers send it, the desktop does not.</summary>
/// <param name="Window">The id of the window it happened in: <c>main</c> for the main one.</param>
/// <param name="Phase">What the finger did.</param>
/// <param name="TouchId">The number of the finger, the same from its <see cref="TouchPhase.Start"/> to its <see cref="TouchPhase.End"/>.</param>
/// <param name="X">Pixels from the left edge of the window.</param>
/// <param name="Y">Pixels from the top edge of the window.</param>
public sealed record TouchInputEvent(
    string Window,
    TouchPhase Phase,
    int TouchId,
    double X,
    double Y) : HostInputEvent(Window);

/// <summary>
/// What all players of a game do in the Step it comes in. The connection to them sends it and not a window; as part of the input, it
/// is in every recording.
/// </summary>
/// <param name="Player">The number of the player at this machine.</param>
/// <param name="Data">Who is there, and what of their input has changed.</param>
public sealed record PlayersInputEvent(uint Player, ReadOnlyMemory<byte> Data) : HostInputEvent("main");

/// <summary>Pull-based Host input and IME bridge drained once per Step.</summary>
public interface IHostInput
{
    IReadOnlyList<HostInputEvent> Drain();
    void SetImeState(string window, HostImeState? state) { }
    void SetCursor(string window, string cursor) { }
    /// <summary>
    /// Hides the mouse cursor and holds it in place, so that <see cref="InputStateStore.MouseDelta"/> goes on without end; false
    /// frees it, and so does a window that loses focus.
    /// </summary>
    void SetPointerLock(string window, bool locked) { }
    Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Tracks held keys and pointers per window so focus loss lifts them cleanly.</summary>
public sealed class HeldInputTracker
{
    private readonly record struct WindowKeyId(string Window, string Code);
    private readonly record struct WindowPointerId(string Window, int PointerId);

    private readonly Dictionary<WindowKeyId, KeyInputEvent> _keys = [];
    private readonly Dictionary<WindowPointerId, PointerInputEvent> _pointers = [];

    /// <summary>Returns <see langword="false"/> for key/pointer releases of something not currently held.</summary>
    public bool Track(HostInputEvent ev)
    {
        if (ev is KeyInputEvent ke)
        {
            var id = new WindowKeyId(ke.Window, ke.Code);
            if (ke.Phase == KeyPhase.Down)
            {
                _keys[id] = ke;
                return true;
            }
            return _keys.Remove(id);
        }
        if (ev is PointerInputEvent pe)
        {
            var id = new WindowPointerId(pe.Window, pe.PointerId);
            switch (pe.Phase)
            {
                case PointerPhase.Move:
                    if (_pointers.ContainsKey(id)) _pointers[id] = pe;
                    return true;
                case PointerPhase.Down:
                    _pointers[id] = pe;
                    return true;
                case PointerPhase.Cancel:
                    _pointers.Remove(id);
                    return true;
                case PointerPhase.Up:
                    if (!_pointers.ContainsKey(id)) return false;
                    if (pe.Buttons != 0) _pointers[id] = pe;
                    else _pointers.Remove(id);
                    return true;
            }
        }
        return true;
    }

    public IReadOnlyList<HostInputEvent> Release(string window, bool keysOnly = false)
    {
        var released = new List<HostInputEvent>();
        foreach (var (id, ke) in _keys.Where(kv => string.Equals(kv.Key.Window, window, StringComparison.Ordinal)).ToArray())
        {
            _keys.Remove(id);
            released.Add(ke with { Phase = KeyPhase.Up, Repeat = false, Modifiers = InputModifier.None });
        }
        if (!keysOnly)
        {
            foreach (var (id, pe) in _pointers.Where(kv => string.Equals(kv.Key.Window, window, StringComparison.Ordinal)).ToArray())
            {
                _pointers.Remove(id);
                released.Add(new PointerInputEvent(
                    window, PointerPhase.Cancel, pe.PointerId, pe.X, pe.Y, pe.Button, 0, InputModifier.None));
            }
        }
        return released;
    }
}

public readonly record struct GamepadPollState(int GamepadId, GamepadButton Buttons, float[] Axes);

/// <summary>Diffs polled gamepad snapshots across frames using an axis dead-change epsilon.</summary>
public sealed class GamepadTracker(float axisEpsilon = 1e-4f)
{
    private readonly Dictionary<int, (GamepadButton Buttons, float[] Axes)> _previous = [];

    public bool HasConnected => _previous.Count > 0;

    /// <summary>Allocates only when an event is emitted; the snapshot axes are copied, never retained.</summary>
    public IReadOnlyList<HostInputEvent> Diff(string window, IReadOnlyList<GamepadPollState> snapshots)
    {
        List<HostInputEvent>? events = null;
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snap = snapshots[i];
            if (_previous.TryGetValue(snap.GamepadId, out var prev) &&
                prev.Buttons == snap.Buttons &&
                !AxesDiffer(prev.Axes, snap.Axes, axisEpsilon))
                continue;
            var axes = NormalizeAxes(snap.Axes);
            _previous[snap.GamepadId] = (snap.Buttons, axes);
            (events ??= []).Add(new GamepadInputEvent(window, snap.GamepadId, true, snap.Buttons, (float[])axes.Clone()));
        }
        // Dictionary.Remove does not invalidate the running key enumerator.
        foreach (var oldId in _previous.Keys)
        {
            if (Contains(snapshots, oldId)) continue;
            _previous.Remove(oldId);
            (events ??= []).Add(new GamepadInputEvent(window, oldId, false, GamepadButton.None, new float[6]));
        }
        return (IReadOnlyList<HostInputEvent>?)events ?? [];
    }

    public IReadOnlyList<HostInputEvent> Release(string window)
    {
        var events = new List<HostInputEvent>(_previous.Count);
        foreach (var oldId in _previous.Keys.ToArray())
        {
            _previous.Remove(oldId);
            events.Add(new GamepadInputEvent(window, oldId, false, GamepadButton.None, new float[6]));
        }
        return events;
    }

    internal static float[] NormalizeAxes(float[]? raw)
    {
        var axes = new float[6];
        if (raw is not null)
        {
            var len = Math.Min(6, raw.Length);
            Array.Copy(raw, axes, len);
        }
        return axes;
    }

    private static bool AxesDiffer(float[] normalized, float[]? raw, float eps)
    {
        for (var i = 0; i < 6; i++)
        {
            var v = raw is not null && i < raw.Length ? raw[i] : 0f;
            if (MathF.Abs(normalized[i] - v) > eps) return true;
        }
        return false;
    }

    private static bool Contains(IReadOnlyList<GamepadPollState> snapshots, int gamepadId)
    {
        for (var i = 0; i < snapshots.Count; i++)
        {
            if (snapshots[i].GamepadId == gamepadId) return true;
        }
        return false;
    }
}

/// <summary>Deterministic in-memory <see cref="IHostInput"/> queue for tests, replay, and headless hosts.</summary>
public sealed class HostInputQueue : IHostInput
{
    private readonly List<HostInputEvent> _queue = [];
    private readonly Dictionary<string, HostImeState?> _imeStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _pointerLocks = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, HostImeState?> ImeStates => _imeStates;
    public IReadOnlyDictionary<string, string> Cursors => _cursors;
    public IReadOnlyDictionary<string, bool> PointerLocks => _pointerLocks;

    public void Push(params HostInputEvent[] events) => _queue.AddRange(events);

    public IReadOnlyList<HostInputEvent> Drain()
    {
        if (_queue.Count == 0) return [];
        var result = _queue.ToArray();
        _queue.Clear();
        return result;
    }

    public void SetImeState(string window, HostImeState? state) => _imeStates[window] = state;
    public void SetCursor(string window, string cursor) => _cursors[window] = cursor;
    public void SetPointerLock(string window, bool locked) => _pointerLocks[window] = locked;
}
