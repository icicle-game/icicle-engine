using System.Runtime.InteropServices;

namespace Icicle.Render.Sprites;

/// <summary>A run of <see cref="Count"/> sorted slots from index <see cref="First"/> sharing one Draw Bucket.</summary>
public readonly record struct SpriteSegment(int First, int Count, int Bucket);

/// <summary>
/// The Sprite Pool slots in draw order and their segment table. Changes are buffered until
/// <see cref="Update"/>, which incrementally merges only changed slots in <c>O(n + k log k)</c>.
/// </summary>
public sealed class SortedSprites
{
    private readonly record struct Entry(uint Hi, uint Lo, int Bucket, bool Present);

    private readonly List<Entry> _entries = [];
    private readonly HashSet<int> _changed = [];
    private readonly List<int> _kept = [];
    private readonly List<int> _moved = [];
    private readonly List<int> _slots = [];
    private readonly List<SpriteSegment> _segments = [];
    private readonly Comparison<int> _compareSlots;

    public SortedSprites()
    {
        _compareSlots = CompareSlots;
    }

    /// <summary>Slot indices in draw order: by <see cref="SortKeyValue"/>, then by slot.</summary>
    public IReadOnlyList<int> Slots => _slots;

    /// <summary>Zero-copy view of <see cref="Slots"/> reinterpreted as unsigned 32-bit GPU words.</summary>
    public ReadOnlySpan<uint> SlotWords => MemoryMarshal.Cast<int, uint>(CollectionsMarshal.AsSpan(_slots));

    /// <summary>Contiguous runs of <see cref="Slots"/> sharing a Draw Bucket.</summary>
    public IReadOnlyList<SpriteSegment> Segments => _segments;

    public void Set(int slot, SortKeyValue key, int bucket)
    {
        while (_entries.Count <= slot) _entries.Add(default);
        var old = _entries[slot];
        if (old.Present && old.Hi == key.Hi && old.Lo == key.Lo && old.Bucket == bucket) return;
        _entries[slot] = new Entry(key.Hi, key.Lo, bucket, Present: true);
        _changed.Add(slot);
    }

    public void Delete(int slot)
    {
        if (slot < 0 || slot >= _entries.Count || !_entries[slot].Present) return;
        _entries[slot] = default;
        _changed.Add(slot);
    }

    /// <summary>Applies changes since the last call; returns whether <see cref="Slots"/> or <see cref="Segments"/> changed.</summary>
    public bool Update()
    {
        if (_changed.Count == 0) return false;

        _kept.Clear();
        if (_kept.Capacity < _slots.Count) _kept.Capacity = _slots.Count;
        for (var idx = 0; idx < _slots.Count; idx++)
        {
            var s = _slots[idx];
            if (!_changed.Contains(s)) _kept.Add(s);
        }

        _moved.Clear();
        if (_moved.Capacity < _changed.Count) _moved.Capacity = _changed.Count;
        foreach (var s in _changed)
        {
            if (s >= 0 && s < _entries.Count && _entries[s].Present) _moved.Add(s);
        }
        _moved.Sort(_compareSlots);

        _slots.Clear();
        var total = _kept.Count + _moved.Count;
        if (_slots.Capacity < total) _slots.Capacity = total;
        int i = 0, j = 0;
        while (i < _kept.Count || j < _moved.Count)
        {
            if (j >= _moved.Count || (i < _kept.Count && CompareSlots(_kept[i], _moved[j]) < 0))
                _slots.Add(_kept[i++]);
            else
                _slots.Add(_moved[j++]);
        }

        _changed.Clear();
        _segments.Clear();
        if (_slots.Count == 0)
            return true;

        var first = 0;
        var firstBucket = _entries[_slots[0]].Bucket;
        for (var idx = 1; idx <= _slots.Count; idx++)
        {
            if (idx < _slots.Count && _entries[_slots[idx]].Bucket == firstBucket) continue;
            _segments.Add(new SpriteSegment(first, idx - first, firstBucket));
            if (idx < _slots.Count)
            {
                first = idx;
                firstBucket = _entries[_slots[idx]].Bucket;
            }
        }
        return true;
    }

    private int CompareSlots(int a, int b)
    {
        var x = _entries[a];
        var y = _entries[b];
        var cmp = x.Hi.CompareTo(y.Hi);
        if (cmp != 0) return cmp;
        cmp = x.Lo.CompareTo(y.Lo);
        return cmp != 0 ? cmp : a.CompareTo(b);
    }
}
