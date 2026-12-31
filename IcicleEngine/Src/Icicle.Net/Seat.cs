using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// The place of this machine in a room of the relay: the connection to it, and the ticks that have come and are not played yet. It
/// goes from the App that asked for it to the one that plays the game.
/// </summary>
internal sealed class Seat : IDisposable, ICarriesSeat
{
    private const double AnswerWithin = 10;
    private const double ReturnWithin = 30;
    private const double TryAgainAfter = 1;
    private const double SilentUntilLost = 5;
    private const int MostWaitingBytes = 64 << 20;

    /// <summary>Who one is, for the first message.</summary>
    /// <param name="Create">Also what the game begins with, null to join.</param>
    internal sealed record Application(string Room, string Build, int InputBytes, int Players = 0, StartData? Create = null);

    private readonly Func<IHostConnection> _connect;
    private readonly Func<double> _now;
    private readonly Application _application;
    private readonly Queue<ReadOnlyMemory<byte>> _ticks = [];
    private int _tickAt;
    private long _waitingBytes;
    private IHostConnection _line;
    private bool _said;
    private double _since;
    private double _lostAt;
    private double _heardAt;
    private bool _isWelcome;
    private bool _isReady;
    private ulong _key;
    private bool _taken;
    private bool _gone;

    /// <param name="now">The time in seconds.</param>
    public Seat(Func<IHostConnection> connect, Func<double> now, Application application)
    {
        (_connect, _now, _application) = (connect, now, application);
        _since = now();
        _line = connect();
    }

    public string Room => _application.Room;

    /// <summary>The number of the player, 0 until the relay has answered.</summary>
    public uint Player { get; private set; }

    /// <summary>What the game begins with, once the relay has answered.</summary>
    public StartData? Start { get; private set; }

    /// <summary>The last tick that has come.</summary>
    public uint Received { get; private set; }

    /// <summary>The last tick that was taken to be played.</summary>
    public uint Played { get; private set; }

    /// <summary>Whether the connection is gone and is tried again.</summary>
    public bool IsLost { get; private set; }

    /// <summary>By how many ticks the input was early that the relay got last, null when it told of none since this was read.</summary>
    public int? Early { get; set; }

    /// <summary>The first tick whose input <see cref="Early"/> tells of. That for earlier ones was sent before the delay was what it is now.</summary>
    public uint EarlyFrom { get; set; }

    public (NetProblem Problem, string Text)? Over { get; private set; }

    /// <summary>What runs in each frame, with the seconds since the one before, for one that keeps the time of several.</summary>
    public Action<double>? OnFrame { get; init; }

    /// <summary>What runs after each tick was played, for one that compares the Worlds of several, and whether it is sealed. One that is not may be played again.</summary>
    public Action<uint, PluginContext, bool>? OnPlayed { get; init; }

    /// <summary>What runs once a tick is sealed as it was played, with what plays it once more to look at it, after which the game cannot go on.</summary>
    public Action<uint, Action>? OnSettled { get; init; }

    /// <summary>Whether a frame of the App is to be one tick and no other, so that nothing is played before it is sealed.</summary>
    public bool IsInTurns { get; init; }

    public double Now => _now();

    /// <summary>Whether nobody plays on it any more.</summary>
    public bool IsOver => _gone || Over is not null;

    Seat? ICarriesSeat.Take(InputDefinition? input)
    {
        if (_taken) return null;
        _taken = true;
        return this;
    }

    /// <summary>Takes in what has come, and connects again when the connection is gone.</summary>
    public void Pump()
    {
        if (Over is not null) return;
        var time = _now();
        while (Over is null && _line.TryReceive(out var message))
        {
            _heardAt = time;
            if (!Read(message)) End(NetProblem.Garbled, "The relay sent what is no message of the game.");
        }
        if (Over is not null) return;
        // To one who is ready it sends 60 times in a second. That a cable was pulled, the system says only after many minutes.
        if (_isReady && !IsLost && time - _heardAt > SilentUntilLost)
        {
            (IsLost, _lostAt) = (true, time);
            Connect(time);
        }
        if (IsLost && time - _lostAt > ReturnWithin)
        {
            End(NetProblem.ConnectionLost, _line.Problem ?? "the relay does not answer");
            return;
        }
        switch (_line.State)
        {
            case ConnectionState.Open when !_said:
                _said = true;
                _since = time;
                _line.Send(Hello().Message);
                break;
            case ConnectionState.Closed when Player == 0:
                End(NetProblem.NoRelay, _line.Problem ?? "the connection was closed");
                break;
            case ConnectionState.Closed:
                if (!IsLost) (IsLost, _lostAt) = (true, time);
                if (time - _since > TryAgainAfter) Connect(time);
                break;
            default:
                if ((Player != 0 && !IsLost) || time - _since <= AnswerWithin) break;
                if (Player == 0) End(NetProblem.NoRelay, "it did not answer");
                else Connect(time);
                break;
        }
    }

    private void Connect(double time)
    {
        _line.Dispose();
        (_line, _said, _isWelcome, _since) = (_connect(), false, false, time);
    }

    private Writer Hello()
    {
        var hello = new Writer(ToRelay.Hello).Byte(Relay.Protocol).Byte(_application.Create is null || Player != 0 ? 0 : 1).Text(_application.Room, Relay.RoomBytes)
            .Text(_application.Build, Relay.BuildBytes).Byte(_application.InputBytes).ULong(_key).UInt(Received);
        return _application.Create is { } start && Player == 0 ? hello.Byte(_application.Players).UInt(start.Seed).Bytes(start.Data.Span) : hello;
    }

    private bool Read(ReadOnlyMemory<byte> message)
    {
        var reader = new Reader(message.Span);
        if (!reader.Byte(out var kind)) return false;
        switch ((ToPlayer)kind)
        {
            case ToPlayer.Welcome:
                if (_isWelcome || !reader.Byte(out var player) || player is 0 or > InputDefinition.MostPlayers || !reader.ULong(out var key) || !reader.UInt(out var seed) ||
                    !reader.UInt(out _) || reader.Rest.Length > StartData.MaxBytes || (Player != 0 && Player != player)) return false;
                Start ??= new StartData(seed, reader.Rest.ToArray()) { Carried = this };
                (Player, _key, IsLost, _isWelcome) = (player, key, false, true);
                return true;
            case ToPlayer.Ticks:
                if (!_isWelcome || !reader.Byte(out var early) || !reader.UInt(out var first) || first != Received + 1 || reader.Rest.IsEmpty) return false;
                var ticks = message[^reader.Rest.Length..];
                for (var at = 0; at < ticks.Length; Received++)
                {
                    if (!Tick.TryRead(ticks.Span[at..], _application.InputBytes, out _, out var length)) return false;
                    at += length;
                }
                if ((_waitingBytes += ticks.Length) > MostWaitingBytes) return false;
                _ticks.Enqueue(ticks);
                if ((sbyte)early != sbyte.MaxValue && Received + (sbyte)early >= EarlyFrom) Early = Math.Min(Early ?? sbyte.MaxValue, (sbyte)early);
                return true;
            case ToPlayer.Over:
                if (!reader.Byte(out var why) || !reader.Text(255, out var text)) return false;
                if (Player != 0 && why == (byte)NetProblem.NoSuchRoom) End(NetProblem.ConnectionLost, "the room has ended meanwhile, or somebody else has taken the place");
                else End(Enum.IsDefined((NetProblem)why) ? (NetProblem)why : NetProblem.Garbled, text);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The next tick to play. It has to have come.</summary>
    public ReadOnlyMemory<byte> TakeTick()
    {
        var ticks = _ticks.Peek();
        Tick.TryRead(ticks.Span[_tickAt..], _application.InputBytes, out _, out var length);
        var tick = ticks.Slice(_tickAt, length);
        _tickAt += length;
        _waitingBytes -= length;
        Played++;
        if (_tickAt < ticks.Length) return tick;
        _ticks.Dequeue();
        _tickAt = 0;
        return tick;
    }

    public void SendReady()
    {
        (_isReady, _heardAt) = (true, _now());
        _line.Send(new Writer(ToRelay.Ready).Message);
    }

    public void SendInput(uint tick, ReadOnlySpan<byte> input) => Tell(new Writer(ToRelay.Input).UInt(tick).Bytes(input));

    public void SendHash(uint tick, ulong hash) => Tell(new Writer(ToRelay.Hash).UInt(tick).ULong(hash));

    // A game that is ahead plays on for some ticks when the connection is gone, and a new one begins with who one is.
    private void Tell(Writer message)
    {
        if (_isWelcome) _line.Send(message.Message);
    }

    /// <summary>Ends the game for this machine; the relay hears nothing of it but that the connection is gone.</summary>
    public void End(NetProblem problem, string text) => Over ??= (problem, text);

    /// <summary>Leaves the room for good.</summary>
    public void Dispose()
    {
        if (!IsOver && Player != 0) _line.Send(new Writer(ToRelay.Bye).Message);
        _gone = true;
        _line.Dispose();
    }
}
