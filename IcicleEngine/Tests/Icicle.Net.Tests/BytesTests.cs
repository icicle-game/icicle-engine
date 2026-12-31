using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Whatever comes over a connection, the relay and the others go on, and nothing grows without an end.</summary>
public sealed class BytesTests
{
    private sealed class Wire : IRelayLine
    {
        public List<byte[]> Sent { get; } = [];
        public bool Closed { get; private set; }
        public bool IsStuck { get; init; }
        public int Waiting => IsStuck ? Sent.Sum(static message => message.Length) : 0;
        public void Send(ReadOnlySpan<byte> message) => Sent.Add(message.ToArray());
        public void Close() => Closed = true;
    }

    private static byte[] Hello(string room = "SEA", int inputBytes = 8, int places = 2, bool create = true, ulong key = 0, uint tick = 0)
    {
        var hello = new Writer(ToRelay.Hello).Byte(1).Byte(create ? 1 : 0).Text(room, 32).Text("build 1", 64).Byte(inputBytes).ULong(key).UInt(tick);
        return (create ? hello.Byte(places).UInt(5) : hello).Message.ToArray();
    }

    private static readonly byte[] Ready = new Writer(ToRelay.Ready).Message.ToArray();
    private static byte[] Input(uint tick, byte what) => new Writer(ToRelay.Input).UInt(tick).Bytes([what, 0, 0, 0, 0, 0, 0, 0]).Message.ToArray();

    private double _now = 50;

    private void Pass(Relay relay, double seconds)
    {
        for (var end = _now + seconds; _now < end; _now += 1.0 / 60) relay.Advance();
    }

    [Fact]
    public void RandomAndCutOffMessagesCloseOnlyTheirOwnConnection()
    {
        var relay = new Relay(() => _now);
        var good = new Wire();
        var player = relay.Enter(good)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        var random = new Random(3);
        byte[][] whole = [Hello("LAKE"), Hello(create: false), Ready, Input(3, 1), new Writer(ToRelay.Hash).UInt(60).ULong(9).Message.ToArray(), new Writer(ToRelay.Bye).Message.ToArray()];
        for (var i = 0; i < 20_000; i++)
        {
            var guest = relay.Enter(new Wire());
            if (guest is null) break;
            for (var k = random.Next(4); k >= 0; k--)
            {
                byte[] message;
                if (random.Next(3) == 0) random.NextBytes(message = new byte[random.Next(60)]);
                else
                {
                    message = random.GetItems(whole, 1)[0];
                    if (random.Next(2) == 0) message = message[..random.Next(message.Length + 1)];
                    else if (message.Length > 1) (message = [.. message])[random.Next(message.Length)] = (byte)random.Next(256);
                }
                relay.Receive(guest, message);
            }
            if (random.Next(2) == 0) relay.Leave(guest);
            _now += 0.002;
            relay.Advance();
        }
        Assert.False(good.Closed);
        Assert.InRange(relay.Rooms, 1, Relay.MostRooms);
        Assert.InRange(relay.Guests, 1, Relay.MostGuests);
        var before = good.Sent.Count;
        relay.Receive(player, Ready);
        Pass(relay, 1);
        Assert.InRange(good.Sent.Count - before, 59, 62);
    }

    [Fact]
    public void OneWhoSendsMoreThanAPlayerDoesIsClosed()
    {
        var relay = new Relay(() => _now);
        var (many, large) = (new Wire(), new Wire());
        var guest = relay.Enter(many)!;
        relay.Receive(guest, Hello());
        // As many as a player has to say in the ten seconds after which one counts as gone.
        for (var i = 1; i < 660; i++) relay.Receive(guest, Ready);
        Assert.False(many.Closed);
        relay.Receive(guest, Ready);
        Assert.True(many.Closed);
        relay.Receive(relay.Enter(large)!, new byte[Relay.MostBytes + 1]);
        Assert.True(large.Closed);
    }

    [Fact]
    public void WhatAPlayerDidWhileTheLineStoodStillComesAtOnceAndIsTaken()
    {
        var relay = new Relay(() => _now);
        var wire = new Wire();
        var player = relay.Enter(wire)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        Pass(relay, 9);
        for (var i = 1; i <= 9 * 60; i++) relay.Receive(player, Input((uint)i, 1));
        Assert.False(wire.Closed);
    }

    [Fact]
    public void ItTakesSoManyRoomsAndConnectionsAndNoMore()
    {
        var relay = new Relay(() => _now);
        for (var i = 0; i < 100; i++) relay.Receive(relay.Enter(new Wire())!, Hello($"R{i}"));
        var (late, last) = (new Wire(), new Wire());
        relay.Receive(relay.Enter(late)!, Hello("LATE"));
        Assert.Equal(((byte)ToPlayer.Over, (byte)NetProblem.RelayFull), (Assert.Single(late.Sent)[0], late.Sent[0][1]));
        for (var i = 100; i < 900; i++) Assert.NotNull(relay.Enter(new Wire()));
        Assert.Null(relay.Enter(last));
        Assert.True(last.Closed);
        Assert.Equal((100, 900), (relay.Rooms, relay.Guests));
    }

    [Fact]
    public void WhatDoesNotFitTheRoomIsNotLetIn()
    {
        var relay = new Relay(() => _now);
        var (first, other, early) = (new Wire(), new Wire(), new Wire());
        var player = relay.Enter(first)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        Pass(relay, 1);
        relay.Receive(relay.Enter(other)!, Hello(inputBytes: 12, create: false));
        Assert.Equal((byte)NetProblem.OtherBuild, Assert.Single(other.Sent)[1]);
        // With the key of the first, and more ticks than there have been.
        relay.Receive(relay.Enter(early)!, Hello(create: false, key: BitConverter.ToUInt64(first.Sent[0], 2), tick: 5000));
        Assert.Equal((byte)NetProblem.Garbled, Assert.Single(early.Sent)[1]);
        Assert.False(first.Closed);
    }

    [Fact]
    public void AHashOfATickToComeIsNotKept()
    {
        var relay = new Relay(() => _now);
        var wire = new Wire();
        var player = relay.Enter(wire)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        void Say(ulong hash) => relay.Receive(player, new Writer(ToRelay.Hash).UInt(120).ULong(hash).Message.ToArray());
        Say(1);
        Pass(relay, 2.5);
        Say(2);
        Assert.False(wire.Closed);
        // What it has kept counts.
        Say(3);
        Assert.Equal((byte)NetProblem.WorldsDiffer, wire.Sent[^1][1]);
    }

    [Fact]
    public void OneWhoSaysNothingIsClosed()
    {
        var relay = new Relay(() => _now);
        var (silent, gone) = (new Wire(), new Wire());
        relay.Enter(silent);
        Pass(relay, 4.9);
        Assert.False(silent.Closed);
        Pass(relay, 0.2);
        Assert.True(silent.Closed);

        var player = relay.Enter(gone)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        Pass(relay, 59);
        Assert.False(gone.Closed);
        Pass(relay, 2);
        Assert.True(gone.Closed);
        Assert.Equal((0, 0), (relay.Rooms, relay.Guests));
    }

    [Fact]
    public void WhatWaitsForASlowConnectionHasALimit()
    {
        var relay = new Relay(() => _now);
        var (player, slow) = (new Wire(), new Wire { IsStuck = true });
        var (a, b) = (relay.Enter(player)!, relay.Enter(slow)!);
        relay.Receive(a, Hello(inputBytes: 8));
        relay.Receive(b, Hello(create: false));
        relay.Receive(a, Ready);
        for (var i = 0; i < 60 * 60 * 20; i++)
        {
            if (i % 60 == 0) relay.Receive(b, Ready);
            relay.Receive(a, Input((uint)i + 1, (byte)i));
            _now += 1.0 / 60;
            relay.Advance();
        }
        Assert.InRange(slow.Waiting, 100_000, 200_000);
    }

    [Fact]
    public void AGameEndsAfterAnHour()
    {
        var relay = new Relay(() => _now);
        var wire = new Wire();
        var player = relay.Enter(wire)!;
        relay.Receive(player, Hello());
        for (var i = 0; i < 60 * 60 * 60 + 2; i++)
        {
            if (i % 60 == 0) relay.Receive(player, Ready);
            _now += 1.0 / 60;
            relay.Advance();
        }
        Assert.True(wire.Closed);
        Assert.Equal((byte)NetProblem.TimeUp, wire.Sent[^1][1]);
        Assert.Equal(0, relay.Rooms);
    }

    /// <summary>What is kept of a room is 16 MB at most, which eight players who never rest fill sooner.</summary>
    [Fact]
    public void AGameEndsSoonerWhenManyDoMuch()
    {
        var relay = new Relay(() => _now);
        var wires = Enumerable.Range(0, 8).Select(static _ => new Wire { IsStuck = true }).ToArray();
        var guests = wires.Select(wire => relay.Enter(wire)!).ToArray();
        for (var i = 0; i < 8; i++)
        {
            relay.Receive(guests[i], Hello(inputBytes: 32, places: 8, create: i == 0));
            relay.Receive(guests[i], Ready);
        }
        var ticks = 0u;
        var input = new byte[32];
        for (; relay.Rooms == 1 && ticks < 60 * 60 * 60; ticks++)
        {
            input[0]++;
            foreach (var guest in guests) relay.Receive(guest, new Writer(ToRelay.Input).UInt(ticks + 1).Bytes(input).Message);
            _now += 1.0 / 60;
            relay.Advance();
        }
        Assert.InRange(ticks, 16u * 1024 * 1024 / 258, 16u * 1024 * 1024 / 258 + 70);
        Assert.All(wires, static wire => Assert.Equal((byte)NetProblem.TimeUp, wire.Sent[^1][1]));
    }

    [Fact]
    public void ARelayThatSleptDoesNotMakeUpForIt()
    {
        var relay = new Relay(() => _now);
        var wire = new Wire();
        var player = relay.Enter(wire)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        Pass(relay, 1);
        relay.Receive(player, Ready);
        var before = wire.Sent.Sum(static message => message.Length);
        _now += 50;
        relay.Advance();
        // One tick of two bytes, or two.
        Assert.InRange(wire.Sent.Sum(static message => message.Length) - before, 8, 20);
    }

    /// <summary>The connection before may be one that broke, which the relay has not noticed yet.</summary>
    [Fact]
    public void WhoComesBackTakesThePlaceOfTheConnectionBefore()
    {
        var relay = new Relay(() => _now);
        var (first, again) = (new Wire(), new Wire());
        var player = relay.Enter(first)!;
        relay.Receive(player, Hello());
        relay.Receive(player, Ready);
        Pass(relay, 1);
        relay.Receive(relay.Enter(again)!, Hello(create: false, key: BitConverter.ToUInt64(first.Sent[0], 2), tick: 30));
        Assert.Equal((true, false, 1), (first.Closed, again.Closed, relay.Guests));
        Assert.Equal(first.Sent[0][..10], again.Sent[0][..10]);
    }

    [Fact]
    public void WhatOneHasSaidOfATickStays()
    {
        var relay = new Relay(() => _now);
        var wire = new Wire();
        var player = relay.Enter(wire)!;
        relay.Receive(player, Hello(inputBytes: 8));
        relay.Receive(player, Ready);
        _now += 1.0 / 60;
        relay.Advance();
        relay.Receive(player, Input(2, 5));
        relay.Receive(player, Input(2, 6));
        _now += 1.0 / 60;
        relay.Advance();
        // The kind, how early it was, the number of the tick, who is here, who has done something else, and what.
        Assert.Equal(new byte[] { 2, 0, 2, 0, 0, 0, 1, 1, 5 }, wire.Sent[^1][..9]);
    }

    /// <summary>A relay that is none.</summary>
    private sealed class Liar(Func<byte[]?> next) : IHostConnection
    {
        public ConnectionState State => ConnectionState.Open;
        public string? Problem => null;
        public void Send(ReadOnlySpan<byte> message) { }
        public void Dispose() { }

        public bool TryReceive(out ReadOnlyMemory<byte> message)
        {
            var bytes = next();
            message = bytes;
            return bytes is not null;
        }
    }

    [Fact]
    public void WhateverARelaySendsAPlayerOnlyEndsTheGame()
    {
        var random = new Random(5);
        byte[] welcome = new Writer(ToPlayer.Welcome).Byte(1).ULong(3).UInt(5).UInt(0).Message.ToArray();
        byte[] Ticks(uint first, params ReadOnlySpan<byte> ticks) => new Writer(ToPlayer.Ticks).Byte(127).UInt(first).Bytes(ticks).Message.ToArray();
        for (var i = 0; i < 20_000; i++)
        {
            var left = random.Next(6);
            var seat = new Seat(() => new Liar(() =>
            {
                if (left-- == 0) return null;
                var message = random.Next(4) switch
                {
                    0 => welcome,
                    1 => Ticks(1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0),
                    2 => new Writer(ToPlayer.Over).Byte(random.Next(30)).Text("why", 255).Message.ToArray(),
                    _ => random.GetItems(Enumerable.Range(0, 256).Select(static b => (byte)b).ToArray(), random.Next(40)),
                };
                return random.Next(3) == 0 ? message[..random.Next(message.Length + 1)] : message;
            }), () => _now, new("SEA", "build 1", 8));
            seat.Pump();
            while (seat.Over is null && seat.Received > seat.Played) seat.TakeTick();
            seat.Dispose();
        }
    }

    [Fact]
    public void ARelayThatSendsWithoutEndEndsTheGame()
    {
        byte[] welcome = new Writer(ToPlayer.Welcome).Byte(1).ULong(3).UInt(5).UInt(0).Message.ToArray();
        byte[] nothing = new Writer(ToPlayer.Ticks).Byte(127).UInt(1).Message.ToArray();
        foreach (var again in new[] { welcome, nothing })
        {
            var sent = 0;
            var seat = new Seat(() => new Liar(() => sent++ == 0 ? welcome : sent < 1000 ? again : null), () => _now, new("SEA", "build 1", 8));
            seat.Pump();
            Assert.Equal((NetProblem.Garbled, 2), (seat.Over?.Problem, sent));
        }
    }

    private static byte[] Welcome(int player = 1, int data = 0) => new Writer(ToPlayer.Welcome).Byte(player).ULong(3).UInt(5).UInt(0).Bytes(new byte[data]).Message.ToArray();

    /// <summary>Ticks in which nobody is here and nothing changes, two bytes each.</summary>
    private static byte[] Still(uint first, int count) => new Writer(ToPlayer.Ticks).Byte(127).UInt(first).Bytes(new byte[2 * count]).Message.ToArray();

    [Theory]
    [InlineData("a tick is left out")]
    [InlineData("a tick comes twice")]
    [InlineData("more to begin with than a game has")]
    [InlineData("more ticks than anybody could wait for")]
    [InlineData("another number after the connection broke")]
    public void ARelayThatSpeaksButIsNoneEndsTheGame(string how)
    {
        Queue<byte[]> sent = new(how switch
        {
            "a tick is left out" => [Welcome(), Still(1, 1), Still(3, 1)],
            "a tick comes twice" => [Welcome(), Still(1, 1), Still(1, 1)],
            "more to begin with than a game has" => [Welcome(data: StartData.MaxBytes + 1)],
            "more ticks than anybody could wait for" => [Welcome(), .. Enumerable.Range(0, 65).Select(static i => Still((uint)i * 524_288 + 1, 524_288))],
            _ => [Welcome()],
        });
        var seat = new Seat(() => new Liar(() => sent.TryDequeue(out var message) ? message : null), () => _now, new("SEA", "build 1", 8));
        seat.Pump();
        if (how.StartsWith("another number", StringComparison.Ordinal))
        {
            Assert.Null(seat.Over);
            seat.SendReady();
            _now += 6;
            seat.Pump();
            Assert.True(seat.IsLost);
            sent.Enqueue(Welcome(player: 2));
            seat.Pump();
        }
        Assert.Equal(NetProblem.Garbled, seat.Over?.Problem);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task ANumberThatIsNoneCountsAsNoInputAlsoInAFieldWithoutBounds()
    {
        await using var table = new Table();
        var world = table.Sit(new PluginDefinition("game", register: [Aim.Definition], requires: [PluginRef.From(NetPlugin.Instance)])).World;
        foreach (var wrong in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            // Yaw, a gap, and the two of At.
            byte[] bytes = [.. BitConverter.GetBytes(1f), 0, 0, 0, 0, .. BitConverter.GetBytes(2f), .. BitConverter.GetBytes(wrong)];
            Aim.Definition.Next(world.GetResourceWords(Aim.Definition.Players), new Tick(1, 1, bytes));
            Assert.Equal(new Aim(), Players<Aim>.In(world)[1]);
        }
    }

    [Theory]
    [InlineData("a field out of its bounds", 1, 2f)]
    [InlineData("no number", 1, float.NaN)]
    public async Task AnInputThatNoGameSendsCountsAsNone(string _, uint held, float look)
    {
        await using var table = new Table();
        var world = table.Sit().World;
        byte[] bytes = [.. BitConverter.GetBytes(held), .. BitConverter.GetBytes(look)];
        Pad.Definition.Next(world.GetResourceWords(Pad.Definition.Players), new Tick(1, 1, bytes));
        var players = Players<Pad>.In(world);
        Assert.True(players.Here.Contains(1));
        Assert.Equal(new Pad(), players[1]);
        Assert.Equal(new Pad(), players[9]);
    }
}

[IcicleInput("game.Aim")]
public partial struct Aim
{
    public float Yaw;
    public System.Numerics.Vector2 At;
}
