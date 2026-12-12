using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class RollbackTests
{
    private readonly record struct Player(int Position, uint Random);
    private readonly record struct Move(int Direction, bool Jump);
    private readonly record struct Output(bool Sound, uint Score);

    private static (Player, Output) Step(Player before, Move move)
    {
        uint next = unchecked(before.Random * 1664525 + 1013904223);
        return (new Player(before.Position + move.Direction, next), new Output(move.Jump, next % 10));
    }

    [Fact]
    public void AFailedReplayCanBeRetriedWithoutPublishingPartialEffects()
    {
        var fault = false;
        var client = new RollbackSession<Player, Move, Output>(new(0, 19), (p, input) =>
        {
            if (fault && p.Position == 9) throw new InvalidOperationException("transient");
            return Step(p, input);
        }, 4);
        var move = new Move(1, false);
        client.Predict(move);
        client.Predict(move);
        var before = client.Predict(move);
        var frame = new ConfirmedTick<Player, Output>(1, new(8, 21), new(true, 4));
        fault = true;
        Assert.Throws<InvalidOperationException>(() => client.Receive(frame));
        Assert.Equal(before, client.State);
        Assert.Equal(0, client.Confirmed);
        Assert.False(client.TryTakeConfirmed(out _));
        fault = false;
        Assert.Equal(Confirmation.Corrected, client.Receive(frame));
        Assert.Equal(10, client.State.Position);
        Assert.True(client.TryTakeConfirmed(out var actual));
        Assert.Equal(frame, actual);
        Assert.False(client.TryTakeConfirmed(out _));
    }


    [Fact]
    public void PredictionsAreBoundedAndOutOfOrderConfirmationsOnlyCommitOnce()
    {
        var client = new RollbackSession<Player, Move, Output>(new(0, 7), Step, capacity: 4);
        for (int i = 0; i < 4; i++) client.Predict(new(1, true));
        Assert.Throws<InvalidOperationException>(() => client.Predict(default));
        Assert.Equal(4, client.State.Position);
        var first = Step(new(0, 7), new(-1, false));
        var second = Step(first.Item1, new(1, true));
        var two = new ConfirmedTick<Player, Output>(2, second.Item1, second.Item2);
        Assert.Equal(Confirmation.Buffered, client.Receive(two));
        Assert.Equal(Confirmation.Duplicate, client.Receive(two));
        Assert.Equal(Confirmation.Conflict, client.Receive(two with { State = default }));
        Assert.False(client.TryTakeConfirmed(out _));
        Assert.Equal(Confirmation.Corrected, client.Receive(new(1, first.Item1, first.Item2)));
        Assert.Equal(2, client.ReplayedTicks);
        Assert.Equal(2, client.State.Position);
        Assert.Equal(2, client.Confirmed);
        Assert.Equal(4, client.Tick);
        Assert.True(client.TryTakeConfirmed(out var a));
        Assert.False(a.Output.Sound);
        Assert.True(client.TryTakeConfirmed(out var b));
        Assert.Equal(two, b);
        Assert.False(client.TryTakeConfirmed(out _));
        Assert.Equal(Confirmation.Duplicate, client.Receive(two));
        Assert.Equal(Confirmation.OutOfWindow, client.Receive(new(8, default, default)));
        Assert.Equal(Confirmation.OutOfWindow, client.Receive(new(-1, default, default)));
        client.Predict(new(2, false));
        Assert.Equal(4, client.State.Position);
        Assert.InRange(client.HistoryBytes, 1, 1024);
    }

    [Fact]
    public async Task LocalPeersReconcileLostInputAndReorderedSnapshotsOverLoopback()
    {
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        Player server = new(0, 13);
        var client = new RollbackSession<Player, Move, Output>(server, Step, capacity: 32);
        var inputs = new InputWindow<Move>(32);
        var expectedSounds = new List<long>();
        var heard = new List<long>();
        var history = new List<ConfirmedTick<Player, Output>>();
        for (int round = 0; round < 10; round++)
        {
            for (int i = 0; i < 12; i++)
            {
                var move = new Move(i % 2 == 0 ? 1 : -2, i % 3 == 0);
                client.Predict(move);
            }
            // Model one dropped packet, one duplicate, and an arrival after the server's tick deadline.
            foreach (int i in new[] { 1, 0, 2, 4, 4, 5, 7, 6, 8, 9, 11 })
            {
                var packet = new byte[12];
                BinaryPrimitives.WriteInt64LittleEndian(packet, round * 12 + i + 1);
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), i);
                await sender.SendAsync(packet, (IPEndPoint)receiver.Client.LocalEndPoint!, ct);
                var bytes = (await receiver.ReceiveAsync(ct)).Buffer;
                long tick = BinaryPrimitives.ReadInt64LittleEndian(bytes);
                int n = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
                var move = new Move(n % 2 == 0 ? 1 : -2, n % 3 == 0);
                if (inputs.Submit(tick, move)) Assert.False(inputs.Submit(tick, new Move(999, true)));
            }
            for (int i = 0; i < 12; i++)
            {
                var move = inputs.Advance(fallback: default);
                (server, var output) = Step(server, move);
                if (output.Sound) expectedSounds.Add(inputs.Tick);
                history.Add(new(inputs.Tick, server, output));
            }
            Assert.False(inputs.Submit(inputs.Tick - 1, new Move(999, true)));
            foreach (int i in new[] { 2, 1, 0, 4, 5, 6, 7, 9, 11, 8, 10, 3, 11 })
            {
                var ack = history[round * 12 + i];
                var packet = new byte[21];
                BinaryPrimitives.WriteInt64LittleEndian(packet, ack.Tick);
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), ack.State.Position);
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), ack.State.Random);
                packet[16] = ack.Output.Sound ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(17), ack.Output.Score);
                await receiver.SendAsync(packet, (IPEndPoint)sender.Client.LocalEndPoint!, ct);
                var bytes = (await sender.ReceiveAsync(ct)).Buffer;
                client.Receive(new(BinaryPrimitives.ReadInt64LittleEndian(bytes),
                    new(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12))),
                    new(bytes[16] != 0, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(17)))));
                while (client.TryTakeConfirmed(out var delivered))
                    if (delivered.Output.Sound) heard.Add(delivered.Tick);
            }
            Assert.Equal(server, client.State);
            Assert.Equal(inputs.Tick, client.Confirmed);
        }
        Assert.Equal(120, client.Tick);
        Assert.Equal(expectedSounds, heard);
        Assert.NotEmpty(heard);
    }
}
