namespace Icicle.Core;

/// <summary>
/// Packed entity handle: low 32 bits are the slot index, next 21 bits are the generation
/// (up to <see cref="MaxGeneration"/>; once exhausted the index retires permanently).
/// Bit 63 marks temporary entities allocated by deferred <see cref="Commands"/>.
/// </summary>
public readonly record struct Entity(ulong Raw)
{
    public const uint MaxGeneration = (1u << 21) - 1u;
    public const uint RetiredGeneration = 1u << 21;
    private const ulong IndexMask = 0xFFFF_FFFFUL;
    private const ulong GenerationMask = 0x1F_FFFFUL;
    private const ulong TemporaryBit = 1UL << 63;

    /// <summary>Sentinel handle that is never alive (matches 2^53 - 1).</summary>
    public static Entity None => new(0x001F_FFFF_FFFF_FFFFUL);

    public uint Index => (uint)(Raw & IndexMask);

    public uint Generation => (uint)((Raw >> 32) & GenerationMask);

    public bool IsNone => Raw == None.Raw;

    public bool IsTemporary => (Raw & TemporaryBit) != 0;

    public uint TempId => (uint)(Raw & IndexMask);

    public static Entity FromParts(uint index, uint generation)
    {
        if (generation > MaxGeneration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(generation),
                generation,
                $"Generation must be in [0, {MaxGeneration}].");
        }
        return new Entity(index | ((ulong)generation << 32));
    }

    public static Entity Temporary(uint id) => new(TemporaryBit | id);

    /// <summary>Converts a signed integer (negative values map to temporary entity handles: -1 -> 0, -2 -> 1).</summary>
    public static Entity FromSigned(long value) =>
        value < 0 ? Temporary((uint)(-value - 1)) : new Entity((ulong)value);

    public override string ToString() =>
        IsNone ? "Entity(None)" :
        IsTemporary ? $"Entity(Temp:{TempId})" :
        $"Entity({Index}v{Generation})";
}
