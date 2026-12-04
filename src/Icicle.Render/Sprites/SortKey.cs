using System.Runtime.CompilerServices;

namespace Icicle.Render.Sprites;

/// <summary>
/// A 64-bit Sort Key split into two <c>u32</c> words; the lower key draws first.
/// High to low: Sorting Layer index (8 bits), order within layer (<c>i16</c> biased by <c>0x8000</c>),
/// IEEE-754 order-preserving <c>f32</c> axis projection (32 bits, <c>-0</c> and <c>NaN</c> normalized to <c>0</c>),
/// and order within the Sort Group (8 bits).
/// </summary>
public readonly record struct SortKeyValue(uint Hi, uint Lo) : IComparable<SortKeyValue>
{
    public ulong Packed => ((ulong)Hi << 32) | Lo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(SortKeyValue other)
    {
        var cmp = Hi.CompareTo(other.Hi);
        return cmp != 0 ? cmp : Lo.CompareTo(other.Lo);
    }

    public static bool operator <(SortKeyValue left, SortKeyValue right) => left.CompareTo(right) < 0;
    public static bool operator <=(SortKeyValue left, SortKeyValue right) => left.CompareTo(right) <= 0;
    public static bool operator >(SortKeyValue left, SortKeyValue right) => left.CompareTo(right) > 0;
    public static bool operator >=(SortKeyValue left, SortKeyValue right) => left.CompareTo(right) >= 0;
}

/// <summary>Packs 2D sprite sorting keys into a comparable 64-bit unsigned representation.</summary>
public static class SortKeyPacker
{
    private static int ClampTrunc(double value, int min, int max)
    {
        if (double.IsNaN(value) || value == 0.0) return Math.Clamp(0, min, max);
        var t = Math.Truncate(value);
        if (t <= min) return min;
        if (t >= max) return max;
        return (int)t;
    }

    /// <summary>
    /// Packs, from high bits to low: the Sorting Layer index (8 bits), the order within the layer
    /// (<c>i16</c>), the position's projection on the layer's Sort Axis (<c>f32</c>), and the order
    /// within the Sort Group (8 bits). Out-of-range integers are clamped.
    /// </summary>
    public static SortKeyValue Pack(int layer, int order, float projection, int groupOrder = 0)
    {
        // -0 and NaN read as 0, so equal positions give equal keys.
        var normalized = float.IsNaN(projection) || projection == 0f ? 0f : projection;
        var b = BitConverter.SingleToUInt32Bits(normalized);
        // Flipping the sign bit, or every bit of a negative, makes the f32 order an unsigned order.
        var p = (b & 0x8000_0000u) != 0u ? ~b : b | 0x8000_0000u;

        var clampedLayer = (uint)Math.Clamp(layer, 0, 255);
        var clampedOrder = (uint)(Math.Clamp(order, -0x8000, 0x7FFF) + 0x8000);
        var clampedGroup = (uint)Math.Clamp(groupOrder, 0, 255);

        var hi = (clampedLayer << 24) | (clampedOrder << 8) | (p >> 24);
        var lo = (p << 8) | clampedGroup;
        return new SortKeyValue(hi, lo);
    }

    public static SortKeyValue Pack(double layer, double order, double projection, double groupOrder = 0) =>
        Pack(
            ClampTrunc(layer, 0, 255),
            ClampTrunc(order, -0x8000, 0x7FFF),
            double.IsNaN(projection) || projection == 0.0 ? 0f : (float)projection,
            ClampTrunc(groupOrder, 0, 255));
}
