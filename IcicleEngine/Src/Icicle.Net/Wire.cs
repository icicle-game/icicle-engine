using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Icicle.Net;

/// <summary>What begins a message of a player to the relay.</summary>
internal enum ToRelay : byte
{
    /// <summary>Who one is and which room one wants: the first message.</summary>
    Hello = 1,
    /// <summary>One has caught up and wants to be in the game from the next tick on.</summary>
    Ready,
    /// <summary>What one does in a tick.</summary>
    Input,
    /// <summary>The World Hash after a tick.</summary>
    Hash,
    /// <summary>One leaves, and does not come back.</summary>
    Bye,
}

/// <summary>What begins a message of the relay to a player.</summary>
internal enum ToPlayer : byte
{
    /// <summary>The place one has got, and what the game begins with.</summary>
    Welcome = 1,
    /// <summary>Ticks in their order: those that were, for one who comes, and then each as it is sealed.</summary>
    Ticks,
    /// <summary>The end, with its reason. Nothing follows.</summary>
    Over,
}

/// <summary>What all players do in one tick, as the relay has sealed it.</summary>
/// <param name="Here">Who is in the game, a bit for each.</param>
/// <param name="Changed">Whose input is another than in the tick before.</param>
/// <param name="Inputs">The input of each of these.</param>
internal readonly ref struct Tick(byte here, byte changed, ReadOnlySpan<byte> inputs)
{
    public byte Here { get; } = here;
    public byte Changed { get; } = changed;
    public ReadOnlySpan<byte> Inputs { get; } = inputs;

    /// <summary>Reads the first of <paramref name="ticks"/>, in which an input takes <paramref name="inputBytes"/>; false when it is cut off.</summary>
    public static bool TryRead(ReadOnlySpan<byte> ticks, int inputBytes, out Tick tick, out int length)
    {
        tick = default;
        length = 0;
        if (ticks.Length < 2 || 2 + BitOperations.PopCount(ticks[1]) * inputBytes is var whole && whole > ticks.Length) return false;
        length = whole;
        tick = new(ticks[0], ticks[1], ticks[2..whole]);
        return true;
    }
}

/// <summary>Takes a message apart. Each call says whether there was as much; nothing it is given makes it throw.</summary>
internal ref struct Reader(ReadOnlySpan<byte> message)
{
    public ReadOnlySpan<byte> Rest { get; private set; } = message;

    public bool Bytes(int count, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (Rest.Length < count) return false;
        bytes = Rest[..count];
        Rest = Rest[count..];
        return true;
    }

    public bool Byte(out byte value)
    {
        var there = Bytes(1, out var bytes);
        value = there ? bytes[0] : (byte)0;
        return there;
    }

    public bool UInt(out uint value)
    {
        var there = Bytes(4, out var bytes);
        value = there ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
        return there;
    }

    public bool ULong(out ulong value)
    {
        var there = Bytes(8, out var bytes);
        value = there ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        return there;
    }

    /// <summary>A text after a byte with its length.</summary>
    public bool Text(int most, out string text)
    {
        text = "";
        if (!Byte(out var length) || length > most || !Bytes(length, out var bytes)) return false;
        text = Encoding.UTF8.GetString(bytes);
        return true;
    }
}

/// <summary>Puts a message together.</summary>
internal sealed class Writer
{
    private readonly MemoryStream _stream = new();

    public Writer(ToRelay kind) => _stream.WriteByte((byte)kind);
    public Writer(ToPlayer kind) => _stream.WriteByte((byte)kind);

    public Writer Byte(int value)
    {
        _stream.WriteByte((byte)value);
        return this;
    }

    public Writer UInt(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return Bytes(bytes);
    }

    public Writer ULong(ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return Bytes(bytes);
    }

    public Writer Bytes(ReadOnlySpan<byte> bytes)
    {
        _stream.Write(bytes);
        return this;
    }

    /// <summary>A text after a byte with its length, cut to <paramref name="most"/> bytes.</summary>
    public Writer Text(string text, int most)
    {
        var bytes = Encoding.UTF8.GetBytes(text).AsSpan();
        if (bytes.Length > most) bytes = bytes[..most];
        return Byte(bytes.Length).Bytes(bytes);
    }

    public ReadOnlySpan<byte> Message => _stream.GetBuffer().AsSpan(0, (int)_stream.Length);
}
