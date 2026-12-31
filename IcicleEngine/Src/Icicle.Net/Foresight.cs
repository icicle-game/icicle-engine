using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// Plays ticks before the relay has sealed them, as if every other player went on doing what they do. When a tick is sealed with
/// something else, the game goes back to the World before it and plays on from there.
/// </summary>
/// <param name="most">The most ticks that are not sealed.</param>
internal sealed class Foresight(PluginContext game, Seat seat, InputDefinition input, LocalInput local, int most)
{
    private sealed class Guess(int words)
    {
        /// <summary>All as it was before the tick.</summary>
        public StepImage Before = null!;
        /// <summary>What the players do in it.</summary>
        public readonly uint[] Players = new uint[words];
        public readonly byte[] Tick = new byte[2 + InputDefinition.MostBytes];
        public ulong Hash;
    }

    private readonly World _world = game.World;
    private readonly AssetStore _assets = game.App.Assets;
    private readonly Retakes _retakes = game.App.GoOver(most + 1, SharedWorld.LocalSystemsOf(game.Registry).Contains, static resource => !resource.IsState && RegistryRules.NamespaceOf(resource.Id) != "icicle");
    // One for each tick that was played and is not sealed, the oldest first.
    private readonly List<Guess> _guesses = [];
    private readonly Stack<Guess> _spare = [];
    // An image that the next one can share its memory with, while there is no guess.
    private StepImage? _left;
    private readonly uint[][] _sent = [.. Enumerable.Range(0, 128).Select(static _ => new uint[InputDefinition.MostBytes / 4])];
    // What the players do in the last tick that was sealed, and that tick itself until it is played.
    private readonly uint[] _sealed = new uint[input.Players.Schema.StrideWords];
    private ReadOnlyMemory<byte>? _next;
    // The tick that could not be guessed, or not to its end.
    private uint _refused;

    /// <summary>The last tick played.</summary>
    public uint Played { get; private set; }

    /// <summary>The last tick that the player has seen. When the game went back, those up to it are played again unseen.</summary>
    public uint Seen { get; private set; }

    /// <summary>How many of the ticks played are not sealed.</summary>
    public int Count => _guesses.Count;

    /// <summary>How often the others did something else than was guessed.</summary>
    public int Corrections { get; private set; }

    /// <summary>Whether the player was in the game in the last tick that was sealed.</summary>
    public bool IsHere => (input.HereIn(_sealed) >> (int)(seat.Player - 1) & 1) != 0;

    /// <summary>The last tick for which it was sent what the player does.</summary>
    public uint SentUpTo { get; private set; }

    /// <summary>Notes what was sent for a tick, since this machine guesses with it.</summary>
    public void Sent(uint tick, ReadOnlySpan<uint> row)
    {
        row.CopyTo(_sent[tick % _sent.Length]);
        SentUpTo = tick;
    }

    /// <summary>What the players do in the tick that is played now, null for one who plays alone. What this one does may have been read in this very tick.</summary>
    public PlayersInputEvent? Now()
    {
        if (!_retakes.Next.Take.HasFlag(Take.Guess)) return (PlayersInputEvent?)_retakes.Next.Input;
        var tick = _guesses[^1].Tick;
        var row = Played < SentUpTo ? _sent[(Played + 1) % _sent.Length] : local.Row;
        (tick[0], tick[1]) = ((byte)input.HereIn(_sealed), (byte)(1 << (int)(seat.Player - 1)));
        MemoryMarshal.AsBytes(row.AsSpan())[..input.Schema.Size].CopyTo(tick.AsSpan(2));
        return InputOf(tick.AsMemory(0, 2 + input.Schema.Size));
    }

    private PlayersInputEvent InputOf(ReadOnlyMemory<byte> tick) => new(seat.Player, tick);

    private bool HasSealed()
    {
        if (_next is not null) return true;
        if (seat.Played == seat.Received) return false;
        var data = seat.TakeTick();
        Tick.TryRead(data.Span, input.Schema.Size, out var tick, out _);
        input.Next(_sealed, tick);
        _next = data;
        return true;
    }

    /// <summary>Goes through what was sealed meanwhile. What was guessed rightly is for good, and before the first tick that was not the game goes back.</summary>
    public void Settle()
    {
        while (_guesses.Count > 0 && HasSealed())
        {
            var first = _guesses[0];
            var isRight = _sealed.AsSpan().SequenceEqual(first.Players);
            // An Asset that has come goes into the World in a tick that is sealed, and such a guess did without it.
            if (!isRight || _assets.HasArrived)
            {
                if (!isRight) Corrections++;
                _retakes.GoBack(first.Before);
                while (_guesses.Count > 1) DropLast();
                (_left, first.Before) = (first.Before, null!);
                _spare.Push(first);
                _guesses.Clear();
                Played = seat.Played - 1;
                return;
            }
            var tick = seat.Played;
            var data = _next!.Value;
            if (seat.OnSettled is { } onSettled) onSettled(tick, PlayAgain(first, data));
            _next = null;
            _retakes.Settle(tick - 1, InputOf(data));
            if (tick % Relay.HashEvery == 0 && IsHere) seat.SendHash(tick, first.Hash);
            if (_guesses.Count > 1) _retakes.Drop(first.Before, _guesses[1].Before);
            else _left = first.Before;
            first.Before = null!;
            _spare.Push(first);
            _guesses.RemoveAt(0);
        }
    }

    private Action PlayAgain(Guess guess, ReadOnlyMemory<byte> data) => () =>
    {
        _retakes.GoBack(guess.Before);
        _retakes.Next = (Take.Again, InputOf(data));
        _retakes.Step(Relay.TickSeconds, draw: false, Take.Again);
        _retakes.Next = default;
    };

    private void DropLast()
    {
        var last = _guesses[^1];
        _guesses.RemoveAt(_guesses.Count - 1);
        _retakes.Drop(last.Before, _guesses.Count > 0 ? _guesses[^1].Before : null);
        last.Before = null!;
        _spare.Push(last);
    }

    /// <summary>Plays the next tick, a guess when it is not sealed. False when it has to wait until it is, or for an Asset.</summary>
    public bool Play(MakeStep step, bool draw, bool mayGuess)
    {
        // It comes into the World of each player in the same tick.
        if (_assets.IsLoading) return false;
        var tick = Played + 1;
        if (_guesses.Count == 0 && HasSealed())
        {
            var data = _next!.Value;
            _next = null;
            Make(step, draw, Take.Final, InputOf(data));
            Played = tick;
            if (tick % Relay.HashEvery == 0 && IsHere) seat.SendHash(tick, NetSession.HashOf(_world));
            seat.OnPlayed?.Invoke(tick, game, true);
            return true;
        }
        if (!mayGuess || tick == _refused) return false;
        var guess = _spare.TryPop(out var old) ? old : new(_sealed.Length);
        guess.Before = _retakes.Capture(_guesses.Count > 0 ? _guesses[^1].Before : _left);
        if (_left is { } left) _retakes.Drop(left, guess.Before);
        _left = null;
        _guesses.Add(guess);
        if (!Make(step, draw, Take.Guess, null))
        {
            _refused = tick;
            _retakes.GoBack(guess.Before, isLate: false);
            DropLast();
            return false;
        }
        Played = tick;
        _world.GetResourceWords(input.Players).CopyTo(guess.Players);
        if (tick % Relay.HashEvery == 0) guess.Hash = NetSession.HashOf(_world);
        seat.OnPlayed?.Invoke(tick, game, false);
        return true;
    }

    private bool Make(MakeStep step, bool draw, Take take, PlayersInputEvent? input)
    {
        var tick = Played + 1;
        var isNew = tick > Seen;
        if (isNew) Seen = tick;
        else take |= Take.Again;
        _retakes.Next = (take, input);
        try
        {
            if (isNew) step(Relay.TickSeconds, draw);
            // There is a picture of it already, unless it did not come to that.
            else _retakes.Step(Relay.TickSeconds, draw && tick == _refused && tick == Seen, take, input);
        }
        finally { _retakes.Next = default; }
        return !_retakes.HasFailed;
    }

    /// <summary>Gives up what there is to go back to: what was guessed is for good.</summary>
    public void Stop()
    {
        for (var i = 0; i < _guesses.Count; i++) _retakes.Settle((uint)(Played - _guesses.Count + i), InputOf(_guesses[i].Tick.AsMemory(0, 2 + input.Schema.Size)));
        while (_guesses.Count > 0) DropLast();
        if (_left is { } left) _retakes.Drop(left, null);
        _left = null;
    }
}
