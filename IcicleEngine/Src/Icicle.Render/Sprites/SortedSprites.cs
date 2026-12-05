using System.Numerics;
using System.Runtime.InteropServices;

namespace Icicle.Render.Sprites;

/// <summary>A run of <see cref="Count"/> sorted slots from index <see cref="First"/> sharing one Draw Bucket.</summary>
public readonly record struct SpriteSegment(int First, int Count, int Bucket);

/// <summary>
/// The Sprite Pool slots in draw order and their segment table. Changes are buffered until
/// <see cref="Update"/>, which incrementally merges only changed slots using a dense dirty bitset
/// and stable LSD 8-bit radix sort.
/// </summary>
public sealed class SortedSprites
{
    private readonly record struct Entry(ulong Key, int Bucket, bool Present);
    private readonly record struct KeySlot(ulong Key, int Slot);

    private Entry[] _entries = [];
    private uint[] _changedBits = [];
    private int _changedMinWord = int.MaxValue;
    private int _changedMaxWord = -1;
    private int _changedCount;
    private readonly List<int> _kept = [];
    private KeySlot[] _radixA = [];
    private KeySlot[] _radixB = [];
    private readonly List<int> _slots = [];
    private readonly List<SpriteSegment> _segments = [];

    /// <summary>Slot indices in draw order: by <see cref="SortKeyValue"/>, then by slot.</summary>
    public IReadOnlyList<int> Slots => _slots;

    /// <summary>Zero-copy view of <see cref="Slots"/> reinterpreted as unsigned 32-bit GPU words.</summary>
    public ReadOnlySpan<uint> SlotWords => MemoryMarshal.Cast<int, uint>(CollectionsMarshal.AsSpan(_slots));

    /// <summary>Contiguous runs of <see cref="Slots"/> sharing a Draw Bucket.</summary>
    public IReadOnlyList<SpriteSegment> Segments => _segments;

    public void Set(int slot, SortKeyValue key, int bucket)
    {
        if (slot >= _entries.Length)
            Array.Resize(ref _entries, Math.Max(slot + 1, Math.Max(16, _entries.Length * 2)));
        var packed = key.Packed;
        ref var old = ref _entries[slot];
        if (old.Present && old.Key == packed && old.Bucket == bucket) return;
        old = new Entry(packed, bucket, Present: true);
        MarkChanged(slot);
    }

    public void Delete(int slot)
    {
        if ((uint)slot >= (uint)_entries.Length || !_entries[slot].Present) return;
        _entries[slot] = default;
        MarkChanged(slot);
    }

    /// <summary>Applies changes since the last call; returns whether <see cref="Slots"/> or <see cref="Segments"/> changed.</summary>
    public bool Update()
    {
        if (_changedCount == 0) return false;

        _kept.Clear();
        var prevSlots = CollectionsMarshal.AsSpan(_slots);
        if (prevSlots.Length > 0)
        {
            if (_kept.Capacity < prevSlots.Length) _kept.Capacity = prevSlots.Length;
            var bits = _changedBits;
            var bitsLen = (uint)bits.Length;
            for (var idx = 0; idx < prevSlots.Length; idx++)
            {
                var s = prevSlots[idx];
                var word = (uint)(s >>> 5);
                if (word >= bitsLen || (bits[word] & (1u << (s & 31))) == 0u)
                    _kept.Add(s);
            }
        }

        if (_radixA.Length < _changedCount)
            _radixA = new KeySlot[Math.Max(_changedCount, Math.Max(16, _radixA.Length * 2))];

        var movedCount = 0;
        var entries = _entries;
        for (var w = _changedMinWord; w <= _changedMaxWord; w++)
        {
            var mask = _changedBits[w];
            if (mask == 0u) continue;
            _changedBits[w] = 0u;
            var baseSlot = w << 5;
            while (mask != 0u)
            {
                var tz = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1u;
                var s = baseSlot + tz;
                if ((uint)s < (uint)entries.Length && entries[s].Present)
                    _radixA[movedCount++] = new KeySlot(entries[s].Key, s);
            }
        }
        _changedMinWord = int.MaxValue;
        _changedMaxWord = -1;
        _changedCount = 0;

        // Input is scanned in strictly ascending slot order, so stable sorting preserves (Hi, Lo, slot) order.
        var sorted = SortMoved(movedCount);

        var keptCount = _kept.Count;
        var total = keptCount + movedCount;
        CollectionsMarshal.SetCount(_slots, total);
        var outSpan = CollectionsMarshal.AsSpan(_slots);
        if (keptCount == 0)
        {
            for (var k = 0; k < movedCount; k++)
                outSpan[k] = sorted[k].Slot;
        }
        else if (movedCount == 0)
        {
            CollectionsMarshal.AsSpan(_kept).CopyTo(outSpan);
        }
        else
        {
            var keptSpan = CollectionsMarshal.AsSpan(_kept);
            int i = 0, j = 0, o = 0;
            var ks = keptSpan[0];
            var kk = entries[ks].Key;
            var ms = sorted[0].Slot;
            var mk = sorted[0].Key;
            while (true)
            {
                if (kk < mk || (kk == mk && ks < ms))
                {
                    outSpan[o++] = ks;
                    if (++i >= keptCount)
                    {
                        for (; j < movedCount; j++) outSpan[o++] = sorted[j].Slot;
                        break;
                    }
                    ks = keptSpan[i];
                    kk = entries[ks].Key;
                }
                else
                {
                    outSpan[o++] = ms;
                    if (++j >= movedCount)
                    {
                        keptSpan.Slice(i, keptCount - i).CopyTo(outSpan.Slice(o));
                        break;
                    }
                    ms = sorted[j].Slot;
                    mk = sorted[j].Key;
                }
            }
        }

        _segments.Clear();
        if (total == 0)
            return true;

        var first = 0;
        var firstBucket = entries[outSpan[0]].Bucket;
        for (var idx = 1; idx <= total; idx++)
        {
            if (idx < total && entries[outSpan[idx]].Bucket == firstBucket) continue;
            _segments.Add(new SpriteSegment(first, idx - first, firstBucket));
            if (idx < total)
            {
                first = idx;
                firstBucket = entries[outSpan[idx]].Bucket;
            }
        }
        return true;
    }

    private void MarkChanged(int slot)
    {
        var word = slot >>> 5;
        if (word >= _changedBits.Length)
            Array.Resize(ref _changedBits, Math.Max((word + 1) * 2, 16));
        var bit = 1u << (slot & 31);
        if ((_changedBits[word] & bit) == 0u)
        {
            _changedBits[word] |= bit;
            _changedCount++;
            if (word < _changedMinWord) _changedMinWord = word;
            if (word > _changedMaxWord) _changedMaxWord = word;
        }
    }

    private KeySlot[] SortMoved(int count)
    {
        if (count <= 1) return _radixA;
        if (count < 128)
        {
            var span = _radixA.AsSpan(0, count);
            for (var i = 1; i < count; i++)
            {
                var item = span[i];
                var j = i - 1;
                while (j >= 0 && span[j].Key > item.Key)
                {
                    span[j + 1] = span[j];
                    j--;
                }
                span[j + 1] = item;
            }
            return _radixA;
        }

        if (_radixB.Length < count)
            _radixB = new KeySlot[Math.Max(count, _radixB.Length * 2)];

        var src = _radixA;
        var dst = _radixB;
        var firstKey = src[0].Key;
        var diff = 0UL;
        for (var i = 1; i < count; i++)
            diff |= src[i].Key ^ firstKey;
        if (diff == 0UL) return src;

        Span<int> counts = stackalloc int[256];
        for (var shift = 0; shift < 64; shift += 8)
        {
            if (((diff >> shift) & 0xFFUL) == 0UL) continue;
            counts.Clear();
            for (var i = 0; i < count; i++)
                counts[(int)((src[i].Key >> shift) & 0xFFUL)]++;
            var sum = 0;
            for (var b = 0; b < 256; b++)
            {
                var c = counts[b];
                counts[b] = sum;
                sum += c;
            }
            for (var i = 0; i < count; i++)
            {
                var item = src[i];
                dst[counts[(int)((item.Key >> shift) & 0xFFUL)]++] = item;
            }
            (src, dst) = (dst, src);
        }
        return src;
    }
}
