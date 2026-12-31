using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Net;

/// <summary>What <see cref="StartData.Carried"/> has for the App that is to play with others.</summary>
internal interface ICarriesSeat
{
    /// <summary>Null when another App has it already: one that is built later from the same plays alone.</summary>
    Seat? Take(InputDefinition? input);
}

/// <summary>
/// A relay and several Apps at it, all in this process: the way that the Editor and <c>icicle run</c> play a game with others. After
/// every tick it compares the Worlds, and the first difference stops all of them and says where it is.
/// </summary>
internal sealed class LocalRoom
{
    private const string Hint = "Whatever writes this goes by something that is not the same for both: a static field, the time of the day, a function of MathF that SimMath has, or an object that is no part of the World. A change made by hand while they play reaches one of them only.";

    // Apps are built on one thread while others play on another.
    private readonly Lock _gate = new();
    private readonly PlayTogether _game;
    private readonly MemoryRelay _relay;
    private readonly Player[] _players;
    // Moves with the frames of the Apps, so that it stands still while they are paused.
    private double _now;
    private string? _differs;

    private LocalRoom(PlayTogether game)
    {
        (_game, _relay) = (game, new(() => _now, game.Delay, game.Jitter, game.Loss));
        _players = [.. Enumerable.Range(0, game.Players).Select(_ => new Player(this))];
    }

    /// <summary>What to begin each App with. They get their numbers in the order in which they begin.</summary>
    public static IReadOnlyList<StartData> Open(PlayTogether game)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentOutOfRangeException.ThrowIfLessThan(game.Players, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(game.Players, InputDefinition.MostPlayers);
        return [.. new LocalRoom(game)._players.Select(player => new StartData(game.Start.Seed, game.Start.Data) { Carried = player })];
    }

    private sealed class Player(LocalRoom room) : ICarriesSeat
    {
        private PluginContext _game = null!;
        private double _time;
        private WorldImage? _last;

        public Seat? Seat { get; private set; }

        /// <summary>The World after each tick that some of the others have still to play.</summary>
        public Dictionary<uint, (ulong Hash, WorldImage World)> Played { get; } = [];

        /// <summary>The last tick that stays as it was played.</summary>
        public uint Settled { get; private set; }

        public Seat? Take(InputDefinition? input)
        {
            lock (room._gate)
            {
                if (Seat is not null) return null;
                var line = new SharedLine(room, room._relay.Connect());
                line.Line.IsAtOnce = true;
                Seat = new(() => line, () => room._now, new("HERE", "", input?.Schema.Size ?? 0, room._players.Length, room._relay.Relay.Rooms == 0 ? room._game.Start : null))
                {
                    OnFrame = Pass,
                    IsInTurns = room._game.InTurns,
                    OnPlayed = Compare,
                    OnSettled = Settle,
                };
                while (Seat is { Player: 0, Over: null }) Seat.Pump();
                // All of them are in the game from its first tick on.
                Seat.SendReady();
                Seat.Pump();
                line.Line.IsAtOnce = false;
                return Seat;
            }
        }

        private void Pass(double elapsed)
        {
            lock (room._gate)
            {
                if (Array.Exists(room._players, static player => player.Seat is null)) return;
                _time += elapsed;
                room._now = Math.Max(room._now, _time);
            }
        }

        private void Compare(uint tick, PluginContext game, bool isSealed)
        {
            lock (room._gate)
            {
                _game = game;
                if (room._differs is null)
                {
                    Played[tick] = (NetSession.HashOf(game.World), _last = game.World.Capture(_last));
                    if (isSealed) Compare(tick);
                }
                if (room._differs is { } differs) throw new IcicleError(IcicleErrorCodes.NotTheSame, differs, hint: Hint);
            }
        }

        private void Compare(uint tick)
        {
            Settled = tick;
            room.Compare(tick, this);
        }

        private void Settle(uint tick, Action playAgain)
        {
            lock (room._gate)
            {
                if (room._differs is null)
                {
                    // Which System wrote what is known of the last Step alone.
                    if (room.Other(tick, this) is not null) playAgain();
                    Compare(tick);
                }
                if (room._differs is { } differs) throw new IcicleError(IcicleErrorCodes.NotTheSame, differs, hint: Hint);
            }
        }

        public WorldDetail Now() => SceneCodec.GetWorldDetail(_game.World, _game.World.Resource<AssetStore>().ResolveCanonicalForHash, static (entity, _) => $"#{entity.Raw}");

        /// <summary>The World as it was after a tick before.</summary>
        public WorldDetail At(uint tick)
        {
            var now = _game.World.Capture(_last);
            _game.World.GoBack(Played[tick].World);
            try { return Now(); }
            finally { _game.World.GoBack(now); }
        }

        /// <summary>The place in the last Step where a Component of the Entity was written, and by which System; null for what Commands wrote.</summary>
        public (uint At, string? System) Written(Entity entity, string component)
        {
            var (archetype, chunk, _) = _game.World.LocateOrThrow(entity);
            foreach (var definition in archetype.Components)
            {
                if (definition.Id == component && archetype.TryGetSlot(definition, out var slot)) return (chunk.Ticks[slot], _game.WriterAt(chunk.Ticks[slot]));
            }
            return (uint.MaxValue, null);
        }

        /// <summary>The Systems that ask to write a Resource.</summary>
        public IEnumerable<string> WritersOf(string resource) => _game.Registry.GetEntries(SystemDefinition.Kind)
            .Where(system => system.Value.Params.Values.Any(param => param is { IsWrite: true, Resource: { } written } && written.Id == resource)).Select(static system => system.Id);
    }

    private IEnumerable<Player> OthersOf(Player player) => _players.Where(other => other != player && other.Seat is { IsOver: false });

    /// <summary>One whose World is not the same after <paramref name="tick"/>, null when there is none.</summary>
    private Player? Other(uint tick, Player player) =>
        OthersOf(player).FirstOrDefault(other => other.Settled >= tick && other.Played.TryGetValue(tick, out var there) && there.Hash != player.Played[tick].Hash);

    private void Compare(uint tick, Player player)
    {
        if (Other(tick, player) is { } other) _differs = Difference(tick, other, player);
        // Everybody has played what the last one has.
        var all = OthersOf(player).Select(static other => other.Settled).Append(tick).Min();
        foreach (var one in _players)
        {
            foreach (var old in one.Played.Keys.Where(old => old <= all).ToArray()) one.Played.Remove(old);
        }
    }

    /// <summary>Names the difference that was written first in the Step, since the others may follow from it.</summary>
    /// <param name="b">The one whose World is after <paramref name="tick"/> now.</param>
    private static string Difference(uint tick, Player a, Player b)
    {
        var (before, after) = (a.At(tick), b.Now());
        List<(uint At, string Text)> found = [];

        void Add(uint at, string what, string? inA, string? inB, string? system) =>
            found.Add((at, $"{what} is {inA ?? "not there"} for player {a.Seat!.Player} and {inB ?? "not there"} for player {b.Seat!.Player}.{(system is null ? "" : $" The System \"{system}\" wrote it last.")}"));

        var inBefore = before.Entities.ToDictionary(static entity => entity.Entity);
        foreach (var entity in after.Entities)
        {
            if (!inBefore.Remove(entity.Entity, out var same))
            {
                Add(uint.MaxValue, $"the Entity \"{entity.Id}\" with {string.Join(", ", entity.Components.Select(static component => component.Key))}", null, "there", null);
                continue;
            }
            foreach (var id in same.Components.Select(static component => component.Key).Union(entity.Components.Select(static component => component.Key), StringComparer.Ordinal))
            {
                if (First(same.Components[id], entity.Components[id]) is not { } first) continue;
                var (at, system) = b.Written(entity.Entity, id);
                Add(at, $"{id}{first.Path} of \"{entity.Id}\"", first.Before?.ToJsonString(), first.After?.ToJsonString(), system);
            }
        }
        foreach (var entity in inBefore.Values)
            Add(uint.MaxValue, $"the Entity \"{entity.Id}\" with {string.Join(", ", entity.Components.Select(static component => component.Key))}", "there", null, null);
        foreach (var (id, value) in after.Resources)
        {
            if (First(before.Resources[id], value) is not { } first) continue;
            Add(uint.MaxValue - 1, $"the Resource {id}{first.Path}", first.Before?.ToJsonString(), first.After?.ToJsonString(), string.Join("\" or \"", b.WritersOf(id)) is { Length: > 0 } writers ? writers : null);
        }
        return $"After tick {tick} {(found.Count == 0 ? $"the Entities are in another order for player {a.Seat!.Player} than for player {b.Seat!.Player}." : found.MinBy(static one => one.At).Text)}";
    }

    private static WorldDifference? First(JsonNode? a, JsonNode? b)
    {
        List<WorldDifference> differences = [];
        SceneCodec.DiffJson(a, b, "", differences);
        return differences.FirstOrDefault();
    }

    private sealed class SharedLine(LocalRoom room, MemoryRelay.Line line) : IHostConnection
    {
        public MemoryRelay.Line Line => line;
        public ConnectionState State => line.State;
        public string? Problem => line.Problem;

        public void Send(ReadOnlySpan<byte> message)
        {
            lock (room._gate) ((IHostConnection)line).Send(message);
        }

        public bool TryReceive(out ReadOnlyMemory<byte> message)
        {
            lock (room._gate) return line.TryReceive(out message);
        }

        public void Dispose()
        {
            lock (room._gate) ((IHostConnection)line).Dispose();
        }
    }
}
