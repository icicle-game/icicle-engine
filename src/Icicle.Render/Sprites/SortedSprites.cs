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
    private int[] _slots = [];
    private SpriteSegment[] _segments = [];

    /// <summary>Slot indices in draw order: by <see cref="SortKeyValue"/>, then by slot.</summary>
    public IReadOnlyList<int> Slots => _slots;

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

        int CompareSlots(int a, int b)
        {
            var x = _entries[a];
            var y = _entries[b];
            var cmp = x.Hi.CompareTo(y.Hi);
            if (cmp != 0) return cmp;
            cmp = x.Lo.CompareTo(y.Lo);
            return cmp != 0 ? cmp : a.CompareTo(b);
        }

        var kept = new List<int>(_slots.Length);
        foreach (var s in _slots)
        {
            if (!_changed.Contains(s)) kept.Add(s);
        }

        var moved = new List<int>(_changed.Count);
        foreach (var s in _changed)
        {
            if (s >= 0 && s < _entries.Count && _entries[s].Present) moved.Add(s);
        }
        moved.Sort(CompareSlots);

        var merged = new int[kept.Count + moved.Count];
        int i = 0, j = 0, k = 0;
        while (i < kept.Count || j < moved.Count)
        {
            if (j >= moved.Count || (i < kept.Count && CompareSlots(kept[i], moved[j]) < 0))
                merged[k++] = kept[i++];
            else
                merged[k++] = moved[j++];
        }

        _changed.Clear();
        _slots = merged;

        if (merged.Length == 0)
        {
            _segments = [];
            return true;
        }

        var segments = new List<SpriteSegment>();
        var first = 0;
        var firstBucket = _entries[merged[0]].Bucket;
        for (var idx = 1; idx <= merged.Length; idx++)
        {
            if (idx < merged.Length && _entries[merged[idx]].Bucket == firstBucket) continue;
            segments.Add(new SpriteSegment(first, idx - first, firstBucket));
            if (idx < merged.Length)
            {
                first = idx;
                firstBucket = _entries[merged[idx]].Bucket;
            }
        }
        _segments = [.. segments];
        return true;
    }
}
