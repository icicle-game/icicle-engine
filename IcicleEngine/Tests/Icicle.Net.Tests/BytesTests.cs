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
        for (var i = 0; i < 119; i++) relay.Receive(guest, Ready);
        Assert.False(many.Closed);
        relay.Receive(guest, Ready);
        Assert.True(many.Closed);
        relay.Receive(relay.Enter(large)!, new byte[Relay.MostBytes + 1]);
        Assert.True(large.Closed);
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

    [Theory]
    [InlineData("a field out of its bounds", 1, 2f)]
    [InlineData("no number", 1, float.NaN)]
    public async Task AnInputThatNoGameSendsCountsAsNone(string _, uint held, float look)
    {
        await using var table = new Table();
        var world = table.Sit().World;
        byte[] bytes = [.. BitConverter.GetBytes(held), .. BitConverter.GetBytes(look)];
        Pad.Definition.Next(world, new Tick(1, 1, bytes));
        var players = Players<Pad>.In(world);
        Assert.True(players.Here.Contains(1));
        Assert.Equal(new Pad(), players[1]);
        Assert.Equal(new Pad(), players[9]);
    }
}
