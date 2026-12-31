using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Net;

namespace Icicle.Net.Tests;

[Flags]
public enum PadKeys : uint
{
    None = 0,
    Left = 1,
    Right = 2,
    Jump = 4,
}

[IcicleInput("game.Pad")]
public partial struct Pad
{
    public PadKeys Held;
    [IcicleField(Min = -1, Max = 1)]
    public float Look;
}

[IcicleComponent("game.Runner")]
public partial struct Runner
{
    public uint Player;
    public float Place;
    public uint Jumps;
}

/// <summary>A game in which each player has a runner that goes a tenth to the side per tick, and counts its jumps.</summary>
internal static class RunnerGame
{
    public static readonly IRegistrable Keys = PlayerInput.Define("game.pad", static (ref Pad pad, InputStateStore keys) => pad = new()
    {
        Held = (keys.IsKeyDown("KeyA") ? PadKeys.Left : 0) | (keys.IsKeyDown("KeyD") ? PadKeys.Right : 0) | (keys.IsKeyDown("Space") ? PadKeys.Jump : 0),
        Look = pad.Look,
    });

    private static readonly SystemDefinition ComeAndGo = SystemDefinition.Define("game.come", on: CoreSchedules.Update,
        run: static (Players<Pad> players, Commands commands, Query<Runner> runners) =>
        {
            foreach (var player in players.Joined) commands.Spawn(new Runner { Player = player });
            foreach (var (entity, runner) in runners)
                if (!players.Here.Contains(runner.Player)) commands.Despawn(entity);
        });

    private static readonly SystemDefinition Run = SystemDefinition.Define("game.run", on: CoreSchedules.Update, before: ["game.come"],
        run: static (Players<Pad> players, Query<Mut<Runner>> runners) =>
        {
            foreach (Mut<Runner> runner in runners)
            {
                var (now, before) = (players[runner.Value.Player].Held, players.Before(runner.Value.Player).Held);
                var next = runner.Value;
                if (now.HasFlag(PadKeys.Right)) next.Place += 0.1f;
                if (now.HasFlag(PadKeys.Left)) next.Place -= 0.1f;
                if ((now & ~before).HasFlag(PadKeys.Jump)) next.Jumps++;
                runner.Value = next;
            }
        });

    public static readonly PluginDefinition Plugin = new("game", register: [Runner.Definition, Keys, ComeAndGo, Run], requires: [PluginRef.From(NetPlugin.Instance)]);
}

/// <summary>Machines at one relay in memory, on a clock that only the test moves.</summary>
internal sealed class Table : IAsyncDisposable
{
    private readonly List<Machine> _machines = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public Table(double delay = 0, double jitter = 0, double loss = 0) => Relay = new(() => Seconds, delay, jitter, loss);

    /// <summary>The clock of all.</summary>
    public double Seconds { get; private set; } = 100;
    public MemoryRelay Relay { get; }

    /// <summary>How many ticks the machines may be ahead of what is sealed.</summary>
    public int Ahead { get; init; }

    /// <summary>Whether reading a file takes time. If not, each picture waits until all that was asked for has been read.</summary>
    public bool ReadsTakeTime { get; init; }

    /// <summary>Whether every App of the machines is recorded.</summary>
    public bool Records { get; init; }

    /// <summary>Connects the machines in place of the relay in memory. The clock is then the real one.</summary>
    public Func<Uri, IHostConnection>? Connect { get; init; }

    public Machine Sit(PluginDefinition? game = null, StartData? start = null, JsonObject? options = null)
    {
        var machine = new Machine(this, game ?? RunnerGame.Plugin, options ?? new() { ["ahead"] = Ahead, ["leastDelay"] = Ahead > 0 ? 0 : 2 });
        machine.Begin(start);
        _machines.Add(machine);
        return machine;
    }

    /// <summary>Sits down as many as told, who are in one room once this returns.</summary>
    public Machine[] SitTogether(int players, string address = "ws://relay", PluginDefinition? game = null)
    {
        Machine[] all = [.. Enumerable.Range(0, players).Select(_ => Sit(game))];
        all[0].Session.Create(address, "sea", players);
        Until(() => all[0].Session.State == NetState.Playing);
        foreach (var other in all.Skip(1))
        {
            other.Session.Join(address, "sea");
            Until(() => other.Session.State == NetState.Playing);
        }
        return all;
    }

    /// <summary>Lets the time of so many pictures pass, 60 in a second.</summary>
    public void Frames(int count)
    {
        for (var i = 0; i < count; i++) Wait(1.0 / 60);
    }

    /// <summary>Lets some time pass, after which each machine shows a picture.</summary>
    public void Wait(double seconds)
    {
        if (Connect is null) Seconds += seconds;
        else
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            Seconds = 100 + _clock.Elapsed.TotalSeconds;
        }
        foreach (var machine in _machines) machine.Frame();
    }

    public void Until(Func<bool> done)
    {
        for (var i = 0; !done(); i++)
        {
            Assert.True(i < 3600, "It did not happen within a minute: " + string.Join(", ", _machines.Select(static machine => $"{machine.Session.State} {machine.Session.ProblemText}")));
            Frames(1);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var machine in _machines) await machine.App.DisposeAsync();
    }
}

/// <summary>The computer of one player.</summary>
internal sealed class Machine(Table table, PluginDefinition game, JsonObject? options) : IHost
{
    private readonly Queue<Action<double>> _frames = new();
    private App? _next;

    public App App { get; private set; } = null!;
    public World World => App.World;
    public NetSession Session => World.Resource<NetSession>();
    public uint Tick => (uint)World.Resource<TimeData>().Frame;
    public string Hash => HashOf(App);

    private static string HashOf(App app) => WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;

    /// <summary>In the order of their players.</summary>
    public Runner[] Runners
    {
        get
        {
            List<Runner> found = [];
            foreach (Runner runner in Query<Runner>.In(World)) found.Add(runner);
            return [.. found.OrderBy(static runner => runner.Player)];
        }
    }

    private List<PlayersInputEvent?> _sealed = [];
    private List<string> _hashes = [];

    /// <summary>What the relay had sealed for each tick, and the World after it as it was played last.</summary>
    public IReadOnlyList<(PlayersInputEvent? Input, string Hash)> History => [.. _sealed.Zip(_hashes)];

    /// <summary>The connections it has made.</summary>
    public List<MemoryRelay.Line> Lines { get; } = [];
    public bool Hangs { get; set; }
    /// <summary>Whether what it sends and gets is lost on the way, of which nobody is told.</summary>
    public bool IsCutOff { get; set; }
    public string? FailureCode => AppDriver.GetFailureCode(App);

    bool IHost.SharedMemory => false;
    bool IHost.Threads => false;
    bool IHost.CanBlock => true;
    int IHost.CoreBudget => 1;
    double? IHost.Now() => (table.Seconds + _spent) * 1000;

    /// <summary>How long this computer takes for a Step. While it computes it shows no picture.</summary>
    public double StepSeconds { get; set; }
    private double _spent;
    private double _busyUntil;

    /// <summary>How many pictures it has shown.</summary>
    public int Pictures { get; private set; }

    public string? Build { get; set; } = "build 1";

    IHostConnection IHost.Connect(Uri address)
    {
        if (table.Connect is { } connect) return connect(address);
        var line = table.Relay.Connect();
        Lines.Add(line);
        return new Way(this, line);
    }

    private sealed class Way(Machine machine, IHostConnection line) : IHostConnection
    {
        private bool _isLost;

        /// <summary>What was lost once does not come any more, for the bytes of a connection have an order.</summary>
        private bool IsLost => _isLost |= machine.IsCutOff;
        public ConnectionState State => line.State;
        public string? Problem => line.Problem;
        public void Dispose() => line.Dispose();

        public void Send(ReadOnlySpan<byte> message)
        {
            if (!IsLost) line.Send(message);
        }

        public bool TryReceive(out ReadOnlyMemory<byte> message)
        {
            message = default;
            return !IsLost && line.TryReceive(out message);
        }
    }

    /// <summary>Why this machine cannot begin the game anew, if it cannot.</summary>
    public string? DoesNotBegin { get; set; }

    Task IHost.StartAgainAsync(StartData start)
    {
        if (DoesNotBegin is { } why) throw new InvalidOperationException(why);
        _next = Create(start);
        return Task.CompletedTask;
    }

    public void Begin(StartData? start)
    {
        Open(Create(start));
    }

    private void Open(App app)
    {
        App = app;
        (_sealed, _hashes) = ([], []);
        var (inputs, hashes) = (_sealed, _hashes);
        if (app.Retakes is { } retakes)
        {
            retakes.Settled += input => inputs.Add((PlayersInputEvent?)input);
            void Note()
            {
                _spent += StepSeconds;
                var tick = (int)app.World.Resource<TimeData>().Frame;
                if (tick > hashes.Count) hashes.Add("");
                hashes[tick - 1] = HashOf(app);
            }
            app.OnStep(Note);
            retakes.MadeAgain += Note;
        }
        else
        {
            app.OnStep(() =>
            {
                if (Tick <= hashes.Count) return;
                inputs.Add(World.Resource<InputFrameStore>().Events.OfType<PlayersInputEvent>().LastOrDefault());
                hashes.Add(Hash);
            });
        }
        if (Records || table.Records)
        {
            Recorder = new(app, World.Resource<StartData>().Seed);
            Pieces = new(app, World.Resource<StartData>().Seed);
            var (pieces, taken) = (Pieces, Taken = []);
            app.OnStep(() => taken.Add(pieces.Take()));
        }
        AppDriver.Start(app, _frames.Enqueue);
    }

    /// <summary>Whether the next Apps are recorded.</summary>
    public bool Records { get; set; }
    public GameplayRecorder? Recorder { get; private set; }

    /// <summary>One from which what there is is taken after each new Step, as when it is written to the disk while the game runs.</summary>
    public GameplayRecorder? Pieces { get; private set; }
    public List<Func<RunScript>> Taken { get; private set; } = [];

    /// <summary>Plays the same without any network, and gives the World after each tick.</summary>
    public async Task<string[]> PlayAgainAsync(Action<App>? after = null)
    {
        await using var app = Create(World.Resource<StartData>());
        string[] hashes = [.. History.Select(tick =>
        {
            app.Assets.SettledAsync().GetAwaiter().GetResult();
            app.World.Resource<InputFrameStore>().Queue([tick.Input!]);
            app.Step(1.0 / 60);
            return HashOf(app);
        })];
        after?.Invoke(app);
        return hashes;
    }

    private App Create(StartData? start)
    {
        var app = App.Create(new AppOptions([InspectionPlugin.Instance, game], this, ExecutorMode.Single, Start: start, Configure: options is null ? null : new Dictionary<string, JsonObject> { ["icicle.net"] = options }));
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    public void Frame()
    {
        if (Hangs || table.Seconds < _busyUntil) return;
        if (_next is { } next)
        {
            _next = null;
            _frames.Clear();
            App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Open(next);
        }
        if (!table.ReadsTakeTime) App.Assets.SettledAsync().GetAwaiter().GetResult();
        if (_frames.TryDequeue(out var frame)) frame(table.Seconds * 1000);
        Pictures++;
        (_busyUntil, _spent) = (table.Seconds + _spent, 0);
    }

    /// <summary>Presses and releases keys at random.</summary>
    public void Play(Random random)
    {
        if (random.Next(8) != 0) return;
        var key = random.GetItems(["KeyA", "KeyD", "Space"], 1)[0];
        if (_down.Remove(key)) Release(key);
        else
        {
            _down.Add(key);
            Press(key);
        }
    }

    private readonly HashSet<string> _down = [];

    public void Press(string code) => World.Resource<InputFrameStore>().Queue([new KeyInputEvent("main", KeyPhase.Down, code, code)]);
    public void Release(string code) => World.Resource<InputFrameStore>().Queue([new KeyInputEvent("main", KeyPhase.Up, code, code)]);
}
