using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>Current window activity and transitions observed during this Step.</summary>
public readonly record struct WindowFocus(bool Focused, bool Background = false, bool LostFocus = false,
    bool RegainedFocus = false, bool EnteredBackground = false);

/// <summary>Per-Step shared Host Input intake with priority consumption marks.</summary>
public sealed class InputFrameStore(IHostInput? hostInput = null) : IResource<InputFrameStore>
{
    static ResourceDefinition<InputFrameStore> IResource<InputFrameStore>.Definition => HostInputPlugin.InputFrame;

    private readonly List<HostInputEvent> _queued = [];
    private HostInputEvent[] _current = [];
    private readonly HashSet<int> _consumed = [];
    private readonly HashSet<int> _taken = [];

    private readonly Dictionary<string, WindowFocus> _focus = new(StringComparer.Ordinal);

    public WindowFocus Focus(string window = "main") => _focus.GetValueOrDefault(window, new WindowFocus(true));
    public IReadOnlyList<HostInputEvent> Events => _current;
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

    public bool IsConsumed(int index) => _consumed.Contains(index);

    /// <summary>Consumes it for all of the game: its UI does not see it and a recording does not keep it.</summary>
    public void Take(int index)
    {
        Consume(index);
        _taken.Add(index);
    }

    public bool IsTaken(int index) => _taken.Contains(index);

    public IReadOnlyList<HostInputEvent> Step(IHostInput? sourceOverride = null)
    {
        _consumed.Clear();
        _taken.Clear();
        var source = sourceOverride ?? HostInput;
        var batch = new List<HostInputEvent>();
        if (source is not null) batch.AddRange(source.Drain());
        if (_queued.Count > 0)
        {
            batch.AddRange(_queued);
            _queued.Clear();
        }
        foreach (var (window, state) in _focus)
            if (state.LostFocus || state.RegainedFocus || state.EnteredBackground)
                _focus[window] = new WindowFocus(state.Focused, state.Background);
        foreach (var ev in batch)
        {
            if (ev is not FocusInputEvent change) continue;
            var before = Focus(change.Window);
            var focused = change.Focused && !change.Background;
            bool lost = before.Focused && !focused;
            if (lost) source?.SetPointerLock(change.Window, false);
            _focus[change.Window] = new WindowFocus(focused, change.Background,
                before.LostFocus || lost, before.RegainedFocus || (!before.Focused && focused),
                before.EnteredBackground || (!before.Background && change.Background));
        }
        _current = batch.ToArray();
        return _current;
    }
}

/// <summary>Registers <c>icicle.InputFrame</c>, <c>icicle.input.consume_first</c>, <c>icicle.input.consume</c>, and <c>icicle.input.drain</c>.</summary>
public static class HostInputPlugin
{
    public const string ConsumeSetId = "icicle.input.consume";
    public const string ConsumeFirstSetId = "icicle.input.consume_first";
    public const string DrainSystemId = "icicle.input.drain";

    public static ResourceDefinition<InputFrameStore> InputFrame { get; } =
        ResourceDefinition.DefineObject<InputFrameStore>("icicle.InputFrame", state: false);

    public static SystemSetDefinition ConsumeSet { get; } = new(ConsumeSetId);

    /// <summary>What takes input before the game's own UI does.</summary>
    public static SystemSetDefinition ConsumeFirstSet { get; } = new(ConsumeFirstSetId, new Anchors(Before: [ConsumeSetId]));

    public static SystemDefinition DrainSystem { get; } = SystemDefinition.Define(
        DrainSystemId,
        on: CoreSchedules.First,
        after: [SceneCodec.SpawnSceneInstancesSystemId],
        edit: EditPolicy.Run,
        pinned: true,
        paramsMap: new() { ["frame"] = SystemParam.Res(InputFrame) },
        run: ctx => ctx.Resource<InputFrameStore>("frame").Step());

    public static PluginDefinition Instance { get; } = new(
        "icicle.hostInput",
        register: [InputFrame, ConsumeSet, ConsumeFirstSet, DrainSystem],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(InputFrame, new InputFrameStore(ctx.Host.Input)));
}

public enum InputDevice { None, KeyboardMouse, Gamepad, Touch }

public abstract record InputBinding(double Scale = 1.0);

public sealed record TouchBinding(double Scale = 1.0) : InputBinding(Scale);
public sealed record KeyBinding(string Code, double Scale = 1.0) : InputBinding(Scale);
public sealed record MouseButtonBinding(int Button, double Scale = 1.0) : InputBinding(Scale);
public sealed record GamepadButtonBinding(GamepadButton Button, int? GamepadId = null, double Scale = 1.0) : InputBinding(Scale);
public sealed record GamepadAxisBinding(
    GamepadAxis Axis,
    int? GamepadId = null,
    double Deadzone = 0.15,
    double Scale = 1.0,
    bool Invert = false) : InputBinding(Scale);

public sealed record Axis2dBinding(string X, string Y, bool Normalize = true);

public sealed partial record ActionMapConfig(
    IReadOnlyDictionary<string, IReadOnlyList<InputBinding>>? Actions = null,
    IReadOnlyDictionary<string, Axis2dBinding>? Axes2d = null);

public sealed record GamepadSnapshot(int GamepadId, GamepadButton Buttons, float[] Axes);
public sealed record TouchPoint(int TouchId, double X, double Y);

/// <summary>Runtime action and 2D axis binding registry.</summary>
public sealed class InputActionsStore : IResource<InputActionsStore>
{
    static ResourceDefinition<InputActionsStore> IResource<InputActionsStore>.Definition => InputPlugin.InputActions;

    private readonly Dictionary<string, List<InputBinding>> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Axis2dBinding> _axes2d = new(StringComparer.Ordinal);

    public InputActionsStore(ActionMapConfig? config = null)
    {
        if (config is not null) Load(config);
    }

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

    public void BindAxis2d(string name, Axis2dBinding binding) => _axes2d[name] = binding;

    public IReadOnlyList<InputBinding> BindingsOf(string action) =>
        _actions.TryGetValue(action, out var list) ? list : [];

    public Axis2dBinding? Axis2dOf(string name) =>
        _axes2d.TryGetValue(name, out var axis) ? axis : null;

    public IReadOnlyList<string> ActionNames() => [.. _actions.Keys];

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
public readonly record struct InputActionTransition(string Action, bool Pressed);

/// <summary>
/// Held controls reflect the latest input. Edges and deltas cover this Step, or inside
/// FixedUpdate all input since the preceding fixed update, shared by every reader.
/// </summary>
public sealed class InputStateStore : IResource<InputStateStore>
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
    private readonly List<HostInputEvent> _queued = [];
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

    internal void QueueFixedChanges(bool enabled)
    {
        if (enabled) _fixed.Append(_frame);
        else _fixed.Clear();
    }

    internal void BeginFixedUpdate() => _inFixedUpdate = true;

    internal void EndFixedUpdate()
    {
        _inFixedUpdate = false;
        _fixed.Clear();
    }

    public void PushEvents(IEnumerable<HostInputEvent> events) => _queued.AddRange(events);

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
        foreach (var ev in _queued)
            ApplyEvent(ev, false, actions);
        _queued.Clear();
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
                    if (_maskedPads.TryGetValue(ge.GamepadId, out var mask))
                    {
                        var held = buttons & mask.Buttons;
                        buttons &= ~held;
                        var neutral = true;
                        for (var i = 0; i < axes.Length; i++)
                        {
                            if (Math.Abs(mask.Axes[i]) <= DefaultDeadzone) continue;
                            if (Math.Abs(axes[i]) <= DefaultDeadzone) mask.Axes[i] = 0;
                            else { axes[i] = 0; neutral = false; }
                        }
                        if (neutral && held == GamepadButton.None) _maskedPads.Remove(ge.GamepadId);
                        else if (held != mask.Buttons) _maskedPads[ge.GamepadId] = mask with { Buttons = held };
                    }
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

    public bool IsKeyDown(string code) => _keysDown.Contains(code);
    public bool IsKeyJustPressed(string code) => Current.KeysPressed.Contains(code);
    public bool IsKeyJustReleased(string code) => Current.KeysReleased.Contains(code);
    public bool IsMouseDown(int button) => _mouseDown.Contains(button);
    public bool IsMouseJustPressed(int button) => Current.MousePressed.Contains(button);
    public bool IsMouseJustReleased(int button) => Current.MouseReleased.Contains(button);
    public (double X, double Y) MousePosition => (_mouseX, _mouseY);
    public (double Dx, double Dy) MouseDelta => (Current.MouseDx, Current.MouseDy);
    public (double Dx, double Dy) WheelDelta => (Current.WheelDx, Current.WheelDy);
    public GamepadSnapshot? Gamepad(int gamepadId = 0) => _gamepads.TryGetValue(gamepadId, out var gp) ? gp : null;
    public IReadOnlyList<GamepadSnapshot> ConnectedGamepads() => _gamepads.Values.OrderBy(g => g.GamepadId).ToArray();
    public IReadOnlyList<TouchPoint> Touches() => _touches.Values.OrderBy(t => t.TouchId).ToArray();
    public IReadOnlyList<string> PressedKeys() => _keysDown.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    public IReadOnlyList<int> PressedMouseButtons() => _mouseDown.OrderBy(b => b).ToArray();
    public double ActionValue(string action) => _actionValues.GetValueOrDefault(action, 0.0);
    public bool IsPressed(string action) => Math.Abs(ActionValue(action)) > 0.5;
    public bool JustPressed(string action) => Current.Actions.Contains(new(action, true));
    public bool JustReleased(string action) => Current.Actions.Contains(new(action, false));

    /// <summary>Ordered changes, including repeated taps. Valid only within the current update.</summary>
    public ReadOnlySpan<InputActionTransition> ActionTransitions => CollectionsMarshal.AsSpan(Current.Actions);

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
    public const string StepSystemId = "icicle.input.step";

    public static ResourceDefinition<InputActionsStore> InputActions { get; } =
        ResourceDefinition.DefineObject<InputActionsStore>("icicle.InputActions", state: false);

    public static ResourceDefinition<InputStateStore> InputState { get; } =
        ResourceDefinition.DefineObject<InputStateStore>("icicle.InputState", state: false);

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
