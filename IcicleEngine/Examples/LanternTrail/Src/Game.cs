using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.UI;

public static class Game
{
    public static readonly ComponentDefinition Board = ComponentDefinition.Define(
        "trail.Board", ComponentSchema.Create(
            ("walls", FieldSchema.Array(FieldSchema.U32, 5)),
            ("lights", FieldSchema.Array(FieldSchema.U32, 5))));

    internal readonly record struct PlayerState(uint Level, uint X, uint Y, uint LanternsLow, uint LanternsHigh, uint Mode, uint Alternate);

    internal static readonly ResourceDefinition<PlayerState> Player = ResourceDefinition.Define<PlayerState>("trail.Player",
        ComponentSchema.Create(("level", FieldSchema.U32), ("x", FieldSchema.U32), ("y", FieldSchema.U32),
            ("lanternsLow", FieldSchema.U32), ("lanternsHigh", FieldSchema.U32), ("mode", FieldSchema.U32),
            ("alternate", FieldSchema.U32)));

    private static readonly ResourceDefinition State = ResourceDefinition.DefineObject<Trail>("trail.Session", state: false);

    public static IPlugin CreatePlugin() => new PluginDefinition(
        "trail",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 960, ["height"] = 540 }),
            RenderPlugins.Default, UiPlugin.Plugin, InputPlugin.Instance,
        ],
        register:
        [
            Board, Player, State,
            SystemDefinition.Define(
                "trail.play", on: CoreSchedules.First, after: [InputPlugin.StepSystemId, AssetStore.ApplySystemId],
                pinned: true, edit: EditPolicy.Skip, paramsMap: new() { ["world"] = SystemParam.World() },
                run: ctx =>
                {
                    var session = Session(ctx.World);
                    session.Step();
                    session.PublishState();
                }),
            InspectionMethodDefinition.DefineSync("trail.status", "Read the current trail and lanterns.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => Session(ctx.App.World).Status()),
        ],
        start: async (ctx, _, ct) =>
        {
            var world = ctx.World;
            var session = new Trail(world);
            world.InsertObjectResource(State, session);
            world.InsertResource(Player);
            await session.StartAsync();
            session.PublishState();
            world.Spawn([.. UiPlugin.UiHudCamera(), CoreComponents.Transform.Init(TransformData.Identity)]);
            world.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.SetWindowUi("main", session.Hud);
        },
        dispose: (ctx, _) => Session(ctx.World).DisposeAsync());

    private static Trail Session(World world) => world.GetObjectResource<Trail>(State)!;
}

internal sealed partial class Trail
{
    private readonly World _world;
    private readonly GameClock _clock;
    private readonly InputActionsStore _actions;
    private readonly InputStateStore _input;
    private readonly InputFrameStore _frame;
    private readonly SceneTransition _scene;
    private readonly SaveStore<Checkpoint> _saves;
    private readonly SaveStore<bool> _settings;
    private readonly PlayerStorage _player;
    private readonly AssetStore _assets;
    private readonly uint _catalog;
    private GameLocale _locale = null!;
    private Task _writer = Task.CompletedTask;
    private string _warning = "";
    private bool _alternate;
    private string _mode = "menu", _back = "menu";
    private int _level, _x, _y;
    private ulong _walls, _lights;
    private Checkpoint _checkpoint = new(1, 0, 2, 0);
    private Checkpoint _requested;
    private string _held = "";
    private double _repeat;
    private int _pulse;
    public UiTree Hud { get; }

    private readonly record struct Checkpoint(int Level, int X, int Y, ulong Taken)
    {
        public JsonObject Encode() => new() { ["level"] = Level, ["x"] = X, ["y"] = Y, ["taken"] = Taken };

        public static Checkpoint Decode(JsonNode? data)
        {
            var point = new Checkpoint(data!["level"]!.GetValue<int>(), data["x"]!.GetValue<int>(),
                data["y"]!.GetValue<int>(), data["taken"]!.GetValue<ulong>());
            if (point.Level is not (1 or 2) || point.X is < 0 or > 8 || point.Y is < 0 or > 4 || point.Taken >> 45 != 0)
                throw new FormatException();
            return point;
        }
    }

    public Trail(World world)
    {
        _world = world;
        _scene = new SceneTransition(world);
        _clock = world.GetObjectResource<GameClock>(CoreResources.Clock)!;
        _actions = world.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)!;
        _input = world.GetObjectResource<InputStateStore>(InputPlugin.InputState)!;
        _frame = world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        _assets = world.GetObjectResource<AssetStore>(CoreResources.Assets)!;
        _catalog = _assets.Load("icicle.locale:tk3a3b4c5d");
        _player = new PlayerStorage(world.GetObjectResource<IHostStorage>(CoreResources.Storage) ?? new MemoryStorage());
        _saves = new(_player.Saves, "trail", 1, p => p.Encode(), Checkpoint.Decode);
        _settings = new(_player.Settings, "trail", 1, value => value, n => n!.GetValue<bool>());
        Hud = new UiTree(Build, 960, 540);
    }

    public async ValueTask StartAsync()
    {
        await _assets.SettledAsync();
        _assets.ApplyPending();
        _locale = new GameLocale(_assets.GetData<GameCatalog>(_catalog)
            ?? throw new FormatException(_assets.GetInfo(_catalog)?.Error ?? "Missing trail text."));
        _locale.Changed += () => Hud.Invalidate();
        try { await _locale.RestoreAsync(_player); }
        catch (Exception) { _warning = "noSettings"; }
        try { _checkpoint = (await _saves.LoadAsync("path"))?.Data ?? _checkpoint; }
        catch (Exception) { _warning = "noSave"; }
        try { _alternate = (await _settings.LoadAsync("keys"))?.Data ?? false; }
        catch (Exception) { _warning = "noSettings"; }
        Show("menu");
    }

    private async Task WriteAsync<T>(Task previous, SaveStore<T> store, string slot, T value)
    {
        await previous;
        try { await store.SaveAsync(slot, value); }
        catch (Exception) { _warning = "saveFailed"; }
    }

    public async ValueTask DisposeAsync()
    {
        _scene.Dispose();
        _assets.Release("icicle.locale:tk3a3b4c5d");
        await _writer;
    }

    private async Task SaveLanguageAsync(Task previous)
    {
        await previous;
        try { await _locale.SaveAsync(_player); }
        catch (Exception) { _warning = "saveFailed"; }
    }

    private void Save(Checkpoint checkpoint)
    {
        _checkpoint = checkpoint;
        _writer = WriteAsync(_writer, _saves, "path", checkpoint);
    }

    private int Lit => BitOperations.PopCount(_checkpoint.Taken);
    private static ulong Bit(int x, int y) => 1UL << (y * 9 + x);

    public void PublishState()
    {
        var mode = _mode switch
        {
            "menu" => 0u, "loading" => 1u, "playing" => 2u, "paused" => 3u,
            "settings" => 4u, "complete" => 5u, "failed" => 6u, _ => throw new InvalidOperationException(),
        };
        _world.SetResource(Game.Player, new Game.PlayerState(
            (uint)_level, (uint)_x, (uint)_y, (uint)_checkpoint.Taken, (uint)(_checkpoint.Taken >> 32), mode, _alternate ? 1u : 0u));
    }

    public JsonObject Status() => new()
    {
        ["mode"] = _mode, ["level"] = _level, ["x"] = _x, ["y"] = _y, ["lit"] = Lit,
        ["language"] = _locale.Language, ["title"] = _locale.Text("title"),
        ["alternate"] = _alternate, ["warning"] = _warning, ["saving"] = !_writer.IsCompleted,
    };

    private void Show(string mode)
    {
        _mode = mode;
        _held = "";
        _clock.Paused = mode != "playing";
        _actions.Load(new ActionMapConfig(new Dictionary<string, IReadOnlyList<InputBinding>>
        {
            ["up"] = [new KeyBinding("ArrowUp"), new KeyBinding(_alternate ? "KeyI" : "KeyW"), new GamepadButtonBinding(GamepadButton.DpadUp)],
            ["down"] = [new KeyBinding("ArrowDown"), new KeyBinding(_alternate ? "KeyK" : "KeyS"), new GamepadButtonBinding(GamepadButton.DpadDown)],
            ["left"] = [new KeyBinding("ArrowLeft"), new KeyBinding(_alternate ? "KeyJ" : "KeyA"), new GamepadButtonBinding(GamepadButton.DpadLeft)],
            ["right"] = [new KeyBinding("ArrowRight"), new KeyBinding(_alternate ? "KeyL" : "KeyD"), new GamepadButtonBinding(GamepadButton.DpadRight)],
            ["accept"] = [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.A)],
            ["pause"] = [new KeyBinding("Escape"), new GamepadButtonBinding(GamepadButton.Start), new GamepadButtonBinding(GamepadButton.B)],
            ["new"] = [new KeyBinding("KeyN"), new GamepadButtonBinding(GamepadButton.X)],
            ["retry"] = [new KeyBinding("KeyR"), new GamepadButtonBinding(GamepadButton.Y)],
            ["language"] = [new KeyBinding("KeyT"), new GamepadButtonBinding(GamepadButton.RightBumper)],
            ["options"] = [new KeyBinding("KeyO"), new GamepadButtonBinding(GamepadButton.Back)],
            ["menu"] = [new KeyBinding("KeyM"), new GamepadButtonBinding(GamepadButton.LeftBumper)],
        }));
        Hud.Invalidate();
    }

    private void Travel(Checkpoint target)
    {
        _requested = target;
        _scene.Request(target.Level == 1 ? "icicle.scene:tk1a3b4c5d" : "icicle.scene:tk2a3b4c5d");
        Show("loading");
    }

    private static ulong Mask(Array rows)
    {
        ulong mask = 0;
        for (int y = 0; y < 5; y++)
        {
            uint bits = Convert.ToUInt32(rows.GetValue(y));
            if (bits >= 512) throw new FormatException("Board exceeds nine columns.");
            mask |= (ulong)bits << (y * 9);
        }
        return mask;
    }

    private bool AcceptBoard(IReadOnlyList<Entity> entities)
    {
        if (entities.Count != 1 || _world.Get(entities[0], Game.Board) is not { } board) return false;
        var walls = Mask((Array)board["walls"]!);
        var lights = Mask((Array)board["lights"]!);
        var ends = Bit(0, 2) | Bit(8, 2);
        if ((walls & lights) != 0 || ((walls | lights) & ends) != 0 || BitOperations.PopCount(lights) != 3) return false;
        // Flood only open cells. Horizontal neighbours must not wrap across row edges.
        const ulong left = 1UL | 1UL << 9 | 1UL << 18 | 1UL << 27 | 1UL << 36;
        const ulong right = left << 8;
        var walkable = ((1UL << 45) - 1) & ~walls;
        ulong reached = Bit(0, 2), previous;
        do
        {
            previous = reached;
            var adjacent = (reached & ~left) >> 1 | (reached & ~right) << 1 | reached << 9 | reached >> 9;
            reached |= walkable & adjacent;
        } while (previous != reached);
        return ((lights | ends) & ~reached) == 0;
    }

    private void Load()
    {
        _scene.Update(AcceptBoard);
        if (_scene.State == SceneTransitionState.Loading) return;
        if (_scene.State != SceneTransitionState.Active)
        {
            Show("failed");
            return;
        }
        var board = _world.Get(_scene.Entities[0], Game.Board)!;
        _level = _requested.Level;
        _walls = Mask((Array)board["walls"]!);
        _lights = Mask((Array)board["lights"]!);
        if ((_walls & Bit(_requested.X, _requested.Y)) != 0 || (_requested.Taken & ~_lights) != 0)
            _requested = new(_level, 0, 2, 0);
        (_x, _y) = (_requested.X, _requested.Y);
        Save(_requested);
        Show("playing");
    }

    private void Move(string direction)
    {
        var (dx, dy) = direction switch
        {
            "up" => (0, -1), "down" => (0, 1), "left" => (-1, 0), "right" => (1, 0), _ => (0, 0),
        };
        int x = _x + dx, y = _y + dy;
        if (x is < 0 or > 8 || y is < 0 or > 4 || (_walls & Bit(x, y)) != 0) return;
        (_x, _y) = (x, y);
        var taken = _checkpoint.Taken | (_lights & Bit(x, y));
        if (taken != _checkpoint.Taken) Save(new(_level, x, y, taken));
        Hud.Invalidate();
        if (x != 8 || y != 2 || Lit < 3) return;
        if (_level == 1) Travel(new(2, 0, 2, 0));
        else Show("complete");
    }

    private void Act(string action)
    {
        switch (_mode, action)
        {
            case ("menu", "new"): Travel(new(1, 0, 2, 0)); break;
            case ("menu", "accept"): Travel(_checkpoint); break;
            case ("menu" or "paused", "options"): _back = _mode; Show("settings"); break;
            case ("settings", "language"):
                _locale.Select(_locale.Language == "en" ? "zh-CN" : "en");
                _writer = SaveLanguageAsync(_writer);
                break;
            case ("settings", "accept"):
                _alternate = !_alternate;
                _writer = WriteAsync(_writer, _settings, "keys", _alternate);
                Show("settings");
                break;
            case ("settings", "pause"): Show(_back); break;
            case ("playing", "pause"): Show("paused"); break;
            case ("paused", "pause" or "accept"): Show("playing"); break;
            case ("paused", "retry"): Travel(new(_level, 0, 2, 0)); break;
            case ("paused" or "failed", "menu"): Show("menu"); break;
            case ("complete", "accept" or "pause"): Save(new(1, 0, 2, 0)); Show("menu"); break;
            case ("failed", "accept" or "retry"): Travel(_requested); break;
            case ("loading" or "failed", "pause"):
                _scene.Cancel();
                Show(_level > 0 ? "paused" : "menu");
                break;
            case ("playing", "up" or "down" or "left" or "right"):
                _held = action;
                _repeat = 0.32;
                Move(action);
                break;
        }
    }

    public void Step()
    {
        if (_assets.GetData<GameCatalog>(_catalog) is { } catalog) _locale.Replace(catalog);
        if (_mode == "loading") Load();
        var focus = _frame.Focus();
        if (_mode == "playing" && (focus.LostFocus || !focus.Focused))
        {
            Show("paused");
            return;
        }
        if (!focus.Focused) return;
        foreach (var change in _input.ActionTransitions)
        {
            if (!change.Pressed) continue;
            var mode = _mode;
            Act(change.Action);
            if (mode != _mode) return;
        }
        if (_held != "" && _input.IsPressed(_held) && (_repeat -= _clock.UnscaledDelta) <= 0)
        {
            _repeat = 0.12;
            Move(_held);
        }
        var pulse = (int)(_clock.UnscaledElapsed * 3);
        if (pulse == _pulse) return;
        _pulse = pulse;
        Hud.Invalidate();
    }
}
