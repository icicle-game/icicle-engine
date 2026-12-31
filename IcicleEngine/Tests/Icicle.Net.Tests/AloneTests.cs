using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>The game of one, which is the same game.</summary>
public sealed class AloneTests
{
    [Fact]
    public async Task PlayedAloneThePlayerIsInTheGameFromTheFirstTick()
    {
        await using var table = new Table();
        var one = table.Sit();
        table.Frames(1);
        Assert.Equal(NetState.Alone, one.Session.State);
        one.Press("KeyD");
        table.Frames(10);
        var runner = Assert.Single(one.Runners);
        Assert.Equal((1u, 1f), (runner.Player, MathF.Round(runner.Place, 5)));
    }

    [Fact]
    public async Task AKeyThatWasPressedAndReleasedWithinAPictureCountsAsHeldInOneTick()
    {
        await using var table = new Table();
        var one = table.Sit();
        table.Frames(1);
        one.Press("Space");
        one.Release("Space");
        table.Frames(5);
        Assert.Equal(1u, one.Runners[0].Jumps);
    }

    [Fact]
    public async Task AScreenOf60PicturesGetsOneTickInEachHoweverUnevenTheyCome()
    {
        await using var table = new Table();
        var one = table.Sit();
        var ticks = new List<uint>();
        for (var i = 0; i < 100; i++)
        {
            // Early and late by turns, 60 in a second on the whole.
            table.Wait(i % 2 == 0 ? 0.012 : 2.0 / 60 - 0.012);
            ticks.Add(one.Tick);
        }
        Assert.Equal(Enumerable.Range(1, 100).Select(static n => (uint)n), ticks);
    }
}
