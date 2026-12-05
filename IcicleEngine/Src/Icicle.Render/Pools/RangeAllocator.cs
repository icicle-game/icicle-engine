namespace Icicle.Render.Pools;

/// <summary>
/// Tracks allocated ranges of a monotonically growing linear space.
/// First-fit in address order when <c>merge</c> is true, or free order when false.
/// </summary>
public sealed class RangeAllocator
{
    private readonly struct Range(int at, int count)
    {
        public readonly int At = at;
        public readonly int Count = count;
    }

    private readonly bool _merge;
    private readonly List<Range> _free = [];
    private int _end;
    private int _used;

    /// <summary>Creates an allocator; <paramref name="merge"/> coalesces adjacent freed runs by default.</summary>
    public RangeAllocator(bool merge = true)
    {
        _merge = merge;
    }

    /// <summary>One past the last unit ever allocated or extended.</summary>
    public int End => _end;

    /// <summary>Total currently allocated units.</summary>
    public int Used => _used;

    /// <summary>The longest contiguous free run assuming total length <paramref name="capacity"/>.</summary>
    public int LargestFree(int? capacity = null)
    {
        var cap = capacity ?? _end;
        var most = cap - _end + Tail();
        for (var i = 0; i < _free.Count; i++)
        {
            if (_free[i].Count > most) most = _free[i].Count;
        }
        return most;
    }

    /// <summary>Start index where <paramref name="count"/> units fit before <see cref="End"/>, or null.</summary>
    public int? Fit(int count)
    {
        if (count == 0) return _end;
        var index = FirstFit(count);
        return index >= 0 ? _free[index].At : null;
    }

    /// <summary>Minimum <see cref="End"/> required for <paramref name="count"/> units to fit.</summary>
    public int EndToFit(int count) =>
        Fit(count) is null ? _end - Tail() + count : _end;

    /// <summary>Allocates <paramref name="count"/> contiguous units and returns the first index.</summary>
    public int Allocate(int count)
    {
        _used += count;
        var index = count == 0 ? -1 : FirstFit(count);
        if (index < 0)
        {
            var at = _end;
            _end += count;
            return at;
        }

        var run = _free[index];
        if (run.Count == count)
            _free.RemoveAt(index);
        else
            _free[index] = new Range(run.At + count, run.Count - count);
        return run.At;
    }

    /// <summary>Releases <paramref name="count"/> units starting at <paramref name="at"/>.</summary>
    public void Free(int at, int count)
    {
        _used -= count;
        Insert(at, count);
    }

    /// <summary>Moves <see cref="End"/> forward to <paramref name="end"/>, adding the delta as free space.</summary>
    public void ExtendTo(int end)
    {
        var at = _end;
        _end = end;
        Insert(at, end - at);
    }

    private int Tail()
    {
        if (_free.Count == 0) return 0;
        var last = _free[^1];
        return last.At + last.Count == _end ? last.Count : 0;
    }

    private int FirstFit(int count)
    {
        for (var i = 0; i < _free.Count; i++)
        {
            if (_free[i].Count >= count) return i;
        }
        return -1;
    }

    private void Insert(int at, int count)
    {
        if (count <= 0) return;
        if (!_merge)
        {
            _free.Add(new Range(at, count));
            return;
        }

        var index = _free.Count;
        for (var i = 0; i < _free.Count; i++)
        {
            if (_free[i].At > at)
            {
                index = i;
                break;
            }
        }

        var end = at + count;
        var replaced = 0;
        if (index < _free.Count && _free[index].At == end)
        {
            end += _free[index].Count;
            replaced++;
        }
        if (index > 0 && _free[index - 1].At + _free[index - 1].Count == at)
        {
            at = _free[index - 1].At;
            index--;
            replaced++;
        }

        if (replaced == 0)
        {
            _free.Insert(index, new Range(at, end - at));
        }
        else
        {
            _free[index] = new Range(at, end - at);
            if (replaced == 2)
                _free.RemoveAt(index + 1);
        }
    }
}
