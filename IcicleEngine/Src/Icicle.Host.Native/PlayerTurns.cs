using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Has the runs of several players go one after the other, always in the same order, so that a game of theirs comes out the same every time.</summary>
internal sealed class PlayerTurns(int players)
{
    private readonly SemaphoreSlim[] _turns = [.. Enumerable.Range(0, players).Select(static i => new SemaphoreSlim(i == 0 ? 1 : 0))];
    // Only the one whose turn it is looks at it.
    private readonly bool[] _gone = new bool[players];

    public Seat Of(int player) => new(this, player);

    private void Pass(int player)
    {
        for (var i = 1; i <= players; i++)
        {
            var next = (player + i) % players;
            if (_gone[next]) continue;
            _turns[next].Release();
            return;
        }
    }

    internal sealed class Seat(PlayerTurns turns, int player)
    {
        /// <summary>The number of the player, from 1.</summary>
        public int Player => player + 1;

        public async Task TakeAsync(Func<Task> act)
        {
            await turns._turns[player].WaitAsync().ConfigureAwait(false);
            try { await act().ConfigureAwait(false); }
            finally { turns.Pass(player); }
        }

        /// <summary>The last turn: the others go on without this one.</summary>
        public Task LeaveAsync(Func<Task> act) => TakeAsync(() =>
        {
            turns._gone[player] = true;
            return act();
        });

        /// <summary>Makes the next Step of the game that all of them play.</summary>
        public Task StepAsync(App app, MakeStep step) => TakeAsync(() =>
        {
            if (app.World.GetObjectResource<IStepSource>(CoreResources.StepSource) is not { } source)
                throw EnginePlugins.ForOnePlayer();
            var made = 0;
            source.Advance(1.0 / 60, (dt, _) =>
            {
                step(dt);
                made++;
            });
            if (made != 1) throw new IcicleError(IcicleErrorCodes.BadState, "The game does not go on: another player is not in it.");
            return Task.CompletedTask;
        });
    }
}
