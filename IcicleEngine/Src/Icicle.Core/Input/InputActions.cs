using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>Whether the player is at a window, and what changed about that in this Step.</summary>
/// <param name="Focused">Whether the keys of the player go to this window.</param>
/// <param name="Background">Whether the game is out of sight, as in a hidden browser tab or after the player left the app on a phone.</param>
/// <param name="LostFocus">True only in the Step in which the window lost focus: the moment to pause.</param>
/// <param name="RegainedFocus">True only in the Step in which the window got focus back.</param>
/// <param name="EnteredBackground">True only in the Step in which the game went out of sight.</param>
public readonly record struct WindowFocus(bool Focused, bool Background = false, bool LostFocus = false,
    bool RegainedFocus = false, bool EnteredBackground = false);

/// <summary>The input events of this Step in their order, and which of them the UI or another System has used.</summary>
public sealed class InputFrameStore(IHostInput? hostInput = null) : IResource<InputFrameStore>, IGoesBack
{
    static ResourceDefinition<InputFrameStore> IResource<InputFrameStore>.Definition => HostInputPlugin.InputFrame;

    private readonly List<HostInputEvent> _queued = [];
    private HostInputEvent[] _current = [];
    private readonly HashSet<int> _consumed = [];
    private readonly HashSet<int> _taken = [];
    private readonly HashSet<int> _typed = [];

    private readonly Dictionary<string, WindowFocus> _focus = new(StringComparer.Ordinal);
    // All of these are about what comes, not what was, like the events that wait.
    // Whether what comes from now on is lost, and whether what waits for the next Step is.
    private volatile bool _ignores;
    private bool _isLost;
    private bool _follows;
    // What was held on the gamepads before the game listened.
    private readonly Dictionary<int, GamepadSnapshot> _held = [];
    // What a redraw has heard that the next Step has to hear as well.
    private readonly List<HostInputEvent> _lasting = [];

    /// <summary>
    /// Whether the window has focus, and what changed about that in this Step; a window that never sent a
    /// <see cref="FocusInputEvent"/> counts as focused.
    /// </summary>
    public WindowFocus Focus(string window = "main") => _focus.GetValueOrDefault(window, new WindowFocus(true));
    /// <summary>What the player did since the last Step, in order; empty when nothing happened.</summary>
    public IReadOnlyList<HostInputEvent> Events => _current;
    /// <summary>Locks the pointer and reaches the cursor and the clipboard; null when the game runs without a window.</summary>
    public IHostInput? HostInput { get; } = hostInput;

    public int Queue(IEnumerable<HostInputEvent> events)
    {
        _queued.AddRange(events);
        return _queued.Count;
    }

    public void Consume(int index)
    {
        if (index >= 0 && index < _current.Length) _consumed.Add(index);
    }

    /// <summary>
    /// Whether the UI or another System has used the event at this index of <see cref="Events"/>, as with a click on a button:
    /// the game leaves such an event alone.
    /// </summary>
    public bool IsConsumed(int index) => _consumed.Contains(index);

    /// <summary>Consumes it for all of the game: its UI does not see it and a recording does not keep it.</summary>
    public void Take(int index)
    {
        Consume(index);
        _taken.Add(index);
    }

    public bool IsTaken(int index) => _taken.Contains(index);

    /// <summary>Whether anything has used an event of this Step.</summary>
    internal bool IsUsed => _consumed.Count > 0;

    /// <summary>
    /// Says that the key at this index was typed as text, so that no recording holds it. The UI does so for its text fields; a
    /// game that reads a name from the events itself has to.
    /// </summary>
    public void MarkTyped(int index)
    {
        if (index >= 0 && index < _current.Length) _typed.Add(index);
    }

    public bool IsTyped(int index) => _typed.Contains(index);

    object IGoesBack.Capture()
    {
        var copy = new InputFrameStore();
        copy.TakeOver(this);
        return copy;
    }

    void IGoesBack.GoBack(object image) => TakeOver((InputFrameStore)image);

    // Not the events that wait for the next Step: they are what comes, not what was.
    private void TakeOver(InputFrameStore other)
    {
        _current = other._current;
        foreach (var (to, from) in new[] { (_consumed, other._consumed), (_taken, other._taken), (_typed, other._typed) })
        {
            to.Clear();
            to.UnionWith(from);
        }
        _focus.Clear();
        foreach (var (window, focus) in other._focus) _focus[window] = focus;
    }

    /// <summary>Has all that the player does go lost until <see cref="Listen"/>, and what waits already as well. Only which window has the focus and which gamepads are there still counts.</summary>
    internal void Ignore() => _ignores = _isLost = true;

    /// <summary>Ends <see cref="Ignore"/> with the next Step: what came before it is lost too, and what is held on a gamepad counts once it was let go.</summary>
    internal void Listen() => _ignores = false;

    /// <summary>To call before the first Step of an App that takes the place of another: what is held on a gamepad by then counts once it was let go.</summary>
    internal void Follow() => _follows = true;

    private HostInputEvent Heard(HostInputEvent ev)
    {
        var masks = _isLost || _follows;
        if (ev is not GamepadInputEvent pad || (!masks && !_held.ContainsKey(pad.GamepadId))) return ev;
        if (!pad.Connected)
        {
            _held.Remove(pad.GamepadId);
            return ev;
        }
        var (buttons, axes) = (pad.Buttons, GamepadTracker.NormalizeAxes(pad.Axes));
        if (masks) _held[pad.GamepadId] = new GamepadSnapshot(pad.GamepadId, buttons, (float[])axes.Clone());
        InputStateStore.LeaveOutHeld(_held, pad.GamepadId, ref buttons, axes);
        return pad with { Buttons = buttons, Axes = axes };
    }

    /// <summary>How often <see cref="Events"/> were filled.</summary>
    internal uint Fills { get; private set; }

    /// <summary>Fills <see cref="Events"/> with what has come since the last Step.</summary>
    /// <param name="again">The events of a Step that is made again, in place of those: the UI had left them alone, and does not see them now.</param>
    public IReadOnlyList<HostInputEvent> Step(IReadOnlyList<HostInputEvent>? again = null)
    {
        Begin();
        var batch = new List<HostInputEvent>();
        if (again is not null)
        {
            batch.AddRange(again);
            _taken.UnionWith(Enumerable.Range(0, again.Count));
        }
        else
        {
            var came = HostInput?.Drain() ?? [];
            batch.AddRange(_lasting);
            _lasting.Clear();
            // A gamepad says only once that it is there.
            batch.AddRange((_isLost ? came.Where(static ev => ev is FocusInputEvent or GamepadInputEvent) : came).Select(Heard));
            (_isLost, _follows) = (_ignores, false);
            batch.AddRange(_queued);
            _queued.Clear();
        }
        foreach (var ev in batch)
        {
            if (ev is not FocusInputEvent change) continue;
            var before = Focus(change.Window);
            var focused = change.Focused && !change.Background;
            bool lost = before.Focused && !focused;
            if (lost && again is null) HostInput?.SetPointerLock(change.Window, false);
            _focus[change.Window] = new WindowFocus(focused, change.Background,
                before.LostFocus || lost, before.RegainedFocus || (!before.Focused && focused),
                before.EnteredBackground || (!before.Background && change.Background));
        }
        _current = batch.ToArray();
        return _current;
    }

    private void Begin()
    {
        Fills++;
        _consumed.Clear();
        _taken.Clear();
        _typed.Clear();
        foreach (var (window, state) in _focus)
            if (state.LostFocus || state.RegainedFocus || state.EnteredBackground)
                _focus[window] = new WindowFocus(state.Focused, state.Background);
    }

    /// <summary>
    /// Fills <see cref="Events"/> for what runs while the App only draws again. The game misses what comes meanwhile, but its next Step hears
    /// what was let go, who has the focus and which gamepads are there.
    /// </summary>
    internal void Redraw()
    {
        Begin();
        // What is lost waits for the next Step, which knows what to keep of it.
        _current = _isLost ? [] : [.. (HostInput?.Drain() ?? []).Select(Heard), .. _queued];
        if (!_isLost) _queued.Clear();
        foreach (var ev in _current)
        {
            if (ev is GamepadInputEvent pad) _lasting.RemoveAll(before => before is GamepadInputEvent { Connected: true } same && same.GamepadId == pad.GamepadId);
            if (ev is FocusInputEvent or GamepadInputEvent or KeyInputEvent { Phase: KeyPhase.Up }
                or PointerInputEvent { Phase: PointerPhase.Up or PointerPhase.Cancel } or TouchInputEvent { Phase: TouchPhase.End or TouchPhase.Cancel })
                _lasting.Add(ev);
        }
    }
}

/// <summary>Registers <c>icicle.InputFrame</c>, <c>icicle.input.consume_first</c>, <c>icicle.input.consume</c>, and <c>icicle.input.drain</c>.</summary>
public static class HostInputPlugin
{
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.First"/> that use input before the game does, the UI among them: a System that
    /// reads <see cref="InputFrameStore.IsConsumed"/> runs after it.
    /// </summary>
    public const string ConsumeSetId = "icicle.input.consume";
    public const string ConsumeFirstSetId = "icicle.input.consume_first";
    /// <summary>
    /// The System of <see cref="CoreSchedules.First"/> that fills <see cref="InputFrameStore.Events"/>: a System that reads them
    /// in First runs after it.
    /// </summary>
    public const string DrainSystemId = "icicle.input.drain";

    public static ResourceDefinition<InputFrameStore> InputFrame { get; } =
        ResourceDefinition.DefineObject<InputFrameStore>("icicle.InputFrame", state: false, local: true);

    public static SystemSetDefinition ConsumeSet { get; } = new(ConsumeSetId);

    /// <summary>What takes input before the game's own UI does.</summary>
    public static SystemSetDefinition ConsumeFirstSet { get; } = new(ConsumeFirstSetId, new Anchors(Before: [ConsumeSetId]));

    public static SystemDefinition DrainSystem { get; } = SystemDefinition.Define(
        DrainSystemId,
        on: CoreSchedules.First,
        after: [SceneCodec.SpawnSceneInstancesSystemId],
        edit: EditPolicy.Run,
        pinned: true,
        paramsMap: new() { ["frame"] = SystemParam.Res(InputFrame), ["step"] = SystemParam.Res(StepNumber.Resource) },
        run: ctx =>
        {
            var (frame, step) = (ctx.Resource<InputFrameStore>("frame"), ctx.Resource<StepNumber>("step"));
            if (step.IsRedraw) frame.Redraw();
            else frame.Step(step.Plan.Events);
        });

    /// <summary>Brings <see cref="InputFrameStore"/>, the raw input events; every game has it without asking.</summary>
    public static PluginDefinition Instance { get; } = new(
        "icicle.hostInput",
        register: [InputFrame, ConsumeSet, ConsumeFirstSet, DrainSystem],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(InputFrame, new InputFrameStore(ctx.Host.Input)));
}

public enum InputDevice { None, KeyboardMouse, Gamepad, Touch }

/// <summary>A control that drives an action.</summary>
/// <param name="Scale">What the control adds to the action when it is fully pressed: -1 for the opposite direction.</param>
public abstract record InputBinding(double Scale = 1.0);

/// <summary>Any finger on the screen drives the action.</summary>
/// <param name="Scale">What it adds to the action while a finger is down.</param>
public sealed record TouchBinding(double Scale = 1.0) : InputBinding(Scale);
/// <summary>A key drives the action.</summary>
/// <param name="Code">The place of the key, named after a US keyboard and the same on every layout: <c>KeyA</c>, <c>ArrowUp</c>,
/// <c>Space</c>.</param>
/// <param name="Scale">What the key adds to the action while it is down: -1 for the opposite direction.</param>
public sealed record KeyBinding(string Code, double Scale = 1.0) : InputBinding(Scale);
/// <summary>A mouse button drives the action.</summary>
/// <param name="Button">0 left, 1 middle, 2 right.</param>
/// <param name="Scale">What the button adds to the action while it is down.</param>
public sealed record MouseButtonBinding(int Button, double Scale = 1.0) : InputBinding(Scale);
/// <summary>A button of a gamepad drives the action.</summary>
/// <param name="Button">The button; with several of them, any one is enough.</param>
/// <param name="GamepadId">The gamepad; null for any.</param>
/// <param name="Scale">What the button adds to the action while it is down: -1 for the opposite direction.</param>
public sealed record GamepadButtonBinding(GamepadButton Button, int? GamepadId = null, double Scale = 1.0) : InputBinding(Scale);
/// <summary>A stick or trigger of a gamepad drives the action.</summary>
/// <param name="Axis">The stick direction or the trigger.</param>
/// <param name="GamepadId">The gamepad; null for the one that is pushed farthest.</param>
/// <param name="Deadzone">How far the stick moves before it counts, from 0 to 0.95; what is left still reaches the full value.</param>
/// <param name="Scale">What the stick is multiplied by.</param>
/// <param name="Invert">Turns the direction around.</param>
public sealed record GamepadAxisBinding(
    GamepadAxis Axis,
    int? GamepadId = null,
    double Deadzone = 0.15,
    double Scale = 1.0,
    bool Invert = false) : InputBinding(Scale);

/// <summary>Two actions that together are a direction, as for walking.</summary>
/// <param name="X">The action for left (-1) and right (1).</param>
/// <param name="Y">The action for the other direction.</param>
/// <param name="Normalize">Keeps the length at 1 at most, so that walking diagonally is not faster.</param>
public sealed record Axis2dBinding(string X, string Y, bool Normalize = true);

/// <summary>All bindings of a game as data, to save the controls that a player chose and to load them again.</summary>
/// <param name="Actions">The controls of each action by its name.</param>
/// <param name="Axes2d">The directions by their names.</param>
public sealed partial record ActionMapConfig(
    IReadOnlyDictionary<string, IReadOnlyList<InputBinding>>? Actions = null,
    IReadOnlyDictionary<string, Axis2dBinding>? Axes2d = null);

public sealed record GamepadSnapshot(int GamepadId, GamepadButton Buttons, float[] Axes);
public sealed record TouchPoint(int TouchId, double X, double Y);

/// <summary>The actions of the game by name, and the controls that drive each of them.</summary>
public sealed class InputActionsStore : IResource<InputActionsStore>
{
    static ResourceDefinition<InputActionsStore> IResource<InputActionsStore>.Definition => InputPlugin.InputActions;

    private readonly Dictionary<string, List<InputBinding>> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Axis2dBinding> _axes2d = new(StringComparer.Ordinal);

    public InputActionsStore(ActionMapConfig? config = null)
    {
        if (config is not null) Load(config);
    }

    /// <summary>Sets the controls of an action in place of those it had; their values add up, within -1 to 1.</summary>
    public void Bind(string action, IReadOnlyList<InputBinding> bindings) =>
        _actions[action] = [.. bindings];

    public void AddBinding(string action, InputBinding binding)
    {
        if (!_actions.TryGetValue(action, out var list))
        {
            list = [];
            _actions[action] = list;
        }
        list.Add(binding);
    }

    /// <summary>Replace one binding, or return the conflicting action without changing the map.</summary>
    public string? TryRebind(string action, int index, InputBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var existing = _actions[action];
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)existing.Count);
        foreach (var (other, candidates) in _actions)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (other == action && index == i) continue;
                if (Overlaps(binding, candidates[i])) return other;
            }
        }
        existing[index] = binding;
        return null;
    }

    private static bool Overlaps(InputBinding a, InputBinding b) => (a, b) switch
    {
        (TouchBinding, TouchBinding) => true,
        (KeyBinding x, KeyBinding y) => x.Code == y.Code,
        (MouseButtonBinding x, MouseButtonBinding y) => x.Button == y.Button,
        (GamepadButtonBinding x, GamepadButtonBinding y) => (x.Button & y.Button) != 0 &&
            (x.GamepadId is null || y.GamepadId is null || x.GamepadId == y.GamepadId),
        (GamepadAxisBinding x, GamepadAxisBinding y) => x.Axis == y.Axis &&
            (x.GamepadId is null || y.GamepadId is null || x.GamepadId == y.GamepadId),
        _ => false,
    };

    /// <summary>Removes the action and the 2D axis of this name.</summary>
    public void Clear(string name)
    {
        _actions.Remove(name);
        _axes2d.Remove(name);
    }

    /// <summary>Gives two actions one name, under which <see cref="InputStateStore.Axis2d"/> reads them as a direction.</summary>
    public void BindAxis2d(string name, Axis2dBinding binding) => _axes2d[name] = binding;

    public IReadOnlyList<InputBinding> BindingsOf(string action) =>
        _actions.TryGetValue(action, out var list) ? list : [];

    public Axis2dBinding? Axis2dOf(string name) =>
        _axes2d.TryGetValue(name, out var axis) ? axis : null;

    internal Dictionary<string, List<InputBinding>>.KeyCollection Names => _actions.Keys;

    internal IReadOnlyCollection<string> Axis2dNames => _axes2d.Keys;

    public ActionMapConfig Export()
    {
        var acts = new Dictionary<string, IReadOnlyList<InputBinding>>(StringComparer.Ordinal);
        foreach (var (k, v) in _actions) acts[k] = [.. v];
        var axes = new Dictionary<string, Axis2dBinding>(_axes2d, StringComparer.Ordinal);
        return new ActionMapConfig(acts, axes);
    }

    internal uint Generation { get; private set; }

    /// <summary>
    /// Replaces every action and direction by those of <paramref name="config"/>; a control that is held down counts again after
    /// it is let go and pressed.
    /// </summary>
    public void Load(ActionMapConfig config)
    {
        Generation++;
        _actions.Clear();
        _axes2d.Clear();
        if (config.Actions is not null)
        {
            foreach (var (k, v) in config.Actions) _actions[k] = [.. v];
        }
        if (config.Axes2d is not null)
        {
            foreach (var (k, v) in config.Axes2d) _axes2d[k] = v;
        }
    }
}

/// <summary>A change in the pressed state of an action across all of its bindings.</summary>
/// <param name="Action">The name of the action.</param>
/// <param name="Pressed">True when it was pressed, false when it was let go.</param>
public readonly record struct InputActionTransition(string Action, bool Pressed);

/// <summary>
/// Held controls reflect the latest input. Edges and deltas cover this Step, or inside
/// FixedUpdate all input since the preceding fixed update, shared by every reader.
/// </summary>
public sealed class InputStateStore : IResource<InputStateStore>, IGoesBack
{
    static ResourceDefinition<InputStateStore> IResource<InputStateStore>.Definition => InputPlugin.InputState;

    public const double DefaultDeadzone = 0.15;
    public const double MaxDeadzone = 0.95;

    private sealed class Changes
    {
        public readonly HashSet<string> KeysPressed = new(StringComparer.Ordinal);
        public readonly HashSet<string> KeysReleased = new(StringComparer.Ordinal);
        public readonly HashSet<int> MousePressed = [];
        public readonly HashSet<int> MouseReleased = [];
        public readonly List<InputActionTransition> Actions = [];
        public double MouseDx, MouseDy, WheelDx, WheelDy;

        public void Clear()
        {
            KeysPressed.Clear();
            KeysReleased.Clear();
            MousePressed.Clear();
            MouseReleased.Clear();
            Actions.Clear();
            MouseDx = MouseDy = WheelDx = WheelDy = 0;
        }

        public void CancelPresses()
        {
            KeysPressed.Clear();
            MousePressed.Clear();
            Actions.RemoveAll(static change => change.Pressed);
            MouseDx = MouseDy = WheelDx = WheelDy = 0;
        }

        public void Append(Changes frame)
        {
            KeysPressed.UnionWith(frame.KeysPressed);
            KeysReleased.UnionWith(frame.KeysReleased);
            MousePressed.UnionWith(frame.MousePressed);
            MouseReleased.UnionWith(frame.MouseReleased);
            Actions.AddRange(frame.Actions);
            MouseDx += frame.MouseDx;
            MouseDy += frame.MouseDy;
            WheelDx += frame.WheelDx;
            WheelDy += frame.WheelDy;
        }
    }

    private readonly Changes _frame = new();
    private readonly Changes _fixed = new();
    private bool _inFixedUpdate;
    private Changes Current => _inFixedUpdate ? _fixed : _frame;
    private readonly HashSet<string> _keysDown = new(StringComparer.Ordinal);
    private readonly HashSet<int> _mouseDown = [];
    private double _mouseX;
    private double _mouseY;
    private (double X, double Y) _lastPointer;
    private readonly Dictionary<int, GamepadSnapshot> _gamepads = [];
    private readonly Dictionary<int, TouchPoint> _touches = [];
    private readonly Dictionary<string, double> _actionValues = new(StringComparer.Ordinal);
    private InputActionsStore? _lastActions;
    private uint _generation;
    public InputDevice LastDevice { get; private set; }
    private readonly Dictionary<int, GamepadSnapshot> _maskedPads = [];

    object IGoesBack.Capture()
    {
        var copy = new InputStateStore();
        copy.TakeOver(this);
        return copy;
    }

    void IGoesBack.GoBack(object image) => TakeOver((InputStateStore)image);

    private void TakeOver(InputStateStore other)
    {
        static void Pads(Dictionary<int, GamepadSnapshot> to, Dictionary<int, GamepadSnapshot> from)
        {
            to.Clear();
            // The axes of a masked pad are written in place.
            foreach (var (id, pad) in from) to[id] = pad with { Axes = (float[])pad.Axes.Clone() };
        }

        _frame.Clear();
        _frame.Append(other._frame);
        _fixed.Clear();
        _fixed.Append(other._fixed);
        _keysDown.Clear();
        _keysDown.UnionWith(other._keysDown);
        _mouseDown.Clear();
        _mouseDown.UnionWith(other._mouseDown);
        (_mouseX, _mouseY, _lastPointer) = (other._mouseX, other._mouseY, other._lastPointer);
        Pads(_gamepads, other._gamepads);
        Pads(_maskedPads, other._maskedPads);
        _touches.Clear();
        foreach (var (id, touch) in other._touches) _touches[id] = touch;
        _actionValues.Clear();
        foreach (var (name, value) in other._actionValues) _actionValues[name] = value;
        (_lastActions, _generation, LastDevice) = (other._lastActions, other._generation, other.LastDevice);
    }

    internal void QueueFixedChanges(bool enabled)
    {
        if (enabled) _fixed.Append(_frame);
        else _fixed.Clear();
    }

    internal void BeginFixedUpdate() => _inFixedUpdate = true;

    /// <summary>Whether what was pressed and let go within this Step still counts as held, for a reader that takes down only what is held.</summary>
    internal bool TapsAreHeld { get; set; }

    internal void EndFixedUpdate()
    {
        _inFixedUpdate = false;
        _fixed.Clear();
    }

    public static double ApplyDeadzone(double raw, double deadzone)
    {
        var dz = Math.Clamp(deadzone, 0.0, MaxDeadzone);
        var abs = Math.Abs(raw);
        if (abs <= dz) return 0.0;
        return Math.Sign(raw) * ((abs - dz) / (1.0 - dz));
    }

    public void Step(InputFrameStore? frame, InputActionsStore actions) =>
        StepBatch(frame?.Events ?? [], frame, actions);

    public void Step(IHostInput? input, InputActionsStore actions) =>
        StepBatch(input?.Drain() ?? [], null, actions);

    /// <summary>Takes from the state of a gamepad what has been held since its mask was made, and from the mask what was let go.</summary>
    internal static void LeaveOutHeld(Dictionary<int, GamepadSnapshot> masks, int id, ref GamepadButton buttons, float[] axes)
    {
        if (!masks.TryGetValue(id, out var mask)) return;
        var held = buttons & mask.Buttons;
        buttons &= ~held;
        var neutral = true;
        for (var i = 0; i < axes.Length; i++)
        {
            if (Math.Abs(mask.Axes[i]) <= DefaultDeadzone) continue;
            if (Math.Abs(axes[i]) <= DefaultDeadzone) mask.Axes[i] = 0;
            else { axes[i] = 0; neutral = false; }
        }
        if (neutral && held == GamepadButton.None) masks.Remove(id);
        else if (held != mask.Buttons) masks[id] = mask with { Buttons = held };
    }

    private void MaskHeldGamepads()
    {
        foreach (var (id, pad) in _gamepads)
        {
            // Only mutate our own mask, never a snapshot retained by the game.
            var axes = (float[])pad.Axes.Clone();
            var buttons = pad.Buttons;
            if (_maskedPads.TryGetValue(id, out var mask))
            {
                buttons |= mask.Buttons;
                for (int i = 0; i < axes.Length; i++)
                    if (Math.Abs(mask.Axes[i]) > DefaultDeadzone) axes[i] = mask.Axes[i];
            }
            _maskedPads[id] = new GamepadSnapshot(id, buttons, axes);
        }
        _gamepads.Clear();
    }

    private void StepBatch(IReadOnlyList<HostInputEvent> events, InputFrameStore? frame, InputActionsStore actions)
    {
        _frame.Clear();
        if (_lastActions is not null && (_lastActions != actions || _generation != actions.Generation))
        {
            _fixed.Clear();
            _keysDown.Clear();
            _mouseDown.Clear();
            _touches.Clear();
            _actionValues.Clear();
            MaskHeldGamepads();
        }
        _lastActions = actions;
        _generation = actions.Generation;
        foreach (var (name, previous) in _actionValues)
        {
            if (actions.Names.Contains(name)) continue;
            if (Math.Abs(previous) > 0.5) _frame.Actions.Add(new(name, false));
            _actionValues.Remove(name);
        }
        EvaluateActions(actions);

        for (var i = 0; i < events.Count; i++)
            ApplyEvent(events[i], frame?.IsConsumed(i) ?? false, actions);
    }

    private void ApplyEvent(HostInputEvent ev, bool consumed, InputActionsStore actions)
    {
        switch (ev)
        {
            case KeyInputEvent ke:
                if (ke.Phase == KeyPhase.Down)
                {
                    if (consumed || ke.Repeat) return;
                    LastDevice = InputDevice.KeyboardMouse;
                    if (_keysDown.Add(ke.Code)) _frame.KeysPressed.Add(ke.Code);
                }
                else
                {
                    if (_keysDown.Remove(ke.Code)) _frame.KeysReleased.Add(ke.Code);
                }
                break;

            case PointerInputEvent pe:
                // A consumed move still sets the origin of the next absolute-position delta.
                var previous = _lastPointer;
                _lastPointer = (pe.X, pe.Y);
                if (consumed)
                {
                    if (pe.Phase == PointerPhase.Up && pe.Button >= 0)
                    {
                        if (_mouseDown.Remove(pe.Button)) _frame.MouseReleased.Add(pe.Button);
                    }
                    else if (pe.Phase == PointerPhase.Cancel)
                    {
                        foreach (var b in _mouseDown) _frame.MouseReleased.Add(b);
                        _mouseDown.Clear();
                    }
                    break;
                }
                if (pe.Phase == PointerPhase.Down) LastDevice = InputDevice.KeyboardMouse;
                if (pe.Dx.HasValue || pe.Dy.HasValue)
                {
                    _frame.MouseDx += pe.Dx ?? 0.0;
                    _frame.MouseDy += pe.Dy ?? 0.0;
                }
                else
                {
                    _frame.MouseDx += pe.X - previous.X;
                    _frame.MouseDy += pe.Y - previous.Y;
                }
                _mouseX = pe.X;
                _mouseY = pe.Y;
                if (pe.Phase == PointerPhase.Down && pe.Button >= 0)
                {
                    if (_mouseDown.Add(pe.Button)) _frame.MousePressed.Add(pe.Button);
                }
                else if (pe.Phase == PointerPhase.Up && pe.Button >= 0)
                {
                    if (_mouseDown.Remove(pe.Button)) _frame.MouseReleased.Add(pe.Button);
                }
                else if (pe.Phase == PointerPhase.Cancel)
                {
                    foreach (var b in _mouseDown) _frame.MouseReleased.Add(b);
                    _mouseDown.Clear();
                }
                break;

            case WheelInputEvent we:
                if (consumed) break;
                LastDevice = InputDevice.KeyboardMouse;
                _frame.WheelDx += we.Dx;
                _frame.WheelDy += we.Dy;
                break;

            case GamepadInputEvent ge:
                if (ge.Connected)
                {
                    var buttons = ge.Buttons;
                    var axes = GamepadTracker.NormalizeAxes(ge.Axes);
                    if (consumed) _maskedPads[ge.GamepadId] = new GamepadSnapshot(ge.GamepadId, buttons, (float[])axes.Clone());
                    LeaveOutHeld(_maskedPads, ge.GamepadId, ref buttons, axes);
                    if (consumed) Array.Clear(axes);
                    else if (buttons != GamepadButton.None || Array.Exists(axes, static a => Math.Abs(a) > DefaultDeadzone))
                        LastDevice = InputDevice.Gamepad;
                    _gamepads[ge.GamepadId] = new GamepadSnapshot(ge.GamepadId, buttons, axes);
                }
                else
                {
                    _gamepads.Remove(ge.GamepadId);
                    _maskedPads.Remove(ge.GamepadId);
                }
                break;

            case TouchInputEvent te:
                if (te.Phase is TouchPhase.Start or TouchPhase.Move)
                {
                    if (consumed || (te.Phase == TouchPhase.Move && !_touches.ContainsKey(te.TouchId))) return;
                    LastDevice = InputDevice.Touch;
                    _touches[te.TouchId] = new TouchPoint(te.TouchId, te.X, te.Y);
                }
                else
                {
                    _touches.Remove(te.TouchId);
                }
                break;

            case FocusInputEvent fe when !fe.Focused:
                _frame.CancelPresses();
                _fixed.CancelPresses();
                MaskHeldGamepads();
                foreach (var k in _keysDown) _frame.KeysReleased.Add(k);
                _keysDown.Clear();
                foreach (var b in _mouseDown) _frame.MouseReleased.Add(b);
                _mouseDown.Clear();
                _touches.Clear();
                break;
        }
        if (ev is KeyInputEvent or PointerInputEvent { Phase: not PointerPhase.Move } or GamepadInputEvent or FocusInputEvent
            or TouchInputEvent { Phase: not TouchPhase.Move })
            EvaluateActions(actions);
    }

    private void EvaluateActions(InputActionsStore actions)
    {
        foreach (var name in actions.Names)
        {
            var sum = 0.0;
            var bindings = actions.BindingsOf(name);
            for (var i = 0; i < bindings.Count; i++) sum += EvalBinding(bindings[i]);
            var wasPressed = IsPressed(name);
            _actionValues[name] = Math.Clamp(sum, -1.0, 1.0);
            var pressed = IsPressed(name);
            if (pressed != wasPressed) _frame.Actions.Add(new(name, pressed));
        }
    }

    private double EvalBinding(InputBinding binding) => binding switch
    {
        TouchBinding tb => _touches.Count > 0 ? tb.Scale : 0.0,
        KeyBinding kb => _keysDown.Contains(kb.Code) ? kb.Scale : 0.0,
        MouseButtonBinding mb => _mouseDown.Contains(mb.Button) ? mb.Scale : 0.0,
        GamepadButtonBinding gb => EvalGamepadButton(gb),
        GamepadAxisBinding ga => EvalGamepadAxis(ga),
        _ => 0.0,
    };

    private double EvalGamepadButton(GamepadButtonBinding gb)
    {
        if (gb.GamepadId is int id)
        {
            return _gamepads.TryGetValue(id, out var gp) && (gp.Buttons & gb.Button) != 0 ? gb.Scale : 0.0;
        }
        foreach (var gp in _gamepads.Values)
        {
            if ((gp.Buttons & gb.Button) != 0) return gb.Scale;
        }
        return 0.0;
    }

    private double EvalGamepadAxis(GamepadAxisBinding ga)
    {
        var sign = ga.Invert ? -1.0 : 1.0;
        var axisIdx = (int)ga.Axis;
        double ReadGp(GamepadSnapshot gp)
        {
            var raw = (uint)axisIdx < (uint)gp.Axes.Length ? gp.Axes[axisIdx] : 0f;
            return ApplyDeadzone(raw, ga.Deadzone) * ga.Scale * sign;
        }
        if (ga.GamepadId is int id)
        {
            return _gamepads.TryGetValue(id, out var gp) ? ReadGp(gp) : 0.0;
        }
        var best = 0.0;
        foreach (var gp in _gamepads.Values)
        {
            var v = ReadGp(gp);
            if (Math.Abs(v) > Math.Abs(best)) best = v;
        }
        return best;
    }

    /// <summary>Whether the key is held; <paramref name="code"/> is its place on a US keyboard, as <c>KeyW</c> or <c>Escape</c>.</summary>
    public bool IsKeyDown(string code) => _keysDown.Contains(code) || (TapsAreHeld && Current.KeysPressed.Contains(code));
    /// <summary>
    /// Whether the key went down in this Step, or in FixedUpdate since the previous fixed update; <paramref name="code"/> as in
    /// <see cref="IsKeyDown"/>.
    /// </summary>
    public bool IsKeyJustPressed(string code) => Current.KeysPressed.Contains(code);
    public bool IsKeyJustReleased(string code) => Current.KeysReleased.Contains(code);
    /// <summary>Whether the mouse button is held: 0 left, 1 middle, 2 right.</summary>
    public bool IsMouseDown(int button) => _mouseDown.Contains(button) || (TapsAreHeld && Current.MousePressed.Contains(button));
    /// <summary>
    /// Whether the mouse button went down in this Step, or in FixedUpdate since the previous fixed update: 0 left, 1 middle, 2
    /// right.
    /// </summary>
    public bool IsMouseJustPressed(int button) => Current.MousePressed.Contains(button);
    public bool IsMouseJustReleased(int button) => Current.MouseReleased.Contains(button);
    public (double X, double Y) MousePosition => (_mouseX, _mouseY);
    /// <summary>
    /// Pixels the mouse moved to the right and down in this Step, or in FixedUpdate since the previous fixed update; it goes on
    /// at the edge of the screen while the pointer is locked.
    /// </summary>
    public (double Dx, double Dy) MouseDelta => (Current.MouseDx, Current.MouseDy);
    public (double Dx, double Dy) WheelDelta => (Current.WheelDx, Current.WheelDy);
    public GamepadSnapshot? Gamepad(int gamepadId = 0) => _gamepads.TryGetValue(gamepadId, out var gp) ? gp : null;
    public IReadOnlyList<GamepadSnapshot> ConnectedGamepads() => _gamepads.Values.OrderBy(g => g.GamepadId).ToArray();
    public IReadOnlyList<TouchPoint> Touches() => _touches.Values.OrderBy(t => t.TouchId).ToArray();
    public IReadOnlyList<string> PressedKeys() => _keysDown.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    public IReadOnlyList<int> PressedMouseButtons() => _mouseDown.OrderBy(b => b).ToArray();
    /// <summary>How far the action is pressed, from -1 to 1: the sum of its controls, and 0 for an action that nothing is bound to.</summary>
    public double ActionValue(string action) => _actionValues.GetValueOrDefault(action, 0.0);
    /// <summary>Whether the action is held: its value is beyond 0.5 in either direction.</summary>
    public bool IsPressed(string action) => Math.Abs(ActionValue(action)) > 0.5 || (TapsAreHeld && JustPressed(action));
    /// <summary>
    /// Whether the action was pressed in this Step, or in FixedUpdate since the previous fixed update, so that no press is missed
    /// there.
    /// </summary>
    public bool JustPressed(string action) => Current.Actions.Contains(new(action, true));
    public bool JustReleased(string action) => Current.Actions.Contains(new(action, false));

    /// <summary>Ordered changes, including repeated taps. Valid only within the current update.</summary>
    public ReadOnlySpan<InputActionTransition> ActionTransitions => CollectionsMarshal.AsSpan(Current.Actions);

    /// <summary>
    /// The direction that <see cref="InputActionsStore.BindAxis2d"/> named, each side from -1 to 1; (0, 0) for a name that is not
    /// bound.
    /// </summary>
    public (double X, double Y) Axis2d(string name)
    {
        var def = _lastActions?.Axis2dOf(name);
        if (def is null) return (0.0, 0.0);
        var x = _actionValues.GetValueOrDefault(def.X, 0.0);
        var y = _actionValues.GetValueOrDefault(def.Y, 0.0);
        if (def.Normalize)
        {
            var len = double.Hypot(x, y);
            if (len > 1.0) return (x / len, y / len);
        }
        return (x, y);
    }
}

/// <summary>Registers <c>icicle.InputActions</c>, <c>icicle.InputState</c>, and per-Step <c>icicle.input.step</c>.</summary>
public static class InputPlugin
{
    /// <summary>
    /// The System of <see cref="CoreSchedules.First"/> that updates <see cref="InputStateStore"/>: a System of First that reads
    /// the input runs after it.
    /// </summary>
    public const string StepSystemId = "icicle.input.step";

    public static ResourceDefinition<InputActionsStore> InputActions { get; } =
        ResourceDefinition.DefineObject<InputActionsStore>("icicle.InputActions", state: false);

    public static ResourceDefinition<InputStateStore> InputState { get; } =
        ResourceDefinition.DefineObject<InputStateStore>("icicle.InputState", state: false, local: true);

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeFirstSetId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["frame"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["state"] = SystemParam.Res(InputState),
            ["actions"] = SystemParam.Res(InputActions),
        },
        run: ctx => ctx.Resource<InputStateStore>("state").Step(
            ctx.Resource<InputFrameStore>("frame"),
            ctx.Resource<InputActionsStore>("actions")));

    /// <summary>Brings <see cref="InputActionsStore"/> and <see cref="InputStateStore"/>; every game has it without asking.</summary>
    public static PluginDefinition Instance { get; } = new(
        "icicle.input",
        requires: [HostInputPlugin.Instance],
        register: [InputActions, InputState, StepSystem],
        startSync: (ctx, _) =>
        {
            ctx.World.InsertObjectResource(InputActions, new InputActionsStore());
            ctx.World.InsertObjectResource(InputState, new InputStateStore());
        });
}
