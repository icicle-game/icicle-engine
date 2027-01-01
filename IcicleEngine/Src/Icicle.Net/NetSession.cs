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
    private const double SteadyWithin = 2;
    /// <summary>What of the time of a picture may go into Steps that are made again.</summary>
    private const double AgainSeconds = 0.008;

    public static ResourceDefinition<NetSession> Definition { get; } = ResourceDefinition.DefineObject<NetSession>("icicle.net.Session", state: false);

    private readonly PluginContext _context;
    private readonly World _world;
    private readonly IHost _host;
    private readonly EngineLog _log;
    private readonly NetOptions _options;
    private readonly InputDefinition? _input;
    private readonly LocalInput _local;

    private Seat? _asking;
    private Seat? _seat;
    private volatile string? _notStarted;
    private double _due = 1;
    private bool _isHere;
    private bool _askedIn;
    // Null where nothing is played before it is sealed.
    private readonly Foresight? _foresight;
    // By how many ticks the input has to be ahead of what is sealed, and how many of them the game is ahead itself.
    private int _reach = 3;
    private int _lead;
    // The most that this machine can be ahead, for after a wrong guess it makes so many Steps again in one picture.
    private int _affordable;
    private int _again;
    private double _againSeconds;
    private int _leastWanted;
    private int _mostWanted;
    private double _wantedSince;

    // Of the input that is sent.
    private uint _sentUpTo;
    private readonly uint[] _sent = new uint[InputDefinition.MostBytes / 4];
    private double _steadySince;
    private int _leastEarly = int.MaxValue;

    // Of catching up.
    private double _slowSince = double.NaN;
    private long _leastBehind;

    internal NetSession(PluginContext context, NetOptions options, InputDefinition? input, LocalInput local)
    {
        (_context, _world, _host, _log, _options, _input, _local) = (context, context.World, context.Host, context.Log, options, input, local);
        if ((_world.Resource<StartData>().Carried as ICarriesSeat)?.Take(input) is { } seat)
        {
            _seat = seat;
            _world.Resource<LocalPlayer>().Number = seat.Player;
            _steadySince = seat.Now;
            if (options.Ahead > 0 && input is not null && !seat.IsInTurns) _foresight = new(context, seat, input, local, options.Ahead);
            if (_foresight is not null) _affordable = options.Ahead;
        }
        // It goes back over nothing, but what only this machine has is told apart here too, and the same way for one who plays alone or again.
        if (_foresight is null) context.App.GoOver(0);
        Reach(3);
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

    /// <summary>How many ticks are sealed that this machine has not played.</summary>
    public int Behind => _seat is { } seat ? (int)Math.Max(0, (long)seat.Received - Played(seat)) : 0;

    /// <summary>How many ticks this machine has played that are not sealed: what the others do in them is guessed.</summary>
    public int Ahead => _foresight?.Count ?? 0;

    /// <summary>How often the others did something else than was guessed, so that this machine went back and played on from there.</summary>
    public int Corrections => _foresight?.Corrections ?? 0;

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
        for (var i = 1; i <= count; i++) step(new(Relay.TickSeconds, Draw: i == count));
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
            _foresight?.Stop();
            Fail(over.Problem, over.Text);
            Alone(0, step);
            return;
        }
        if (_world.Resource<GameClock>() is { Paused: true } or { Scale: not 1 })
            throw new IcicleError(IcicleErrorCodes.BadState, "The GameClock was stopped or its speed changed on this machine, while the others play on.",
                hint: "Send the wish to pause in the input, and let a System of the game stand still for all.");

        _foresight?.Settle();
        if (_foresight is not null) Here(_foresight.IsHere);
        if (Behind > FarBehind) CatchUp(seat, elapsed, step);
        else Keep(seat, elapsed, step);

        if (_foresight is not null) Here(_foresight.IsHere);
        if (_isHere || _askedIn || seat.IsLost || Behind > InHand) return;
        _askedIn = true;
        seat.SendReady();
    }

    /// <summary>The last tick played.</summary>
    private uint Played(Seat seat) => _foresight?.Played ?? seat.Played;

    private void Here(bool isHere)
    {
        // Who was away for long has to ask again.
        if (isHere == _isHere) return;
        (_isHere, _askedIn) = (isHere, false);
        if (isHere) _due += _lead;
    }

    /// <summary>Plays what is due, and a little more while too much is waiting.</summary>
    private void Keep(Seat seat, double elapsed, MakeStep step)
    {
        _slowSince = double.NaN;
        _due += elapsed / Relay.TickSeconds;
        // After it went back, the game first comes to where it was.
        var again = _foresight is { } foresight ? (int)(foresight.Seen - foresight.Played) : 0;
        var seen = Played(seat) + again;
        var most = seat.Received + (_isHere ? _affordable : 0);
        int Wanted() => (int)(seat.Received + (_isHere ? _lead : 0) - (_foresight?.Seen ?? seat.Played));
        var count = (int)Math.Clamp(Math.Max(Math.Round(_due), Wanted() - InHand), 0, Math.Clamp(most - seen, 0, MostSteps));
        // What did not come in time is due as soon as it is here, and no sooner than a tick after the last.
        _due = Math.Clamp(_due - count, -1, 1);
        count += again;
        var began = seat.Now;
        // The last one made again may be one that could not be guessed: there is no picture of it, and there may be none of the next.
        for (var i = 1; i <= count && Play(seat, step, draw: i == count || i == again, mayGuess: _isHere, sends: true); i++)
        {
            if (i == again) (_again, _againSeconds) = (_again + again, _againSeconds + seat.Now - began);
        }
        // What waits all the time makes the player wait and hides nothing.
        (_leastWanted, _mostWanted) = (Math.Min(_leastWanted, Wanted()), Math.Max(_mostWanted, Wanted()));
        if (seat.Now - _wantedSince <= SteadyWithin) return;
        if (_leastWanted > 0) _due++;
        else if (_mostWanted < 0) _due--;
        if (_again > 0)
        {
            var affordable = Math.Clamp((int)(AgainSeconds * _again / Math.Max(_againSeconds, 1e-9)), 1, _options.Ahead);
            // One more at a time, since each has the picture leap a little.
            _affordable = Math.Min(affordable, _affordable + 1);
            Reach(_reach);
            (_again, _againSeconds) = (0, 0);
        }
        (_leastWanted, _mostWanted, _wantedSince) = (int.MaxValue, int.MinValue, seat.Now);
    }

    private void CatchUp(Seat seat, double elapsed, MakeStep step)
    {
        var began = Stopwatch.GetTimestamp();
        while (Behind > 1 && Stopwatch.GetElapsedTime(began).TotalSeconds < CatchUpSeconds)
        {
            if (!Play(seat, step, draw: false, mayGuess: false, sends: false)) return;
        }
        Play(seat, step, draw: true, mayGuess: false, sends: false);
        if (double.IsNaN(_slowSince) || Behind < _leastBehind) (_slowSince, _leastBehind) = (seat.Now, Behind - Behind / 20);
        else if (seat.Now - _slowSince > TooSlowAfter) seat.End(NetProblem.TooSlow, "");
    }

    /// <summary>Makes the Step of the next tick; false while Assets are loading, which come into the World of each player in the same tick, and when it cannot be guessed.</summary>
    private bool Play(Seat seat, MakeStep step, bool draw, bool mayGuess, bool sends)
    {
        bool isPlayed;
        if (_foresight is { } foresight)
        {
            var seen = foresight.Seen;
            isPlayed = foresight.Play(step, draw, mayGuess);
            // What the player does in a tick is read once, also when the tick itself came to nothing.
            if (sends && foresight.Seen > seen) Send(seat, foresight.Seen, foresight.Seen > seat.Played ? foresight.Seen : foresight.Seen + 1);
            return isPlayed;
        }
        if (_world.Resource<AssetStore>().IsLoading) return false;
        var tick = seat.TakeTick();
        Here((tick.Span[0] >> (int)(seat.Player - 1) & 1) != 0);
        _world.Resource<InputFrameStore>().Queue([new PlayersInputEvent(seat.Player, tick)]);
        step(new(Relay.TickSeconds, draw));
        seat.OnPlayed?.Invoke(seat.Played, _context, true);
        if (!sends) return true;
        Send(seat, seat.Played, seat.Played + 1);
        if (_isHere && seat.Played % Relay.HashEvery == 0) seat.SendHash(seat.Played, HashOf(_world));
        return true;
    }

    /// <summary>Sends what the player did in <paramref name="tick"/>, for the tick that comes so much later that it is with all by then.</summary>
    /// <param name="first">The first tick that it can count for.</param>
    private void Send(Seat seat, uint tick, uint first)
    {
        if (!_isHere && !_askedIn) return;
        var row = _local.Row.AsSpan();
        var isSame = row.SequenceEqual(_sent);
        Follow(seat, tick, isSame);
        // What a shorter delay leaves out is only what is as before. Anything else comes after what was sent.
        var last = isSame ? tick + (uint)Delay : Math.Max(tick + (uint)Delay, _sentUpTo + 1);
        for (var to = Math.Max(_sentUpTo + 1, first); to <= last; to++)
        {
            seat.SendInput(to, MemoryMarshal.AsBytes(row)[.._input!.Schema.Size]);
            _foresight?.Sent(to, row);
            _sentUpTo = to;
        }
        row.CopyTo(_sent);
    }

    internal static ulong HashOf(World world) =>
        ulong.Parse(WorldHasher.Compute(world).Hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>Has the input as far ahead as the connection needs. It gets less only when that skips nothing the player did.</summary>
    private void Follow(Seat seat, uint tick, bool unchanged)
    {
        var early = seat.Early;
        seat.Early = null;
        if (early is null) return;
        if (early < 0)
        {
            var lead = _lead;
            Reach(_reach - early.Value);
            seat.EarlyFrom = (uint)(tick + _lead - lead + Delay);
        }
        _leastEarly = Math.Min(_leastEarly, early.Value);
        // What was sent for a longer delay is still under way, and tells nothing of this one.
        if (early < 2 || _sentUpTo >= tick + Delay) (_steadySince, _leastEarly) = (seat.Now, int.MaxValue);
        else if ((unchanged || Delay == _options.LeastDelay) && seat.Now - _steadySince > SteadyFor)
        {
            // The player does not see the delay go. Where the game is ahead itself, the picture halts for a tick each time.
            Reach(_reach - Math.Clamp(Delay - _options.LeastDelay, 1, _leastEarly - 1));
            (_steadySince, _leastEarly) = (seat.Now, int.MaxValue);
        }
    }

    /// <summary>The game is ahead as far as it may and can be, and what is still missing the player has to wait.</summary>
    private void Reach(int ticks)
    {
        _reach = Math.Clamp(ticks, Math.Max(1, _options.LeastDelay), _options.MostDelay + _affordable);
        var lead = Math.Clamp(_reach - _options.LeastDelay, 0, _affordable);
        _due += lead - _lead;
        (_lead, Delay) = (lead, _reach - lead);
    }

    /// <summary>Puts what the players do in this tick into the World: what the relay has sealed, or the one player there is.</summary>
    internal void Seal()
    {
        var player = _world.Resource<LocalPlayer>();
        var sealedTick = _foresight is not null ? _foresight.Now() : _world.Resource<InputFrameStore>().Events.OfType<PlayersInputEvent>().LastOrDefault();
        if (sealedTick is not null)
        {
            var bytes = _input?.Schema.Size ?? 0;
            if (sealedTick.Player is 0 or > InputDefinition.MostPlayers || !Tick.TryRead(sealedTick.Data.Span, bytes, out var tick, out var length) || length != sealedTick.Data.Length)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "The input of the players is of another version of the game.");
            player.Number = sealedTick.Player;
            _input?.Next(_world.GetResourceWords(_input.Players), tick);
            return;
        }
        var me = (byte)(1 << (int)(player.Number - 1));
        _input?.Next(_world.GetResourceWords(_input.Players), new Tick(me, me, MemoryMarshal.AsBytes(_local.Row.AsSpan())[..(_input?.Schema.Size ?? 0)]));
    }

    internal void Dispose()
    {
        _asking?.Dispose();
        _seat?.Dispose();
    }
}
