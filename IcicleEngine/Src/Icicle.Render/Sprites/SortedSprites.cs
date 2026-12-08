using System.Numerics;
using System.Runtime.CompilerServices;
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
    private const int ParallelThreshold = 4096;

    private readonly record struct Entry(ulong Key, int Bucket, bool Present);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct KeySlot(ulong Key, int Slot, int Bucket);

    internal static int KeySlotByteSize => Unsafe.SizeOf<KeySlot>();

    private static bool CanParallel =>
        !OperatingSystem.IsBrowser()
        && RuntimeFeature.IsMultithreadingSupported
        && Environment.ProcessorCount > 1;

    private Entry[] _entries = [];
    private uint[] _changedBits = [];
    private int _changedMinWord = int.MaxValue;
    private int _changedMaxWord = -1;
    private int _changedCount;
    private bool _hasDeletes;
    private readonly List<int> _kept = [];
    private KeySlot[] _radixA = [];
    private KeySlot[] _radixB = [];
    private int[] _partCounts = [];
    private ulong[] _partDiffs = [];
    private int[] _histograms = [];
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

    internal uint[] EnsureCapacityAndGetChangedBits(int slotCount)
    {
        if (slotCount > _entries.Length)
            Array.Resize(ref _entries, Math.Max(slotCount, Math.Max(16, _entries.Length * 2)));
        if (slotCount > 0)
        {
            var neededWords = ((slotCount - 1) >>> 5) + 1;
            if (neededWords > _changedBits.Length)
                Array.Resize(ref _changedBits, Math.Max(neededWords * 2, 16));
        }
        return _changedBits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool WriteEntryUnchecked(int slot, SortKeyValue key, int bucket)
    {
        var packed = key.Packed;
        ref var old = ref _entries[slot];
        if (old.Present && old.Key == packed && old.Bucket == bucket) return false;
        old = new Entry(packed, bucket, Present: true);
        return true;
    }

    internal void MergeChangedRange(int minWord, int maxWord, int addedCount)
    {
        if (maxWord < minWord) return;
        _changedCount += addedCount;
        if (minWord < _changedMinWord) _changedMinWord = minWord;
        if (maxWord > _changedMaxWord) _changedMaxWord = maxWord;
    }

    public void Delete(int slot)
    {
        if ((uint)slot >= (uint)_entries.Length || !_entries[slot].Present) return;
        _entries[slot] = default;
        _hasDeletes = true;
        MarkChanged(slot);
    }

    /// <summary>Applies changes since the last call; returns whether <see cref="Slots"/> or <see cref="Segments"/> changed.</summary>
    public bool Update() => Update(CanParallel);

    internal bool Update(bool allowParallel)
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

        var minWord = _changedMinWord;
        var maxWord = _changedMaxWord;
        var changedCount = _changedCount;
        var hasDeletes = _hasDeletes;
        _changedMinWord = int.MaxValue;
        _changedMaxWord = -1;
        _changedCount = 0;
        _hasDeletes = false;

        var entries = _entries;
        var useParallel = allowParallel && CanParallel;
        var movedCount = useParallel && changedCount >= ParallelThreshold
            ? ScanChangedParallel(entries, _changedBits, minWord, maxWord, hasDeletes)
            : ScanChangedSerial(entries, _changedBits, minWord, maxWord);

        // Input is scanned in strictly ascending slot order, so stable sorting preserves (Hi, Lo, slot) order.
        var sorted = SortMoved(movedCount, useParallel);

        var keptCount = _kept.Count;
        var total = keptCount + movedCount;
        CollectionsMarshal.SetCount(_slots, total);
        var outSpan = CollectionsMarshal.AsSpan(_slots);
        _segments.Clear();

        if (total == 0)
            return true;

        if (keptCount == 0)
        {
            var first = 0;
            var firstBucket = sorted[0].Bucket;
            outSpan[0] = sorted[0].Slot;
            for (var k = 1; k < movedCount; k++)
            {
                var item = sorted[k];
                outSpan[k] = item.Slot;
                if (item.Bucket != firstBucket)
                {
                    _segments.Add(new SpriteSegment(first, k - first, firstBucket));
                    first = k;
                    firstBucket = item.Bucket;
                }
            }
            _segments.Add(new SpriteSegment(first, movedCount - first, firstBucket));
            return true;
        }

        if (movedCount == 0)
        {
            CollectionsMarshal.AsSpan(_kept).CopyTo(outSpan);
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

        var keptSpan = CollectionsMarshal.AsSpan(_kept);
        int i = 0, j = 0, o = 0;
        var ks = keptSpan[0];
        var ke = entries[ks];
        var kk = ke.Key;
        var kb = ke.Bucket;
        var m = sorted[0];
        var segFirst = 0;
        var segBucket = (kk < m.Key || (kk == m.Key && ks < m.Slot)) ? kb : m.Bucket;
        while (true)
        {
            if (kk < m.Key || (kk == m.Key && ks < m.Slot))
            {
                if (kb != segBucket)
                {
                    _segments.Add(new SpriteSegment(segFirst, o - segFirst, segBucket));
                    segFirst = o;
                    segBucket = kb;
                }
                outSpan[o++] = ks;
                if (++i >= keptCount)
                {
                    for (; j < movedCount; j++)
                    {
                        var mj = sorted[j];
                        if (mj.Bucket != segBucket)
                        {
                            _segments.Add(new SpriteSegment(segFirst, o - segFirst, segBucket));
                            segFirst = o;
                            segBucket = mj.Bucket;
                        }
                        outSpan[o++] = mj.Slot;
                    }
                    break;
                }
                ks = keptSpan[i];
                ke = entries[ks];
                kk = ke.Key;
                kb = ke.Bucket;
            }
            else
            {
                if (m.Bucket != segBucket)
                {
                    _segments.Add(new SpriteSegment(segFirst, o - segFirst, segBucket));
                    segFirst = o;
                    segBucket = m.Bucket;
                }
                outSpan[o++] = m.Slot;
                if (++j >= movedCount)
                {
                    for (; i < keptCount; i++)
                    {
                        var ki = keptSpan[i];
                        var b = entries[ki].Bucket;
                        if (b != segBucket)
                        {
                            _segments.Add(new SpriteSegment(segFirst, o - segFirst, segBucket));
                            segFirst = o;
                            segBucket = b;
                        }
                        outSpan[o++] = ki;
                    }
                    break;
                }
                m = sorted[j];
            }
        }
        _segments.Add(new SpriteSegment(segFirst, total - segFirst, segBucket));
        return true;
    }

    private int ScanChangedSerial(Entry[] entries, uint[] changedBits, int minWord, int maxWord)
    {
        var movedCount = 0;
        var radixA = _radixA;
        for (var w = minWord; w <= maxWord; w++)
        {
            var mask = changedBits[w];
            if (mask == 0u) continue;
            changedBits[w] = 0u;
            var baseSlot = w << 5;
            while (mask != 0u)
            {
                var tz = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1u;
                var s = baseSlot + tz;
                if ((uint)s < (uint)entries.Length && entries[s].Present)
                {
                    var e = entries[s];
                    radixA[movedCount++] = new KeySlot(e.Key, s, e.Bucket);
                }
            }
        }
        return movedCount;
    }

    private int ScanChangedParallel(Entry[] entries, uint[] changedBits, int minWord, int maxWord, bool hasDeletes)
    {
        var wordCount = maxWord - minWord + 1;
        var partCount = Math.Min(wordCount, Math.Min(Environment.ProcessorCount, 32));
        if (_partCounts.Length < partCount)
            _partCounts = new int[partCount];
        var partCounts = _partCounts;

        if (!hasDeletes)
        {
            Parallel.For(0, partCount, p =>
            {
                var wStart = minWord + (int)((long)p * wordCount / partCount);
                var wEnd = minWord + (int)((long)(p + 1) * wordCount / partCount);
                var count = 0;
                for (var w = wStart; w < wEnd; w++)
                    count += BitOperations.PopCount(changedBits[w]);
                partCounts[p] = count;
            });
        }
        else
        {
            Parallel.For(0, partCount, p =>
            {
                var wStart = minWord + (int)((long)p * wordCount / partCount);
                var wEnd = minWord + (int)((long)(p + 1) * wordCount / partCount);
                var count = 0;
                for (var w = wStart; w < wEnd; w++)
                {
                    var mask = changedBits[w];
                    if (mask == 0u) continue;
                    var baseSlot = w << 5;
                    var presentMask = 0u;
                    while (mask != 0u)
                    {
                        var tz = BitOperations.TrailingZeroCount(mask);
                        mask &= mask - 1u;
                        var s = baseSlot + tz;
                        if ((uint)s < (uint)entries.Length && entries[s].Present)
                            presentMask |= 1u << tz;
                    }
                    changedBits[w] = presentMask;
                    count += BitOperations.PopCount(presentMask);
                }
                partCounts[p] = count;
            });
        }

        var totalMoved = 0;
        for (var p = 0; p < partCount; p++)
        {
            var c = partCounts[p];
            partCounts[p] = totalMoved;
            totalMoved += c;
        }
        if (totalMoved == 0) return 0;

        var radixA = _radixA;
        Parallel.For(0, partCount, p =>
        {
            var dst = partCounts[p];
            var wStart = minWord + (int)((long)p * wordCount / partCount);
            var wEnd = minWord + (int)((long)(p + 1) * wordCount / partCount);
            for (var w = wStart; w < wEnd; w++)
            {
                var mask = changedBits[w];
                if (mask == 0u) continue;
                changedBits[w] = 0u;
                var baseSlot = w << 5;
                while (mask != 0u)
                {
                    var tz = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1u;
                    var s = baseSlot + tz;
                    var e = entries[s];
                    radixA[dst++] = new KeySlot(e.Key, s, e.Bucket);
                }
            }
        });
        return totalMoved;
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

    private KeySlot[] SortMoved(int count, bool allowParallel)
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
        var parallel = allowParallel && count >= ParallelThreshold;

        var diff = 0UL;
        var partCount = 1;
        if (parallel)
        {
            partCount = Math.Min(Math.Min(Environment.ProcessorCount, 32), Math.Max(1, count / 1024));
            if (_partDiffs.Length < partCount) _partDiffs = new ulong[partCount];
            var partDiffs = _partDiffs;
            Parallel.For(0, partCount, p =>
            {
                var start = (int)((long)p * count / partCount);
                var end = (int)((long)(p + 1) * count / partCount);
                var d = 0UL;
                for (var i = start; i < end; i++)
                    d |= src[i].Key ^ firstKey;
                partDiffs[p] = d;
            });
            for (var p = 0; p < partCount; p++)
                diff |= partDiffs[p];
        }
        else
        {
            for (var i = 1; i < count; i++)
                diff |= src[i].Key ^ firstKey;
        }
        if (diff == 0UL) return src;

        if (!parallel || partCount <= 1)
        {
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

        var neededHist = partCount * 256;
        if (_histograms.Length < neededHist)
            _histograms = new int[neededHist];
        var histograms = _histograms;

        for (var shift = 0; shift < 64; shift += 8)
        {
            if (((diff >> shift) & 0xFFUL) == 0UL) continue;
            var curSrc = src;
            var curDst = dst;
            var curShift = shift;

            Parallel.For(0, partCount, p =>
            {
                var start = (int)((long)p * count / partCount);
                var end = (int)((long)(p + 1) * count / partCount);
                var hist = histograms.AsSpan(p * 256, 256);
                hist.Clear();
                for (var i = start; i < end; i++)
                    hist[(int)((curSrc[i].Key >> curShift) & 0xFFUL)]++;
            });

            // Prefix sum by bucket then partition preserves strict input order across partitions (100% stable).
            var sum = 0;
            for (var b = 0; b < 256; b++)
            {
                for (var p = 0; p < partCount; p++)
                {
                    ref var cell = ref histograms[p * 256 + b];
                    var c = cell;
                    cell = sum;
                    sum += c;
                }
            }

            Parallel.For(0, partCount, p =>
            {
                var start = (int)((long)p * count / partCount);
                var end = (int)((long)(p + 1) * count / partCount);
                Span<int> offsets = stackalloc int[256];
                histograms.AsSpan(p * 256, 256).CopyTo(offsets);
                for (var i = start; i < end; i++)
                {
                    var item = curSrc[i];
                    curDst[offsets[(int)((item.Key >> curShift) & 0xFFUL)]++] = item;
                }
            });

            (src, dst) = (dst, src);
        }
        return src;
    }
}
