using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Icicle.Core;

namespace Icicle.Net;

/// <summary>The input of one player for the ticks to come. The first for a tick wins, until <see cref="Advance"/> seals it.</summary>
/// <param name="capacity">How many ticks ahead one may be.</param>
/// <param name="tick">The last tick that is sealed already.</param>
internal sealed class InputWindow(int capacity, uint tick)
{
    private readonly byte[]?[] _pending = new byte[]?[capacity];

    public uint Tick { get; private set; } = tick;

    public bool Submit(uint tick, ReadOnlySpan<byte> input)
    {
        if (tick <= Tick || tick - Tick > _pending.Length) return false;
        ref var slot = ref _pending[tick % _pending.Length];
        if (slot is not null) return false;
        slot = input.ToArray();
        return true;
    }

    /// <summary>The input for the next tick, or <paramref name="last"/> when none has come.</summary>
    public byte[] Advance(byte[] last)
    {
        ref var slot = ref _pending[++Tick % _pending.Length];
        var input = slot ?? last;
        slot = null;
        return input;
    }
}

/// <summary>Why a game over a network ended or did not begin.</summary>
public enum NetProblem
{
    None,
    /// <summary>The address is none, or the room has no name of 1 to 32 bytes.</summary>
    WrongAddress,
    /// <summary>The relay did not answer.</summary>
    NoRelay,
    /// <summary>The players do not have the same build of the game.</summary>
    OtherBuild,
    /// <summary>Nobody has made this room, or it is over.</summary>
    NoSuchRoom,
    /// <summary>There is a room of this name already.</summary>
    RoomTaken,
    /// <summary>As many play in the room as it has places.</summary>
    RoomFull,
    /// <summary>The relay has as many rooms as it takes.</summary>
    RelayFull,
    /// <summary>The connection broke and did not come back.</summary>
    ConnectionLost,
    /// <summary>This machine cannot play the game as fast as the others.</summary>
    TooSlow,
    /// <summary>The Worlds of the players are not the same, which is a fault in the game.</summary>
    WorldsDiffer,
    /// <summary>The game has lasted for an hour, or the relay has as much of it as it keeps, which is less than that when many players do much.</summary>
    TimeUp,
    /// <summary>The relay or the player sent what is no message.</summary>
    Garbled,
    /// <summary>The game did not start again.</summary>
    NotStarted,
}

/// <summary>The side of a connection that the relay has.</summary>
public interface IRelayLine
{
    /// <summary>Bytes that are still to be sent.</summary>
    int Waiting { get; }

    void Send(ReadOnlySpan<byte> message);

    /// <summary>Closes the connection once everything is sent.</summary>
    void Close();
}

/// <summary>
/// Brings players together: it collects what each does, closes a tick 60 times in a second whoever is late, and sends it to all. It
/// knows nothing of the game. Whatever comes from a connection can only close that one, and all that is kept has a limit. It is not
/// thread-safe.
/// </summary>
/// <param name="now">The time in seconds.</param>
public sealed class Relay(Func<double> now)
{
    internal const byte Protocol = 1;
    internal const int MostRooms = 100;
    internal const int MostGuests = MostRooms * InputDefinition.MostPlayers + 100;
    internal const int RoomBytes = 32;
    internal const int BuildBytes = 64;
    internal const uint MostTicks = 60 * 60 * 60;
    /// <summary>Every how many ticks the Worlds are compared.</summary>
    internal const int HashEvery = 60;
    internal const double TickSeconds = 1.0 / 60;

    /// <summary>The longest message of a player: the first, with what the game begins with.</summary>
    public const int MostBytes = StartData.MaxBytes + 1024;

    private const int MostLogBytes = 16 << 20;
    private const int MostWaiting = 128 << 10;
    private const int MostTicksBytes = 32 << 10;
    private const int Ahead = 64;
    private const uint MarkEvery = 1024;
    private const double MessagesPerSecond = 120;
    /// <summary>What a player has to say in <see cref="SilentUntilLeft"/>: a line that stood still brings it all at once.</summary>
    private const double MostMessagesAtOnce = 660;
    private const double SaysHelloWithin = 5;
    private const double SilentUntilLeft = 10;
    private const double SilentUntilClosed = 60;

    private readonly Dictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    private readonly HashSet<Guest> _guests = [];

    /// <summary>How many games are played.</summary>
    public int Rooms => _rooms.Count;

    /// <summary>How many are connected.</summary>
    public int Guests => _guests.Count;

    /// <summary>One who is connected.</summary>
    public sealed class Guest
    {
        internal Guest(IRelayLine line, double now) => (Line, HeardAt, RateAt) = (line, now, now);

        internal IRelayLine Line { get; }
        internal Room? Room { get; set; }
        internal int Place { get; set; }

        /// <summary>The last tick it has got, and where the next one is in the log.</summary>
        internal uint Tick { get; set; }
        internal int LogAt { get; set; }

        /// <summary>By how many ticks its input was early since it was last told, the latest one; negative when it came too late.</summary>
        internal int? Early { get; set; }
        internal double HeardAt { get; set; }
        internal double Allowed { get; set; } = MostMessagesAtOnce;
        internal double RateAt { get; set; }
    }

    internal sealed class Place
    {
        public required ulong Key { get; init; }
        public Guest? Guest { get; set; }
        public bool IsHere { get; set; }
        public bool IsReady { get; set; }
        public double HeardAt { get; set; }
        public InputWindow Window { get; set; } = null!;
        public byte[] Last { get; set; } = null!;
    }

    internal sealed class Room
    {
        public required string Name { get; init; }
        public required string Build { get; init; }
        public required int InputBytes { get; init; }
        public required uint Seed { get; init; }
        public required byte[] Data { get; init; }
        public required Place?[] Places { get; init; }
        public byte[] Log = new byte[1024];
        public int LogLength;
        /// <summary>How long the log was after every <see cref="MarkEvery"/>th tick, so that nobody who comes back has it read from its start.</summary>
        public readonly List<int> Marks = [0];
        public uint Tick;
        /// <summary>When the tick after this one is due; before the first player is ready, never.</summary>
        public double NextAt = double.PositiveInfinity;
        /// <summary>What the first who told has got after a tick.</summary>
        public readonly Dictionary<uint, (ulong Hash, int Place)> Hashes = [];
    }

    /// <summary>Lets somebody in; null when there are too many, and then the line is closed.</summary>
    public Guest? Enter(IRelayLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (_guests.Count >= MostGuests)
        {
            line.Close();
            return null;
        }
        var guest = new Guest(line, now());
        _guests.Add(guest);
        return guest;
    }

    /// <summary>The connection is gone. The player may come back for a while.</summary>
    public void Leave(Guest guest)
    {
        ArgumentNullException.ThrowIfNull(guest);
        _guests.Remove(guest);
        if (guest.Room?.Places[guest.Place] is { } place && place.Guest == guest) place.Guest = null;
        guest.Room = null;
    }

    /// <summary>Takes a message, whatever it is.</summary>
    public void Receive(Guest guest, ReadOnlySpan<byte> message)
    {
        ArgumentNullException.ThrowIfNull(guest);
        if (!_guests.Contains(guest)) return;
        var time = now();
        guest.Allowed = Math.Min(MostMessagesAtOnce, guest.Allowed + (time - guest.RateAt) * MessagesPerSecond);
        guest.RateAt = time;
        guest.HeardAt = time;
        var reader = new Reader(message);
        if (--guest.Allowed < 0 || message.Length > MostBytes || !reader.Byte(out var kind) || !Take(guest, (ToRelay)kind, ref reader)) End(guest, NetProblem.Garbled);
    }

    /// <summary>False for what is no message, or not at this moment.</summary>
    private bool Take(Guest guest, ToRelay kind, ref Reader reader)
    {
        if (guest.Room is not { } room) return kind == ToRelay.Hello && Hello(guest, ref reader);
        var place = room.Places[guest.Place]!;
        switch (kind)
        {
            case ToRelay.Ready:
                place.IsReady = true;
                if (double.IsPositiveInfinity(room.NextAt)) room.NextAt = now() + TickSeconds;
                return reader.Rest.IsEmpty;
            case ToRelay.Input:
                if (!reader.UInt(out var tick) || reader.Rest.Length != room.InputBytes) return false;
                if (!place.IsHere) return true;
                place.HeardAt = guest.HeardAt;
                var early = (int)Math.Clamp((long)tick - room.Tick - 1, -100, 100);
                guest.Early = Math.Min(guest.Early ?? early, early);
                place.Window.Submit(tick, reader.Rest);
                return true;
            case ToRelay.Hash:
                if (!reader.UInt(out var at) || !reader.ULong(out var hash) || !reader.Rest.IsEmpty) return false;
                Compare(room, guest.Place, at, hash);
                return true;
            case ToRelay.Bye:
                room.Places[guest.Place] = null;
                Close(guest);
                return true;
            default:
                return false;
        }
    }

    private bool Hello(Guest guest, ref Reader reader)
    {
        if (!reader.Byte(out var protocol)) return false;
        // What follows may have another form there.
        if (protocol != Protocol)
        {
            End(guest, NetProblem.OtherBuild);
            return true;
        }
        if (!reader.Byte(out var creates) || creates > 1 || !reader.Text(RoomBytes, out var name) || name.Length == 0 || !reader.Text(BuildBytes, out var build) ||
            !reader.Byte(out var inputBytes) || inputBytes > InputDefinition.MostBytes || !reader.ULong(out var key) || !reader.UInt(out var tick)) return false;
        _rooms.TryGetValue(name, out var room);
        if (creates == 1)
        {
            if (key != 0 || tick != 0 || !reader.Byte(out var players) || players is 0 or > InputDefinition.MostPlayers || !reader.UInt(out var seed) || reader.Rest.Length > StartData.MaxBytes) return false;
            if (room is not null || _rooms.Count >= MostRooms)
            {
                End(guest, room is not null ? NetProblem.RoomTaken : NetProblem.RelayFull);
                return true;
            }
            room = _rooms[name] = new Room { Name = name, Build = build, InputBytes = inputBytes, Seed = seed, Data = reader.Rest.ToArray(), Places = new Place?[players] };
        }
        else if (!reader.Rest.IsEmpty) return false;
        else if (room is null || (key != 0 && !Array.Exists(room.Places, place => place?.Key == key)))
        {
            End(guest, NetProblem.NoSuchRoom);
            return true;
        }
        else if (room.Build != build || room.InputBytes != inputBytes)
        {
            End(guest, NetProblem.OtherBuild, room.Build);
            return true;
        }

        var at = 0;
        if (key != 0)
        {
            if (tick > room.Tick) return false;
            at = Array.FindIndex(room.Places, place => place?.Key == key);
            // The one before may not have noticed yet that its connection is gone.
            if (room.Places[at]!.Guest is { } old) Close(old);
        }
        else
        {
            tick = 0;
            at = Array.IndexOf(room.Places, null);
            // Somebody who left without a word gives up the place only for another one.
            if (at < 0) at = Array.FindIndex(room.Places, static place => place is { IsHere: false, IsReady: false, Guest: null });
            if (at < 0)
            {
                End(guest, NetProblem.RoomFull);
                return true;
            }
            room.Places[at] = new() { Key = BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8)) | 1 };
        }
        var place = room.Places[at]!;
        (place.Guest, guest.Room, guest.Place, guest.Tick) = (guest, room, at, tick);
        guest.LogAt = OffsetOf(room, tick);
        guest.Line.Send(new Writer(ToPlayer.Welcome).Byte(at + 1).ULong(place.Key).UInt(room.Seed).UInt(room.Tick).Bytes(room.Data).Message);
        return true;
    }

    private static int OffsetOf(Room room, uint tick)
    {
        var at = room.Marks[(int)(tick / MarkEvery)];
        for (tick %= MarkEvery; tick > 0; tick--)
        {
            Tick.TryRead(room.Log.AsSpan(at, room.LogLength - at), room.InputBytes, out _, out var length);
            at += length;
        }
        return at;
    }

    private void Compare(Room room, int place, uint tick, ulong hash)
    {
        if (tick == 0 || tick % HashEvery != 0 || tick > room.Tick || tick + 10 * HashEvery < room.Tick) return;
        if (!room.Hashes.TryGetValue(tick, out var first))
        {
            room.Hashes[tick] = (hash, place);
            foreach (var old in room.Hashes.Keys.Where(old => old + 10 * HashEvery < room.Tick).ToArray()) room.Hashes.Remove(old);
        }
        else if (first.Hash != hash)
        {
            End(room, NetProblem.WorldsDiffer, $"{tick} {first.Place + 1} {place + 1}");
        }
    }

    /// <summary>Does what is due. To be called often: a tick is not sealed before it.</summary>
    public void Advance()
    {
        var time = now();
        foreach (var room in _rooms.Values.ToArray())
        {
            // A machine that stood still does not have to make up for it.
            if (time - room.NextAt > 1) room.NextAt = time;
            // One who asks 60 times in a second must not miss a tick by the last digit.
            while (room.NextAt <= time + 0.0005 && _rooms.ContainsKey(room.Name))
            {
                room.NextAt += TickSeconds;
                Seal(room, time);
            }
            if (Array.TrueForAll(room.Places, static place => place is null or { IsHere: false, Guest: null })) _rooms.Remove(room.Name);
        }
        foreach (var guest in _guests.ToArray())
        {
            if (time - guest.HeardAt > (guest.Room is null ? SaysHelloWithin : SilentUntilClosed)) Close(guest);
            else SendTicks(guest);
        }
    }

    private void Seal(Room room, double time)
    {
        if (room.Tick >= MostTicks || room.LogLength > MostLogBytes)
        {
            End(room, NetProblem.TimeUp);
            return;
        }
        room.Tick++;
        byte here = 0, changed = 0;
        Span<byte> inputs = stackalloc byte[InputDefinition.MostPlayers * InputDefinition.MostBytes];
        var length = 0;
        for (var i = 0; i < room.Places.Length; i++)
        {
            if (room.Places[i] is not { } place) continue;
            if (place.IsHere && time - place.HeardAt > SilentUntilLeft) place.IsHere = false;
            if (!place.IsHere && place.IsReady) (place.IsHere, place.HeardAt, place.Window, place.Last) = (true, time, new(Ahead, room.Tick - 1), new byte[room.InputBytes]);
            place.IsReady = false;
            if (!place.IsHere) continue;
            here |= (byte)(1 << i);
            var input = place.Window.Advance(place.Last);
            if (input.AsSpan().SequenceEqual(place.Last)) continue;
            place.Last = input;
            changed |= (byte)(1 << i);
            input.CopyTo(inputs[length..]);
            length += input.Length;
        }
        if (room.LogLength + 2 + length > room.Log.Length) Array.Resize(ref room.Log, room.Log.Length * 2);
        room.Log[room.LogLength++] = here;
        room.Log[room.LogLength++] = changed;
        inputs[..length].CopyTo(room.Log.AsSpan(room.LogLength));
        room.LogLength += length;
        if (room.Tick % MarkEvery == 0) room.Marks.Add(room.LogLength);
    }

    /// <summary>Those that were and the new ones alike, as many as the line takes.</summary>
    private static void SendTicks(Guest guest)
    {
        if (guest.Room is not { } room) return;
        while (guest.Tick < room.Tick && guest.Line.Waiting < MostWaiting)
        {
            var (first, end) = (guest.Tick + 1, guest.LogAt);
            while (guest.Tick < room.Tick && end - guest.LogAt < MostTicksBytes)
            {
                Tick.TryRead(room.Log.AsSpan(end, room.LogLength - end), room.InputBytes, out _, out var length);
                end += length;
                guest.Tick++;
            }
            guest.Line.Send(new Writer(ToPlayer.Ticks).Byte((sbyte)(guest.Early ?? sbyte.MaxValue)).UInt(first).Bytes(room.Log.AsSpan(guest.LogAt, end - guest.LogAt)).Message);
            (guest.LogAt, guest.Early) = (end, null);
        }
    }

    private void End(Guest guest, NetProblem why, string text = "")
    {
        guest.Line.Send(new Writer(ToPlayer.Over).Byte((int)why).Text(text, 255).Message);
        Close(guest);
    }

    private void Close(Guest guest)
    {
        guest.Line.Close();
        Leave(guest);
    }

    private void End(Room room, NetProblem why, string text = "")
    {
        _rooms.Remove(room.Name);
        foreach (var guest in room.Places.Select(static place => place?.Guest).OfType<Guest>().ToArray()) End(guest, why, text);
    }
}
