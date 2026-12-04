namespace Icicle.Core;

/// <summary>Per-Step shared Host Input intake with priority consumption marks.</summary>
public sealed class InputFrameStore(IHostInput? hostInput = null)
{
    private readonly List<HostInputEvent> _queued = [];
    private HostInputEvent[] _current = [];
    private readonly HashSet<int> _consumed = [];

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

    public IReadOnlyList<HostInputEvent> Step(IHostInput? sourceOverride = null)
    {
        _consumed.Clear();
        var source = sourceOverride ?? HostInput;
        var batch = new List<HostInputEvent>();
        if (source is not null) batch.AddRange(source.Drain());
        if (_queued.Count > 0)
        {
            batch.AddRange(_queued);
            _queued.Clear();
        }
        _current = batch.ToArray();
        return _current;
    }
}

/// <summary>Registers <c>icicle.InputFrame</c>, <c>icicle.input.consume</c>, and <c>icicle.input.drain</c>.</summary>
public static class HostInputPlugin
{
    public const string ConsumeSetId = "icicle.input.consume";
    public const string DrainSystemId = "icicle.input.drain";

    public static ResourceDefinition InputFrame { get; } =
        ResourceDefinition.DefineObject<InputFrameStore>("icicle.InputFrame", state: false);

    public static SystemSetDefinition ConsumeSet { get; } = new(ConsumeSetId);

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
        register: [InputFrame, ConsumeSet, DrainSystem],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(InputFrame, new InputFrameStore(ctx.Host.Input)));
}

public abstract record InputBinding(double Scale = 1.0);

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

public sealed record ActionMapConfig(
    IReadOnlyDictionary<string, IReadOnlyList<InputBinding>>? Actions = null,
    IReadOnlyDictionary<string, Axis2dBinding>? Axes2d = null);

public sealed record GamepadSnapshot(int GamepadId, GamepadButton Buttons, float[] Axes);
public sealed record TouchPoint(int TouchId, double X, double Y);

/// <summary>Runtime action and 2D axis binding registry.</summary>
public sealed class InputActionsStore
{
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

    public void Clear(string action) => _actions.Remove(action);

    public void BindAxis2d(string name, Axis2dBinding binding) => _axes2d[name] = binding;

    public IReadOnlyList<InputBinding> BindingsOf(string action) =>
        _actions.TryGetValue(action, out var list) ? list : [];

    public Axis2dBinding? Axis2dOf(string name) =>
        _axes2d.TryGetValue(name, out var axis) ? axis : null;

    public IReadOnlyList<string> ActionNames() => [.. _actions.Keys];

    public ActionMapConfig Export()
    {
        var acts = new Dictionary<string, IReadOnlyList<InputBinding>>(StringComparer.Ordinal);
        foreach (var (k, v) in _actions) acts[k] = [.. v];
        var axes = new Dictionary<string, Axis2dBinding>(_axes2d, StringComparer.Ordinal);
        return new ActionMapConfig(acts, axes);
    }

    public void Load(ActionMapConfig config)
    {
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

/// <summary>Per-Step evaluated raw device and semantic action input state.</summary>
public sealed class InputStateStore
{
    public const double DefaultDeadzone = 0.15;
    public const double MaxDeadzone = 0.95;

    private readonly List<HostInputEvent> _queued = [];
    private readonly HashSet<string> _keysDown = new(StringComparer.Ordinal);
    private HashSet<string> _keysJustPressed = new(StringComparer.Ordinal);
    private HashSet<string> _keysJustReleased = new(StringComparer.Ordinal);
    private readonly HashSet<int> _mouseDown = [];
    private HashSet<int> _mouseJustPressed = [];
    private HashSet<int> _mouseJustReleased = [];
    private double _mouseX;
    private double _mouseY;
    private double _mouseDx;
    private double _mouseDy;
    private double _wheelDx;
    private double _wheelDy;
    private readonly Dictionary<int, GamepadSnapshot> _gamepads = [];
    private readonly Dictionary<int, TouchPoint> _touches = [];
    private readonly Dictionary<string, double> _actionValues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _prevPressed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _currPressed = new(StringComparer.Ordinal);
    private InputActionsStore? _lastActions;

    public void PushEvents(IEnumerable<HostInputEvent> events) => _queued.AddRange(events);

    public static double ApplyDeadzone(double raw, double deadzone)
    {
        var dz = Math.Clamp(deadzone, 0.0, MaxDeadzone);
        var abs = Math.Abs(raw);
        if (abs <= dz) return 0.0;
        return Math.Sign(raw) * ((abs - dz) / (1.0 - dz));
    }

    public void Step(InputFrameStore? frame, InputActionsStore actions)
    {
        var batch = new List<(HostInputEvent Event, bool Consumed)>();
        if (frame is not null)
        {
            var events = frame.Events;
            for (var i = 0; i < events.Count; i++) batch.Add((events[i], frame.IsConsumed(i)));
        }
        StepBatch(batch, actions);
    }

    public void Step(IHostInput? input, InputActionsStore actions)
    {
        var batch = new List<(HostInputEvent Event, bool Consumed)>();
        if (input is not null)
        {
            foreach (var ev in input.Drain()) batch.Add((ev, false));
        }
        StepBatch(batch, actions);
    }

    private void StepBatch(List<(HostInputEvent Event, bool Consumed)> batch, InputActionsStore actions)
    {
        _lastActions = actions;
        _keysJustPressed = new HashSet<string>(StringComparer.Ordinal);
        _keysJustReleased = new HashSet<string>(StringComparer.Ordinal);
        _mouseJustPressed = [];
        _mouseJustReleased = [];
        _mouseDx = 0;
        _mouseDy = 0;
        _wheelDx = 0;
        _wheelDy = 0;

        if (_queued.Count > 0)
        {
            foreach (var ev in _queued) batch.Add((ev, false));
            _queued.Clear();
        }

        foreach (var (ev, consumed) in batch)
        {
            switch (ev)
            {
                case KeyInputEvent ke:
                    if (ke.Phase == KeyPhase.Down)
                    {
                        if (consumed) break;
                        if (_keysDown.Add(ke.Code)) _keysJustPressed.Add(ke.Code);
                    }
                    else
                    {
                        if (_keysDown.Remove(ke.Code)) _keysJustReleased.Add(ke.Code);
                    }
                    break;

                case PointerInputEvent pe:
                    if (consumed)
                    {
                        if (pe.Phase == PointerPhase.Up && pe.Button >= 0)
                        {
                            if (_mouseDown.Remove(pe.Button)) _mouseJustReleased.Add(pe.Button);
                        }
                        else if (pe.Phase == PointerPhase.Cancel)
                        {
                            foreach (var b in _mouseDown) _mouseJustReleased.Add(b);
                            _mouseDown.Clear();
                        }
                        break;
                    }
                    if (pe.Dx.HasValue || pe.Dy.HasValue)
                    {
                        _mouseDx += pe.Dx ?? 0.0;
                        _mouseDy += pe.Dy ?? 0.0;
                    }
                    else
                    {
                        _mouseDx += pe.X - _mouseX;
                        _mouseDy += pe.Y - _mouseY;
                    }
                    _mouseX = pe.X;
                    _mouseY = pe.Y;
                    if (pe.Phase == PointerPhase.Down && pe.Button >= 0)
                    {
                        if (_mouseDown.Add(pe.Button)) _mouseJustPressed.Add(pe.Button);
                    }
                    else if (pe.Phase == PointerPhase.Up && pe.Button >= 0)
                    {
                        if (_mouseDown.Remove(pe.Button)) _mouseJustReleased.Add(pe.Button);
                    }
                    else if (pe.Phase == PointerPhase.Cancel)
                    {
                        foreach (var b in _mouseDown) _mouseJustReleased.Add(b);
                        _mouseDown.Clear();
                    }
                    break;

                case WheelInputEvent we:
                    if (consumed) break;
                    _wheelDx += we.Dx;
                    _wheelDy += we.Dy;
                    break;

                case GamepadInputEvent ge:
                    if (ge.Connected)
                    {
                        _gamepads[ge.GamepadId] = new GamepadSnapshot(ge.GamepadId, ge.Buttons, GamepadTracker.NormalizeAxes(ge.Axes));
                    }
                    else
                    {
                        _gamepads.Remove(ge.GamepadId);
                    }
                    break;

                case TouchInputEvent te:
                    if (te.Phase is TouchPhase.Start or TouchPhase.Move)
                    {
                        if (consumed) break;
                        _touches[te.TouchId] = new TouchPoint(te.TouchId, te.X, te.Y);
                    }
                    else
                    {
                        _touches.Remove(te.TouchId);
                    }
                    break;

                case FocusInputEvent fe when !fe.Focused:
                    foreach (var k in _keysDown) _keysJustReleased.Add(k);
                    _keysDown.Clear();
                    foreach (var b in _mouseDown) _mouseJustReleased.Add(b);
                    _mouseDown.Clear();
                    _touches.Clear();
                    break;
            }
        }

        _prevPressed.Clear();
        foreach (var a in _currPressed) _prevPressed.Add(a);
        _currPressed.Clear();
        _actionValues.Clear();

        foreach (var name in actions.ActionNames())
        {
            var sum = 0.0;
            foreach (var b in actions.BindingsOf(name)) sum += EvalBinding(b);
            var clamped = Math.Clamp(sum, -1.0, 1.0);
            _actionValues[name] = clamped;
            if (Math.Abs(clamped) > 0.5) _currPressed.Add(name);
        }
    }

    private double EvalBinding(InputBinding binding) => binding switch
    {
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
    public bool IsKeyJustPressed(string code) => _keysJustPressed.Contains(code);
    public bool IsKeyJustReleased(string code) => _keysJustReleased.Contains(code);
    public bool IsMouseDown(int button) => _mouseDown.Contains(button);
    public bool IsMouseJustPressed(int button) => _mouseJustPressed.Contains(button);
    public bool IsMouseJustReleased(int button) => _mouseJustReleased.Contains(button);
    public (double X, double Y) MousePosition => (_mouseX, _mouseY);
    public (double Dx, double Dy) MouseDelta => (_mouseDx, _mouseDy);
    public (double Dx, double Dy) WheelDelta => (_wheelDx, _wheelDy);
    public GamepadSnapshot? Gamepad(int gamepadId = 0) => _gamepads.TryGetValue(gamepadId, out var gp) ? gp : null;
    public IReadOnlyList<GamepadSnapshot> ConnectedGamepads() => _gamepads.Values.OrderBy(g => g.GamepadId).ToArray();
    public IReadOnlyList<TouchPoint> Touches() => _touches.Values.OrderBy(t => t.TouchId).ToArray();
    public IReadOnlyList<string> PressedKeys() => _keysDown.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    public IReadOnlyList<int> PressedMouseButtons() => _mouseDown.OrderBy(b => b).ToArray();
    public double ActionValue(string action) => _actionValues.GetValueOrDefault(action, 0.0);
    public bool IsPressed(string action) => _currPressed.Contains(action);
    public bool JustPressed(string action) => _currPressed.Contains(action) && !_prevPressed.Contains(action);
    public bool JustReleased(string action) => !_currPressed.Contains(action) && _prevPressed.Contains(action);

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

    public static ResourceDefinition InputActions { get; } =
        ResourceDefinition.DefineObject<InputActionsStore>("icicle.InputActions", state: false);

    public static ResourceDefinition InputState { get; } =
        ResourceDefinition.DefineObject<InputStateStore>("icicle.InputState", state: false);

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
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
