using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

[IcicleComponent("chaos.Shard", Track = true)]
public partial struct Shard
{
    public uint Owner;
    public int Left;
    public float Speed;
}

[IcicleComponent("chaos.Glow", Track = true)]
public partial struct Glow
{
    public uint Since;
}

[IcicleMessage("chaos.Burst")]
public partial struct Burst
{
    public uint Tick;
    public uint Owner;
    public float Speed;
}

[IcicleResource("chaos.Tally")]
public partial struct Tally
{
    public uint Born;
    public uint Gone;
    public uint Seen;
    public uint Bursts;
    public uint Fixed;
    public float Sum;
}

/// <summary>Games in which much depends on what the players do: things come and go by chance, Messages are read a tick later, and an object of the game is counted in.</summary>
public sealed class RandomGameTests
{
    /// <summary>What the game keeps outside of the World, and says how to go back.</summary>
    private sealed class Streaks : IResource<Streaks>, IGoesBack
    {
        public static ResourceDefinition<Streaks> Definition { get; } = ResourceDefinition.DefineObject<Streaks>("chaos.Streaks", state: false);
        public Dictionary<uint, uint> Of { get; private set; } = [];
        public object Capture() => new Dictionary<uint, uint>(Of);
        public void GoBack(object image) => Of = new((Dictionary<uint, uint>)image);
    }

    /// <summary>What the player of this machine has heard and seen.</summary>
    private sealed class Heard : IResource<Heard>
    {
        public static ResourceDefinition<Heard> Definition { get; } = ResourceDefinition.DefineObject<Heard>("chaos.Heard", state: false);
        public List<Burst> Bursts { get; } = [];
        public uint Steps;
    }

    private static readonly SystemDefinition Throw = SystemDefinition.Define("chaos.throw", on: CoreSchedules.Update,
        run: static (Players<Pad> players, Rng rng, Commands commands, ResMut<Tally> tally, Streaks streaks, Query<Glow> glowing) =>
        {
            foreach (var player in players.Here)
            {
                var (now, before) = (players[player].Held, players.Before(player).Held);
                if (now.HasFlag(PadKeys.Jump)) streaks.Of[player] = streaks.Of.GetValueOrDefault(player) + 1;
                else streaks.Of.Remove(player);
                if ((now & ~before) == 0) continue;
                for (var i = 0u; i <= streaks.Of.GetValueOrDefault(player) % 3; i++)
                {
                    var shard = commands.Spawn(new Shard { Owner = player, Left = 5 + (int)(rng.Next() * 40), Speed = rng.Next() });
                    if (rng.Next() < 0.5f) commands.Insert(shard, new Glow());
                    tally.Value = tally.Value with { Born = tally.Value.Born + 1 };
                }
            }
            foreach (var (entity, glow) in glowing)
                if (glow.Since > 12) commands.Remove<Glow>(entity);
        });

    private static readonly SystemDefinition Fly = SystemDefinition.Define("chaos.fly", on: CoreSchedules.FixedUpdate,
        run: static (Query<Mut<Shard>> shards, Query<Mut<Glow>> glows, Commands commands, MessageWriter<Burst> bursts, ResMut<Tally> tally, TimeData time) =>
        {
            var next = tally.Value;
            next.Fixed++;
            foreach (var (entity, shard) in shards)
            {
                shard.Value = shard.Value with { Left = shard.Value.Left - 1, Speed = shard.Value.Speed * 0.99f };
                next.Sum += shard.Value.Speed;
                if (shard.Value.Left > 0) continue;
                bursts.Write(new Burst { Tick = time.Frame, Owner = shard.Value.Owner, Speed = shard.Value.Speed });
                commands.Despawn(entity);
            }
            foreach (Mut<Glow> glow in glows) glow.Value = new Glow { Since = glow.Value.Since + 1 };
            tally.Value = next;
        });

    private static readonly SystemDefinition Count = SystemDefinition.Define("chaos.count", on: CoreSchedules.Update, before: ["chaos.throw"],
        run: static (MessageReader<Burst> bursts, Removed<Shard> gone, Added<Glow> glowing, ResMut<Tally> tally, Commands commands, Query<Shard> shards) =>
        {
            var next = tally.Value;
            foreach (var burst in bursts) next.Bursts += burst.Owner;
            foreach (var _ in gone) next.Gone++;
            foreach (var entity in glowing) next.Seen += (uint)entity.Raw & 0xFF;
            tally.Value = next;
        });

    private static readonly SystemDefinition Listen = SystemDefinition.Define("chaos.listen", on: CoreSchedules.Last,
        run: static (MessageReader<Burst> bursts, Heard heard) =>
        {
            foreach (var burst in bursts) heard.Bursts.Add(burst);
            heard.Steps++;
        });

    private static readonly PluginDefinition Game = new("chaos", register: [Shard.Definition, Glow.Definition, Burst.Definition, Tally.Definition, Streaks.Definition, Heard.Definition, Throw, Fly, Count, Listen],
        requires: [RunnerGame.Plugin], start: static (game, _, _) =>
        {
            game.World.InsertObjectResource(Streaks.Definition, new Streaks());
            game.World.InsertObjectResource(Heard.Definition, new Heard());
            return ValueTask.CompletedTask;
        });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9, 30)]
    [InlineData(10, 20)]
    public async Task EveryMachineHasTheWorldThatTheInputAloneGivesAndHearsEachThingOnce(int seed, int ahead = 0)
    {
        var random = new Random(seed);
        await using var table = new Table(ahead > 0 ? 150 : random.Next(10, 90), random.Next(0, 40), random.Next(0, 4)) { Ahead = ahead > 0 ? ahead : random.Next(3, 12) };
        var players = table.SitTogether(2 + seed % 3, game: Game);
        for (var i = 0; i < 1500; i++)
        {
            foreach (var player in players) player.Play(random);
            foreach (var player in players) player.Hangs = random.Next(player.Hangs ? 20 : 900) == 0 != player.Hangs;
            table.Frames(1);
        }
        foreach (var player in players) player.Hangs = false;
        table.Until(() => players.All(static player => player.Session is { State: NetState.Playing, Behind: < 5 }));
        await TogetherTests.AssertTheSameAsync(players);
        Assert.All(players, static player => Assert.InRange(player.History.Count, 1400, 1800));
        Assert.All(players, static player => Assert.InRange(player.Session.Corrections, 50, 2000));

        var last = players.Min(static player => (uint)player.History.Count) - 1;
        var happened = await BurstsAsync(players[0]);
        Assert.InRange(happened.Length, 100, 100_000);
        foreach (var player in players)
        {
            var heard = player.World.Resource<Heard>();
            Assert.Equal(player.Tick, heard.Steps);
            (uint, uint)[] all = [.. heard.Bursts.Where(burst => burst.Tick < last).Select(static burst => (burst.Tick, burst.Owner))];
            var missing = happened.Where(burst => burst.Item1 < last).ToList();
            foreach (var one in all) missing.Remove(one);
            Assert.Empty(missing);
            // What was heard and did not happen after all is not taken back. There is little of it, and more the further ahead a game is.
            Assert.InRange(all.Length - happened.Count(burst => burst.Item1 < last), 0, happened.Length * (ahead > 8 ? 3 : 2) / 4);
        }
    }

    private static async Task<(uint, uint)[]> BurstsAsync(Machine machine)
    {
        (uint, uint)[] all = [];
        await machine.PlayAgainAsync(app => all = [.. app.World.Resource<Heard>().Bursts.Select(static burst => (burst.Tick, burst.Owner))]);
        return all;
    }
}
