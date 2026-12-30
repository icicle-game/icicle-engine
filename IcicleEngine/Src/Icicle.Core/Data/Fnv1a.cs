using System.Buffers;
using System.Globalization;
using System.Text;

namespace Icicle.Core;

/// <summary>FNV-1a 64-bit and 32-bit non-cryptographic hashing matching engine wire format.</summary>
public static class Fnv1a
{
    public const ulong OffsetBasis64 = 0xcbf29ce484222325UL;
    public const ulong Prime64 = 0x100000001b3UL;
    public const uint OffsetBasis32 = 0x811c9dc5U;
    public const uint Prime32 = 0x01000193U;

    public static Hasher64 CreateHasher64() => new(OffsetBasis64);

    public static ulong Hash64Value(ReadOnlySpan<byte> bytes)
    {
        var h = OffsetBasis64;
        foreach (var b in bytes)
        {
            unchecked
            {
                h ^= b;
                h *= Prime64;
            }
        }
        return h;
    }

    public static ulong Hash64Value(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= 512)
        {
            Span<byte> buf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(text, buf);
            return Hash64Value(buf[..len]);
        }
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(text, rented);
            return Hash64Value(rented.AsSpan(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Returns the 16-character lowercase hexadecimal FNV-1a 64-bit digest.</summary>
    public static string Hash64(ReadOnlySpan<byte> bytes) =>
        Hash64Value(bytes).ToString("x16", CultureInfo.InvariantCulture);

    /// <summary>Returns the 16-character lowercase hexadecimal FNV-1a 64-bit digest of UTF-8 text.</summary>
    public static string Hash64(string text) =>
        Hash64Value(text).ToString("x16", CultureInfo.InvariantCulture);

    public static uint Hash32Value(ReadOnlySpan<byte> bytes)
    {
        var h = OffsetBasis32;
        foreach (var b in bytes)
        {
            unchecked
            {
                h ^= b;
                h *= Prime32;
            }
        }
        return h;
    }

    public static uint Hash32Value(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= 512)
        {
            Span<byte> buf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(text, buf);
            return Hash32Value(buf[..len]);
        }
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(text, rented);
            return Hash32Value(rented.AsSpan(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Returns the 8-character lowercase hexadecimal FNV-1a 32-bit digest.</summary>
    public static string Hash32(ReadOnlySpan<byte> bytes) =>
        Hash32Value(bytes).ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>Returns the 8-character lowercase hexadecimal FNV-1a 32-bit digest of UTF-8 text.</summary>
    public static string Hash32(string text) =>
        Hash32Value(text).ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>Incremental FNV-1a 64-bit hasher.</summary>
    public struct Hasher64
    {
        private ulong _state;

        internal Hasher64(ulong seed) => _state = seed;

        public readonly ulong Value => _state;

        public void Update(ReadOnlySpan<byte> bytes)
        {
            var h = _state;
            foreach (var b in bytes)
            {
                unchecked
                {
                    h ^= b;
                    h *= Prime64;
                }
            }
            _state = h;
        }

        public void Update(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            if (maxBytes <= 512)
            {
                Span<byte> buf = stackalloc byte[maxBytes];
                var len = Encoding.UTF8.GetBytes(text, buf);
                Update(buf[..len]);
                return;
            }
            var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var len = Encoding.UTF8.GetBytes(text, rented);
                Update(rented.AsSpan(0, len));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public readonly string Digest() =>
            _state.ToString("x16", CultureInfo.InvariantCulture);
    }
}
