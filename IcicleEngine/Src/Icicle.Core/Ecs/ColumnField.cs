using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Icicle.Core;

/// <summary>
/// One field of a Component or Resource, read and written as the value it holds. Where the field sits in a row, the
/// default its words are masked with, and the conversion to <typeparamref name="T"/> are known only here. Get it once
/// from the <see cref="ComponentSchema"/> and keep it; reading and writing allocate nothing.
/// </summary>
/// <typeparam name="T">
/// <c>float</c>, <c>int</c>, <c>uint</c>, <c>bool</c>, <see cref="Entity"/>, <see cref="Vector2"/>, <see cref="Vector3"/>,
/// <see cref="Vector4"/> or <see cref="Quaternion"/>. A <c>uint</c> also holds an asset handle, or the index of an enum field's name; a vector also
/// holds an array of that many floats.
/// </typeparam>
public readonly struct ColumnField<T> where T : unmanaged
{
    private readonly int _offset;
    private readonly Vector128<uint> _mask;

    internal ColumnField(string name, FieldSchema field, int wordOffset, ReadOnlySpan<uint> mask)
    {
        var holds =
            typeof(T) == typeof(float) ? field.Kind == FieldKind.F32 :
            typeof(T) == typeof(int) ? field.Kind == FieldKind.I32 :
            typeof(T) == typeof(uint) ? field.Kind is FieldKind.U32 or FieldKind.Enum or FieldKind.Asset :
            typeof(T) == typeof(bool) ? field.Kind == FieldKind.Bool :
            typeof(T) == typeof(Entity) ? field.IsEntity :
            (typeof(T) == typeof(Vector2) || typeof(T) == typeof(Vector3) || typeof(T) == typeof(Vector4) || typeof(T) == typeof(Quaternion)) &&
            field is { Kind: FieldKind.Vector or FieldKind.Array, Element.Kind: FieldKind.F32 } && field.Size == Unsafe.SizeOf<T>();
        if (!holds) throw new ArgumentException($"Field \"{name}\" is {field.Size / 4} words of {field.Element?.Kind ?? field.Kind}, not a {typeof(T).Name}.", nameof(name));
        _offset = wordOffset;
        Span<uint> four = stackalloc uint[4];
        mask.CopyTo(four);
        _mask = Vector128.Create<uint>(four);
    }

    /// <summary>Reads the field of the row that begins at word <paramref name="row"/> of <paramref name="words"/>; a Resource is one row at 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read(ReadOnlySpan<uint> words, int row)
    {
        var at = row + _offset;
        if (typeof(T) == typeof(bool)) return Unsafe.BitCast<bool, T>((words[at] ^ _mask.ToScalar()) != 0u);
        if (Unsafe.SizeOf<T>() == 4) return Unsafe.BitCast<uint, T>(words[at] ^ _mask.ToScalar());
        if (typeof(T) == typeof(Entity)) return Unsafe.BitCast<ulong, T>(MemoryMarshal.Cast<uint, ulong>(words.Slice(at, 2))[0] ^ _mask.AsUInt64().ToScalar());
        var floats = MemoryMarshal.Cast<uint, float>(words.Slice(at, Unsafe.SizeOf<T>() / 4));
        if (typeof(T) == typeof(Vector2)) return Unsafe.BitCast<Vector2, T>(Masked(new Vector2(floats).AsVector128()).AsVector2());
        if (typeof(T) == typeof(Vector3)) return Unsafe.BitCast<Vector3, T>(Masked(new Vector3(floats).AsVector128()).AsVector3());
        return Unsafe.BitCast<Vector4, T>(Masked(new Vector4(floats).AsVector128()).AsVector4());
    }

    /// <summary>Writes the field of the row that begins at word <paramref name="row"/> of <paramref name="words"/>. Every NaN is stored as the same one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(Span<uint> words, int row, T value)
    {
        var at = row + _offset;
        if (typeof(T) == typeof(bool)) words[at] = (Unsafe.BitCast<T, bool>(value) ? 1u : 0u) ^ _mask.ToScalar();
        else if (typeof(T) == typeof(float)) words[at] = FieldSchema.FloatToCanonicalBits(Unsafe.BitCast<T, float>(value)) ^ _mask.ToScalar();
        else if (Unsafe.SizeOf<T>() == 4) words[at] = Unsafe.BitCast<T, uint>(value) ^ _mask.ToScalar();
        else if (typeof(T) == typeof(Entity)) MemoryMarshal.Cast<uint, ulong>(words.Slice(at, 2))[0] = Unsafe.BitCast<T, ulong>(value) ^ _mask.AsUInt64().ToScalar();
        else
        {
            var floats = MemoryMarshal.Cast<uint, float>(words.Slice(at, Unsafe.SizeOf<T>() / 4));
            if (typeof(T) == typeof(Vector2)) Masked(Canonical(Unsafe.BitCast<T, Vector2>(value).AsVector128())).AsVector2().CopyTo(floats);
            else if (typeof(T) == typeof(Vector3)) Masked(Canonical(Unsafe.BitCast<T, Vector3>(value).AsVector128())).AsVector3().CopyTo(floats);
            else Masked(Canonical(Unsafe.BitCast<T, Vector4>(value).AsVector128())).CopyTo(floats);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<float> Masked(Vector128<float> value) => (value.AsUInt32() ^ _mask).AsSingle();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Canonical(Vector128<float> value) =>
        Vector128.ConditionalSelect(Vector128.Equals(value, value), value, Vector128.Create(FieldSchema.FloatToCanonicalBits(float.NaN)).AsSingle());
}
