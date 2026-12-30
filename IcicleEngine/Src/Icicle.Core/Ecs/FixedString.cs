using System.Runtime.CompilerServices;
using System.Text;

namespace Icicle.Core;

internal static class FixedText
{
    public static void Write(Span<byte> bytes, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > bytes.Length)
            throw new ArgumentOutOfRangeException(nameof(text), $"\"{text}\" is longer than {bytes.Length} UTF-8 bytes.");
        bytes.Clear();
        Encoding.UTF8.GetBytes(text, bytes);
    }

    public static string Read(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes.IndexOf((byte)0) is >= 0 and var end ? bytes[..end] : bytes);
}

/// <summary>A text of at most 32 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.</summary>
[InlineArray(32)]
public struct FixedString32 : IEquatable<FixedString32>
{
    private byte _first;

    public static implicit operator FixedString32(string text)
    {
        var value = default(FixedString32);
        FixedText.Write(value, text);
        return value;
    }

    public override readonly string ToString() => FixedText.Read(this);
    public readonly bool Equals(FixedString32 other) => ((ReadOnlySpan<byte>)this).SequenceEqual(other);
    public override readonly bool Equals(object? obj) => obj is FixedString32 other && Equals(other);
    public override readonly int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public static bool operator ==(FixedString32 left, FixedString32 right) => left.Equals(right);
    public static bool operator !=(FixedString32 left, FixedString32 right) => !left.Equals(right);
}

/// <summary>A text of at most 64 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.</summary>
[InlineArray(64)]
public struct FixedString64 : IEquatable<FixedString64>
{
    private byte _first;

    public static implicit operator FixedString64(string text)
    {
        var value = default(FixedString64);
        FixedText.Write(value, text);
        return value;
    }

    public override readonly string ToString() => FixedText.Read(this);
    public readonly bool Equals(FixedString64 other) => ((ReadOnlySpan<byte>)this).SequenceEqual(other);
    public override readonly bool Equals(object? obj) => obj is FixedString64 other && Equals(other);
    public override readonly int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public static bool operator ==(FixedString64 left, FixedString64 right) => left.Equals(right);
    public static bool operator !=(FixedString64 left, FixedString64 right) => !left.Equals(right);
}

/// <summary>A text of at most 128 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.</summary>
[InlineArray(128)]
public struct FixedString128 : IEquatable<FixedString128>
{
    private byte _first;

    public static implicit operator FixedString128(string text)
    {
        var value = default(FixedString128);
        FixedText.Write(value, text);
        return value;
    }

    public override readonly string ToString() => FixedText.Read(this);
    public readonly bool Equals(FixedString128 other) => ((ReadOnlySpan<byte>)this).SequenceEqual(other);
    public override readonly bool Equals(object? obj) => obj is FixedString128 other && Equals(other);
    public override readonly int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public static bool operator ==(FixedString128 left, FixedString128 right) => left.Equals(right);
    public static bool operator !=(FixedString128 left, FixedString128 right) => !left.Equals(right);
}

/// <summary>A text of at most 256 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.</summary>
[InlineArray(256)]
public struct FixedString256 : IEquatable<FixedString256>
{
    private byte _first;

    public static implicit operator FixedString256(string text)
    {
        var value = default(FixedString256);
        FixedText.Write(value, text);
        return value;
    }

    public override readonly string ToString() => FixedText.Read(this);
    public readonly bool Equals(FixedString256 other) => ((ReadOnlySpan<byte>)this).SequenceEqual(other);
    public override readonly bool Equals(object? obj) => obj is FixedString256 other && Equals(other);
    public override readonly int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public static bool operator ==(FixedString256 left, FixedString256 right) => left.Equals(right);
    public static bool operator !=(FixedString256 left, FixedString256 right) => !left.Equals(right);
}
