using System.Buffers;

namespace Icicle.Importers;

/// <summary>Deterministic hashing (with O(n log n) sort fallback) for integer rows of fixed width.</summary>
internal static class RowIds
{
    public static int CanonicalFloatBits(float x)
    {
        if (float.IsNaN(x))
            return 0x7fc00000;
        if (x == 0f)
            return 0;
        return BitConverter.SingleToInt32Bits(x);
    }

    /// <summary>
    /// Numbers distinct rows of <paramref name="width"/> integers in order of first appearance.
    /// Returns per-row <c>Ids</c> and <c>First</c> (the row index where each id first appeared).
    /// </summary>
    public static (uint[] Ids, uint[] First) Compute(ReadOnlySpan<int> rows, int width)
    {
        int count = rows.Length / width;
        if (count == 0)
            return ([], []);

        uint[] ids = new uint[count];
        uint[] first = new uint[count];
        long size = 16;
        long needed = (long)count * 2L;
        while (size < needed)
            size <<= 1;
        int slotLen = (int)size;
        uint[] slots = ArrayPool<uint>.Shared.Rent(slotLen);
        try
        {
            Array.Clear(slots, 0, slotLen);
            int mask = slotLen - 1;
            uint next = 0;
            long collisions = 0;
            long maxCollisions = (long)count * 8L;

            for (int row = 0; row < count; row++)
            {
                int at = row * width;
                uint hash = 0;
                for (int k = 0; k < width; k++)
                {
                    hash = unchecked((hash ^ (uint)rows[at + k]) * 0x9e3779b1u);
                    hash ^= hash >> 15;
                }
                for (int slot = (int)(hash & (uint)mask); ; slot = (slot + 1) & mask)
                {
                    uint stored = slots[slot];
                    if (stored == 0)
                    {
                        ids[row] = next;
                        first[next++] = (uint)row;
                        slots[slot] = next;
                        break;
                    }
                    uint id = stored - 1u;
                    int other = (int)first[id] * width;
                    int k = 0;
                    while (k < width && rows[other + k] == rows[at + k])
                        k++;
                    if (k == width)
                    {
                        ids[row] = id;
                        break;
                    }
                    if (++collisions > maxCollisions)
                        return ComputeBySorting(rows.ToArray(), width);
                }
            }

            if (next == (uint)first.Length)
                return (ids, first);
            Array.Resize(ref first, (int)next);
            return (ids, first);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(slots);
        }
    }

    private static (uint[] Ids, uint[] First) ComputeBySorting(int[] rows, int width)
    {
        int count = rows.Length / width;
        uint[] sorted = new uint[count];
        for (int i = 0; i < count; i++)
            sorted[i] = (uint)i;

        int CompareRows(uint a, uint b)
        {
            int oa = (int)a * width;
            int ob = (int)b * width;
            for (int k = 0; k < width; k++)
            {
                int va = rows[oa + k], vb = rows[ob + k];
                if (va != vb)
                    return va < vb ? -1 : 1;
            }
            return 0;
        }

        Array.Sort(sorted, (a, b) =>
        {
            int way = CompareRows(a, b);
            return way != 0 ? way : a.CompareTo(b);
        });

        uint[] ids = new uint[count];
        for (int i = 0; i < count; i++)
        {
            bool same = i > 0 && CompareRows(sorted[i - 1], sorted[i]) == 0;
            ids[sorted[i]] = same ? ids[sorted[i - 1]] : sorted[i];
        }

        var first = new List<uint>();
        for (uint row = 0; row < (uint)count; row++)
        {
            if (ids[row] == row)
            {
                ids[row] = (uint)first.Count;
                first.Add(row);
            }
            else
            {
                ids[row] = ids[ids[row]];
            }
        }
        return (ids, [.. first]);
    }
}
