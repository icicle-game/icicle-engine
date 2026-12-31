using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Icicle.Core;

namespace Icicle.Net;

/// <summary>How this machine stands to the other players.</summary>
public enum NetState
{
    /// <summary>The game is played by one, and nobody else can be in it.</summary>
    Alone,
    /// <summary>The relay was asked for a room. The game goes on until it begins anew in the room.</summary>
    Connecting,
    /// <summary>The game catches up with what the others have done; its player is not in it yet.</summary>
    Joining,
    /// <summary>The player is in the game with the others.</summary>
    Playing,
    /// <summary>The connection is gone and tried again. The game stands still meanwhile, and only its Systems of <c>Extract</c> run, which can say so.</summary>
    Returning,
}

/// <summary>
/// The game with other players over a network, as a parameter of a System. Every machine plays the whole game, and only what the
/// players do travels: a tick is a Step of 1/60 of a second, which all make with the same input. Played alone it is the same game with
/// one player.
/// </summary>
public sealed class NetSession : IResource<NetSession>, IStepSource
{
    /// <summary>Steps of one frame at most, when the game is a little behind.</summary>
    private const int MostSteps = 8;
    /// <summary>Ticks that may wait against a line that is not even.</summary>
    private const int InHand = 2;
    /// <summary>So many ticks behind, the game catches up as fast as it can.</summary>
    private const int FarBehind = 30;
    private const double CatchUpSeconds = 0.05;
    private const double TooSlowAfter = 10;
    private const double SteadyFor = 10;
    private const double SpareFor = 2;

    public static ResourceDefinition<NetSession> Definition { get; } = ResourceDefinition.DefineObject<NetSession>("icicle.net.Session", state: false);

    private readonly PluginContext _context;
    private readonly World _world;
    private readonly IHost _host;
    private readonly EngineLog _log;
    private readonly (int Least, int Most) _bounds;
    private readonly InputDefinition? _input;
    private readonly LocalInput _local;

    private Seat? _asking;
    private Seat? _seat;
    private volatile string? _notStarted;
    private double _due = 1;
    private bool _isHere;
    private bool _askedIn;
    private int _spare;
    private double _spareSince;

    // Of the input that is sent.
    private uint _sentUpTo;
    private readonly uint[] _sent = new uint[InputDefinition.MostBytes / 4];
    private uint _settledFrom;
    private double _steadySince;

    // Of catching up.
    private double _slowSince = double.NaN;
    private long _leastBehind;

    internal NetSession(PluginContext context, (int Least, int Most) bounds, InputDefinition? input, LocalInput local)
    {
        (_context, _world, _host, _log, _bounds, _input, _local) = (context, context.World, context.Host, context.Log, bounds, input, local);
        Delay = Math.Clamp(3, bounds.Least, bounds.Most);
        if ((_world.Resource<StartData>().Carried as ICarriesSeat)?.Take(input) is { } seat)
        {
            _seat = seat;
            _world.Resource<LocalPlayer>().Number = seat.Player;
            _steadySince = seat.Now;
        }
    }

    /// <summary>Whether this machine plays alone or with others.</summary>
    public NetState State => _asking is not null || _notStarted is not null ? NetState.Connecting
        : _seat is not { } seat ? NetState.Alone
        : seat.IsLost ? NetState.Returning
        : _isHere ? NetState.Playing : NetState.Joining;

    /// <summary>The name of the room, null when the game is played alone.</summary>
    public string? Room => (_seat ?? _asking)?.Room;

    /// <summary>Why there is no game with others, or none any more. It stays until the next try.</summary>
    public NetProblem Problem { get; private set; }

    /// <summary>The same as a sentence in English, null while there is no problem.</summary>
    public string? ProblemText { get; private set; }

    /// <summary>How many ticks later what a player does counts, so that it is with all by then. It follows the connection.</summary>
    public int Delay { get; private set; }

    /// <summary>How many ticks the others have played that this machine has not.</summary>
    public int Behind => _seat is { } seat ? (int)(seat.Received - seat.Played) : 0;

    /// <summary>
    /// Makes a room and begins the game anew in it, from its start Scene. Nothing waits for that: <see cref="State"/> and
    /// <see cref="Problem"/> tell how it went. Others come with <see cref="Join"/> at any time; a game that is to begin with all of them
    /// waits in its own Systems until they are here.
    /// </summary>
    /// <param name="address">That of the relay, such as <c>wss://play.example.org</c>.</param>
    /// <param name="room">A word that the players tell each other. Small and capital letters are the same.</param>
    /// <param name="players">How many may be in it, up to 8.</param>
    /// <param name="data">What every player finds in <see cref="StartData.Data"/>.</param>
    public void Create(string address, string room, int players, ReadOnlyMemory<byte> data = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(players, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(players, InputDefinition.MostPlayers);
        Ask(address, room, players, new StartData((uint)Random.Shared.NextInt64(1L << 32), data));
    }

    /// <summary>Joins a room that somebody has made, as <see cref="Create"/> does.</summary>
    public void Join(string address, string room) => Ask(address, room, 0, null);

    /// <summary>Leaves the room and begins the game anew, alone.</summary>
    public void Leave()
    {
        if (_notStarted is not null) return;
        Clear();
        _seat?.Dispose();
        _seat = null;
        _due = 0;
        Begin(new StartData((uint)Random.Shared.NextInt64(1L << 32)));
    }

    private void Ask(string address, string room, int players, StartData? start)
    {
        if (_seat is not null) throw new IcicleError(IcicleErrorCodes.BadState, $"This machine is in the room {Room} already.", hint: "Leave it first.");
        if (_input is null) throw new IcicleError(IcicleErrorCodes.BadState, "The game does not say what a player does.", hint: "Register a PlayerInput.");
        // It begins anew already.
        if (_notStarted is not null) return;
        Clear();
        // The Seat outlives this App, and keeps no more of it than the Host.
        var host = _host;
        room = room.Trim().ToUpperInvariant();
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var to) || to.Scheme is not ("ws" or "wss"))
            Fail(NetProblem.WrongAddress, $"\"{address}\" is no address of a relay, which begins with ws:// or wss://.");
        else if (room.Length == 0)
            Fail(NetProblem.WrongAddress, "The room has no name.");
        else if (Encoding.UTF8.GetByteCount(room) > Relay.RoomBytes)
            Fail(NetProblem.WrongAddress, $"The name of the room is too long: {Relay.RoomBytes} Latin letters are the most, or {Relay.RoomBytes / 3} Chinese ones.");
        else
            _asking = new Seat(() => host.Connect(to), () => (host.Now() ?? 0) / 1000, new(room, _host.Build ?? "", _input.Schema.Size, players, start));
    }

    private void Clear()
    {
        _asking?.Dispose();
        _asking = null;
        (Problem, ProblemText) = (NetProblem.None, null);
    }

    private void Fail(NetProblem problem, string text)
    {
        (Problem, ProblemText) = (problem, problem switch
        {
            NetProblem.NoRelay => $"The relay did not answer: {text}.",
            NetProblem.OtherBuild => $"The others play another version of the game: {(text.Length == 0 ? "their relay is of another engine" : $"theirs is {text}, and this is {_host.Build}")}.",
            NetProblem.NoSuchRoom => "There is no such room.",
            NetProblem.RoomTaken => "There is a room of this name already.",
            NetProblem.RoomFull => "The room is full.",
            NetProblem.RelayFull => "The relay has no room left.",
            NetProblem.ConnectionLost => $"The connection to the others is lost: {text}.",
            NetProblem.TooSlow => "This machine is too slow to keep up with the others.",
            NetProblem.WorldsDiffer => Differs(text),
            NetProblem.TimeUp => "The game has lasted as long as it can: an hour, or less when many players do much.",
            NetProblem.NotStarted => $"The game did not begin anew: {text}",
            NetProblem.Garbled => text.Length > 0 ? text : "The relay could not read what this machine sent, and closed the connection.",
            _ => text,
        });
        _log.Write(LogLevel.Warn, "net", ProblemText);
    }

    private static string Differs(string text) => text.Split(' ') is [var tick, var a, var b]
        ? $"The Worlds of the players {a} and {b} are not the same after tick {tick}, so the game cannot go on with both."
        : "The Worlds of the players are not the same, so the game cannot go on with all.";

    /// <summary>Has the Host put an App in the place of this one. A System may be running now, so nobody waits for it.</summary>
    private async void Begin(StartData start)
    {
        _notStarted = "";
        try
        {
            await _host.StartAgainAsync(start).ConfigureAwait(false);
        }
        catch (Exception wrong)
        {
            (start.Carried as Seat)?.Dispose();
            _notStarted = wrong.Message is { Length: > 0 } message ? message : wrong.GetType().Name;
        }
    }

    bool IStepSource.StandsStill => State == NetState.Returning;

    bool IStepSource.IsShared => _seat is not null;

    void IStepSource.Advance(double elapsed, MakeStep step)
    {
        if (_notStarted is { Length: > 0 } why)
        {
            _notStarted = null;
            Fail(NetProblem.NotStarted, why);
        }
        if (_asking is { } asking)
        {
            asking.Pump();
            if (asking.Over is { } over)
            {
                Clear();
                Fail(over.Problem, over.Text);
            }
            else if (asking.Start is { } start)
            {
                _asking = null;
                Begin(start);
            }
        }
        if (_seat is null) Alone(elapsed, step);
        else Together(_seat, elapsed, step);
    }

    /// <summary>Seals each tick at once.</summary>
    private void Alone(double elapsed, MakeStep step)
    {
        _due += elapsed / Relay.TickSeconds;
        // Rounded, so that a screen of 60 pictures gets one Step in each, however uneven they come.
        var count = (int)Math.Clamp(Math.Round(_due), 0, MostSteps);
        _due = Math.Min(_due - count, 1);
        for (var i = 1; i <= count; i++) step(Relay.TickSeconds, draw: i == count);
    }

    private void Together(Seat seat, double elapsed, MakeStep step)
    {
        seat.OnFrame?.Invoke(elapsed);
        seat.Pump();
        if (seat.Over is { } over)
        {
            // The game goes on for the one who is left; for its Systems the others have gone.
            seat.Dispose();
            _seat = null;
            _due = 1;
            Fail(over.Problem, over.Text);
            Alone(0, step);
            return;
        }
        if (_world.Resource<GameClock>() is { Paused: true } or { Scale: not 1 })
            throw new IcicleError(IcicleErrorCodes.BadState, "The GameClock was stopped or its speed changed on this machine, while the others play on.",
                hint: "Send the wish to pause in the input, and let a System of the game stand still for all.");

        if (Behind > FarBehind) CatchUp(seat, elapsed, step);
        else Keep(seat, elapsed, step);

        if (_isHere || _askedIn || seat.IsLost || Behind > InHand) return;
        _askedIn = true;
        seat.SendReady();
    }

    /// <summary>Plays what is due, and a little more while too much is waiting.</summary>
    private void Keep(Seat seat, double elapsed, MakeStep step)
    {
        _slowSince = double.NaN;
        _due += elapsed / Relay.TickSeconds;
        var count = Math.Clamp(Math.Max((int)Math.Round(_due), Behind - InHand), 0, Math.Min(Behind, MostSteps));
        // What did not come in time is due as soon as it is here, and no sooner than a tick after the last.
        _due = Math.Clamp(_due - count, -1, 1);
        for (var i = 1; i <= count && Play(seat, step, draw: i == count); i++) Send(seat);
        // What waits all the time makes the player wait and hides nothing.
        _spare = Math.Min(_spare, Behind);
        if (seat.Now - _spareSince <= SpareFor) return;
        if (_spare > 0) _due++;
        (_spare, _spareSince) = (int.MaxValue, seat.Now);
    }

    private void CatchUp(Seat seat, double elapsed, MakeStep step)
    {
        var began = Stopwatch.GetTimestamp();
        while (Behind > 1 && Stopwatch.GetElapsedTime(began).TotalSeconds < CatchUpSeconds)
        {
            if (!Play(seat, step, draw: false)) return;
        }
        Play(seat, step, draw: true);
        if (double.IsNaN(_slowSince) || Behind < _leastBehind) (_slowSince, _leastBehind) = (seat.Now, Behind - Behind / 20);
        else if (seat.Now - _slowSince > TooSlowAfter) seat.End(NetProblem.TooSlow, "");
    }

    /// <summary>Makes the Step of the next tick; false while Assets are loading, which come into the World of each player in the same tick.</summary>
    private bool Play(Seat seat, MakeStep step, bool draw)
    {
        if (_world.Resource<AssetStore>().IsLoading) return false;
        _world.Resource<InputFrameStore>().Queue([new PlayersInputEvent(seat.Player, seat.TakeTick())]);
        step(Relay.TickSeconds, draw);
        seat.OnPlayed?.Invoke(seat.Played, _context);
        return true;
    }

    /// <summary>Sends what the player does, for the tick that comes so much later that it is with all by then.</summary>
    private void Send(Seat seat)
    {
        if (!_isHere && !_askedIn) return;
        var row = _local.Row.AsSpan();
        Follow(seat, row.SequenceEqual(_sent));
        for (var tick = Math.Max(_sentUpTo, seat.Played) + 1; tick <= seat.Played + Delay; tick++)
        {
            seat.SendInput(tick, MemoryMarshal.AsBytes(row)[.._input!.Schema.Size]);
            _sentUpTo = tick;
        }
        row.CopyTo(_sent);
        if (_isHere && seat.Played % Relay.HashEvery == 0) seat.SendHash(seat.Played, HashOf(_world));
    }

    internal static ulong HashOf(World world) =>
        ulong.Parse(WorldHasher.Compute(world, world.Resource<AssetStore>().ResolveCanonicalForHash).Hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>Makes the delay as long as the connection needs. It gets shorter only when that skips nothing the player did.</summary>
    private void Follow(Seat seat, bool unchanged)
    {
        var early = seat.Early;
        seat.Early = null;
        // What is told of an input that was sent before the last change says nothing of the delay now.
        if (early is null || seat.Received < _settledFrom) return;
        if (early < 0)
        {
            Delay = Math.Min(Delay - early.Value, _bounds.Most);
            _settledFrom = seat.Played + (uint)Delay;
        }
        if (early < 2) _steadySince = seat.Now;
        else if (unchanged && Delay > _bounds.Least && seat.Now - _steadySince > SteadyFor)
        {
            Delay--;
            _steadySince = seat.Now;
        }
    }

    /// <summary>Puts what the players do in this tick into the World: what the relay has sealed, or the one player there is.</summary>
    internal void Seal()
    {
        var player = _world.Resource<LocalPlayer>();
        var sealedTick = _world.Resource<InputFrameStore>().Events.OfType<PlayersInputEvent>().LastOrDefault();
        if (sealedTick is not null)
        {
            var bytes = _input?.Schema.Size ?? 0;
            if (sealedTick.Player is 0 or > InputDefinition.MostPlayers || !Tick.TryRead(sealedTick.Data.Span, bytes, out var tick, out var length) || length != sealedTick.Data.Length)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "The input of the players is of another version of the game.");
            player.Number = sealedTick.Player;
            _input?.Next(_world, tick);
            var isHere = (tick.Here >> (int)(player.Number - 1) & 1) != 0;
            // Who was away for long has to ask again.
            if (isHere != _isHere) (_isHere, _askedIn) = (isHere, false);
            return;
        }
        var me = (byte)(1 << (int)(player.Number - 1));
        _input?.Next(_world, new Tick(me, me, MemoryMarshal.AsBytes(_local.Row.AsSpan())[..(_input?.Schema.Size ?? 0)]));
    }

    internal void Dispose()
    {
        _asking?.Dispose();
        _seat?.Dispose();
    }
}
