using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.UI;

/// <summary>The five rows of a board, with a bit for each of the nine columns.</summary>
[InlineArray(5)]
public struct BoardRows
{
    private uint _first;
}

[IcicleComponent("trail.Board")]
public partial struct Board
{
    public BoardRows Walls;
    public BoardRows Lights;
}

public enum TrailMode { Menu, Loading, Playing, Paused, Settings, Complete, Failed }

/// <summary>Where the keeper is and which screen is shown: all that the next Step goes by, besides the Board of the level.</summary>
[IcicleResource("trail.Player")]
public partial struct Player
{
    public int Level;
    public int X;
    public int Y;

    /// <summary>The lanterns that are lit, with a bit for each cell of the board.</summary>
    public uint LanternsLow;
    public uint LanternsHigh;
    public TrailMode Mode;

    /// <summary>The screen that the settings were opened from.</summary>
    public TrailMode Back;

    /// <summary>Whether I, J, K and L walk instead of W, A, S and D.</summary>
    public bool Alternate;

    /// <summary>Where the last lantern was lit, or the level began.</summary>
    public int SavedLevel = 1;
    public int SavedX;
    public int SavedY = 2;

    /// <summary>Where the walk goes on once the level is loaded, and the lanterns that are lit there.</summary>
    public int NextLevel;
    public int NextX;
    public int NextY;
    public uint NextLow;
    public uint NextHigh;

    /// <summary>The key that is held to walk on, as its place in <c>Trail.Ways</c>, and the time until it walks again.</summary>
    public uint Held;
    [IcicleField(Unit = "s")] public float Repeat;
}

public static class Game
{
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "trail",
        register:
        [
            Board.Definition, Player.Definition, Trail.Definition,
            SystemDefinition.Define(
                "trail.play", on: CoreSchedules.First, after: [InputPlugin.StepSystemId, AssetStore.ApplySystemId],
                pinned: true, edit: EditPolicy.Skip,
                run: static (World world) => world.Resource<Trail>().Step()),
            InspectionMethodDefinition.DefineSync("trail.status", "Read the current trail and lanterns.",
                InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                (_, ctx) => ctx.App.World.Resource<Trail>().Status()),
        ],
        start: async (ctx, _, ct) =>
        {
            var world = ctx.World;
            var trail = new Trail(world);
            world.SetResource(trail);
            await trail.StartAsync();
            world.Spawn([.. UiPlugin.UiHudCamera(), new Transform()]);
            world.Resource<UiRuntime>().SetWindowUi("main", trail.Hud);
        },
        dispose: (ctx, _) => ctx.World.Resource<Trail>().DisposeAsync());
}

/// <summary>Walks the <see cref="Player"/> on, and has what is only shown and saved. The level that it has loaded goes back with the World.</summary>
internal sealed partial class Trail : IResource<Trail>, IGoesBack
{
    public static ResourceDefinition<Trail> Definition { get; } = ResourceDefinition.DefineObject<Trail>("trail.Session", state: false);

    private static readonly string[] Ways = ["", "up", "down", "left", "right"];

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
    private int _pulse;
    // The Player of the Step that runs.
    private Player _now = new();
    public UiTree Hud { get; }

    public object Capture() => ((IGoesBack)_scene).Capture();
    public void GoBack(object image) => ((IGoesBack)_scene).GoBack(image);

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

    private Checkpoint Saved
    {
        get => new(_now.SavedLevel, _now.SavedX, _now.SavedY, _now.LanternsLow | (ulong)_now.LanternsHigh << 32);
        set => (_now.SavedLevel, _now.SavedX, _now.SavedY, _now.LanternsLow, _now.LanternsHigh) =
            (value.Level, value.X, value.Y, (uint)value.Taken, (uint)(value.Taken >> 32));
    }

    private Checkpoint Next
    {
        get => new(_now.NextLevel, _now.NextX, _now.NextY, _now.NextLow | (ulong)_now.NextHigh << 32);
        set => (_now.NextLevel, _now.NextX, _now.NextY, _now.NextLow, _now.NextHigh) =
            (value.Level, value.X, value.Y, (uint)value.Taken, (uint)(value.Taken >> 32));
    }

    private Board Board => _world.Get<Board>(_scene.Entities[0]);

    public Trail(World world)
    {
        _world = world;
        _scene = new SceneTransition(world);
        _clock = world.Resource<GameClock>();
        _actions = world.Resource<InputActionsStore>();
        _input = world.Resource<InputStateStore>();
        _frame = world.Resource<InputFrameStore>();
        _assets = world.Resource<AssetStore>();
        _catalog = _assets.Load("icicle.locale:tk3a3b4c5d");
        _player = new PlayerStorage(world.GetObjectResource(CoreResources.Storage) ?? new MemoryStorage());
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
        try { Saved = (await _saves.LoadAsync("path"))?.Data ?? Saved; }
        catch (Exception) { _warning = "noSave"; }
        try { _now.Alternate = (await _settings.LoadAsync("keys"))?.Data ?? false; }
        catch (Exception) { _warning = "noSettings"; }
        Show(TrailMode.Menu);
        _world.SetResource(_now);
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
        Saved = checkpoint;
        _writer = WriteAsync(_writer, _saves, "path", checkpoint);
    }

    private int Lit => BitOperations.PopCount(Saved.Taken);
    private static ulong Bit(int x, int y) => 1UL << (y * 9 + x);

    public JsonObject Status() => new()
    {
        ["mode"] = _now.Mode.ToString().ToLowerInvariant(), ["level"] = _now.Level, ["x"] = _now.X, ["y"] = _now.Y, ["lit"] = Lit,
        ["language"] = _locale.Language, ["title"] = _locale.Text("title"),
        ["alternate"] = _now.Alternate, ["warning"] = _warning, ["saving"] = !_writer.IsCompleted,
    };

    private void Show(TrailMode mode)
    {
        _now.Mode = mode;
        _now.Held = 0;
        _clock.Paused = mode != TrailMode.Playing;
        BindKeys();
    }

    private void BindKeys()
    {
        _actions.Load(new ActionMapConfig(new Dictionary<string, IReadOnlyList<InputBinding>>
        {
            ["up"] = [new KeyBinding("ArrowUp"), new KeyBinding(_now.Alternate ? "KeyI" : "KeyW"), new GamepadButtonBinding(GamepadButton.DpadUp)],
            ["down"] = [new KeyBinding("ArrowDown"), new KeyBinding(_now.Alternate ? "KeyK" : "KeyS"), new GamepadButtonBinding(GamepadButton.DpadDown)],
            ["left"] = [new KeyBinding("ArrowLeft"), new KeyBinding(_now.Alternate ? "KeyJ" : "KeyA"), new GamepadButtonBinding(GamepadButton.DpadLeft)],
            ["right"] = [new KeyBinding("ArrowRight"), new KeyBinding(_now.Alternate ? "KeyL" : "KeyD"), new GamepadButtonBinding(GamepadButton.DpadRight)],
            ["accept"] = [new KeyBinding("Enter"), new GamepadButtonBinding(GamepadButton.A)],
            ["pause"] = [new KeyBinding("Escape"), new GamepadButtonBinding(GamepadButton.Start), new GamepadButtonBinding(GamepadButton.B)],
            ["new"] = [new KeyBinding("KeyN"), new GamepadButtonBinding(GamepadButton.X)],
            ["retry"] = [new KeyBinding("KeyR"), new GamepadButtonBinding(GamepadButton.Y)],
            ["language"] = [new KeyBinding("KeyT"), new GamepadButtonBinding(GamepadButton.RightBumper)],
            ["options"] = [new KeyBinding("KeyO"), new GamepadButtonBinding(GamepadButton.Back)],
            ["menu"] = [new KeyBinding("KeyM"), new GamepadButtonBinding(GamepadButton.LeftBumper)],
        }));
    }

    private void Travel(Checkpoint target)
    {
        Next = target;
        _scene.Request(target.Level == 1 ? "icicle.scene:tk1a3b4c5d" : "icicle.scene:tk2a3b4c5d");
        Show(TrailMode.Loading);
    }

    private static ulong Mask(BoardRows rows)
    {
        ulong mask = 0;
        for (int y = 0; y < 5; y++)
        {
            if (rows[y] >= 512) throw new FormatException("Board exceeds nine columns.");
            mask |= (ulong)rows[y] << (y * 9);
        }
        return mask;
    }

    private bool AcceptBoard(IReadOnlyList<Entity> entities)
    {
        if (entities.Count != 1 || !_world.TryGet<Board>(entities[0], out var board)) return false;
        var walls = Mask(board.Walls);
        var lights = Mask(board.Lights);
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
            Show(TrailMode.Failed);
            return;
        }
        var next = Next;
        if ((Mask(Board.Walls) & Bit(next.X, next.Y)) != 0 || (next.Taken & ~Mask(Board.Lights)) != 0)
            next = new(next.Level, 0, 2, 0);
        (_now.Level, _now.X, _now.Y) = (next.Level, next.X, next.Y);
        Save(next);
        Show(TrailMode.Playing);
    }

    private void Move(string direction)
    {
        var (dx, dy) = direction switch
        {
            "up" => (0, -1), "down" => (0, 1), "left" => (-1, 0), "right" => (1, 0), _ => (0, 0),
        };
        int x = _now.X + dx, y = _now.Y + dy;
        if (x is < 0 or > 8 || y is < 0 or > 4 || (Mask(Board.Walls) & Bit(x, y)) != 0) return;
        (_now.X, _now.Y) = (x, y);
        var taken = Saved.Taken | (Mask(Board.Lights) & Bit(x, y));
        if (taken != Saved.Taken) Save(new(_now.Level, x, y, taken));
        if (x != 8 || y != 2 || Lit < 3) return;
        if (_now.Level == 1) Travel(new(2, 0, 2, 0));
        else Show(TrailMode.Complete);
    }

    private void Act(string action)
    {
        switch (_now.Mode, action)
        {
            case (TrailMode.Menu, "new"): Travel(new(1, 0, 2, 0)); break;
            case (TrailMode.Menu, "accept"): Travel(Saved); break;
            case (TrailMode.Menu or TrailMode.Paused, "options"): _now.Back = _now.Mode; Show(TrailMode.Settings); break;
            case (TrailMode.Settings, "language"):
                _locale.Select(_locale.Language == "en" ? "zh-CN" : "en");
                _writer = SaveLanguageAsync(_writer);
                break;
            case (TrailMode.Settings, "accept"):
                _now.Alternate = !_now.Alternate;
                _writer = WriteAsync(_writer, _settings, "keys", _now.Alternate);
                Show(TrailMode.Settings);
                break;
            case (TrailMode.Settings, "pause"): Show(_now.Back); break;
            case (TrailMode.Playing, "pause"): Show(TrailMode.Paused); break;
            case (TrailMode.Paused, "pause" or "accept"): Show(TrailMode.Playing); break;
            case (TrailMode.Paused, "retry"): Travel(new(_now.Level, 0, 2, 0)); break;
            case (TrailMode.Paused or TrailMode.Failed, "menu"): Show(TrailMode.Menu); break;
            case (TrailMode.Complete, "accept" or "pause"): Save(new(1, 0, 2, 0)); Show(TrailMode.Menu); break;
            case (TrailMode.Failed, "accept" or "retry"): Travel(Next); break;
            case (TrailMode.Loading or TrailMode.Failed, "pause"):
                _scene.Cancel();
                Show(_now.Level > 0 ? TrailMode.Paused : TrailMode.Menu);
                break;
            case (TrailMode.Playing, "up" or "down" or "left" or "right"):
                _now.Held = (uint)Array.IndexOf(Ways, action);
                _now.Repeat = 0.32f;
                Move(action);
                break;
        }
    }

    /// <summary>Does something with the Player that the World has.</summary>
    private void Change(Action act)
    {
        var before = _now;
        _now = _world.Resource<Player>();
        // It is another one than it was here when the game went back.
        if (_now.Alternate != before.Alternate) BindKeys();
        act();
        _world.SetResource(_now);
        if (!_now.Equals(before)) Hud.Invalidate();
    }

    public void Step() => Change(Play);

    private void Play()
    {
        if (_assets.GetData<GameCatalog>(_catalog) is { } catalog) _locale.Replace(catalog);
        if (_now.Mode == TrailMode.Loading) Load();
        var focus = _frame.Focus();
        if (_now.Mode == TrailMode.Playing && (focus.LostFocus || !focus.Focused))
        {
            Show(TrailMode.Paused);
            return;
        }
        if (!focus.Focused) return;
        foreach (var change in _input.ActionTransitions)
        {
            if (!change.Pressed) continue;
            var mode = _now.Mode;
            Act(change.Action);
            if (mode != _now.Mode) return;
        }
        if (_now.Held != 0 && _input.IsPressed(Ways[_now.Held]) && (_now.Repeat -= (float)_clock.UnscaledDelta) <= 0)
        {
            _now.Repeat = 0.12f;
            Move(Ways[_now.Held]);
        }
        var pulse = (int)(_clock.UnscaledElapsed * 3);
        if (pulse == _pulse) return;
        _pulse = pulse;
        Hud.Invalidate();
    }
}
