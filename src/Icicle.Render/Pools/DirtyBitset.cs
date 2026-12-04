namespace Icicle.Render.Pools;

/// <summary>Compact bitset tracking dirty slot indices and flushing them as contiguous runs.</summary>
public sealed class DirtyBitset
{
    private uint[] _bits = [];

    public int MinWord { get; private set; } = int.MaxValue;
    public int MaxWord { get; private set; } = -1;
    public bool HasDirty => MaxWord >= MinWord;

    public void MarkDirty(int slot)
    {
        var word = slot >>> 5;
        if (word >= _bits.Length)
        {
            var next = new uint[Math.Max((word + 1) * 2, 16)];
            _bits.CopyTo(next, 0);
            _bits = next;
        }
        _bits[word] |= 1u << (slot & 31);
        if (word < MinWord) MinWord = word;
        if (word > MaxWord) MaxWord = word;
    }

    public void Clear()
    {
        if (MaxWord >= MinWord)
        {
            Array.Clear(_bits, MinWord, MaxWord - MinWord + 1);
            MinWord = int.MaxValue;
            MaxWord = -1;
        }
    }

    /// <summary>Invokes <paramref name="visit"/> for each contiguous dirty run <c>[start, end)</c> clamped to <paramref name="maxSlot"/>, clearing bits as it goes.</summary>
    public void DrainRuns(int maxSlot, Action<int, int> visit)
    {
        if (MaxWord < MinWord) return;
        var minW = MinWord;
        var maxW = MaxWord;
        var runStart = -1;
        for (var w = minW; w <= maxW; w++)
        {
            var mask = _bits[w];
            if (mask == 0)
            {
                if (runStart >= 0)
                {
                    var runEnd = Math.Min(w << 5, maxSlot);
                    if (runEnd > runStart) visit(runStart, runEnd);
                    runStart = -1;
                }
                continue;
            }
            _bits[w] = 0;
            if (mask == 0xffffffffu)
            {
                if (runStart < 0) runStart = w << 5;
                continue;
            }
            var baseSlot = w << 5;
            for (var b = 0; b < 32; b++)
            {
                if ((mask & 1u) != 0)
                {
                    if (runStart < 0) runStart = baseSlot + b;
                }
                else if (runStart >= 0)
                {
                    var runEnd = Math.Min(baseSlot + b, maxSlot);
                    if (runEnd > runStart) visit(runStart, runEnd);
                    runStart = -1;
                }
                mask >>>= 1;
            }
        }
        if (runStart >= 0)
        {
            var runEnd = Math.Min((maxW + 1) << 5, maxSlot);
            if (runEnd > runStart) visit(runStart, runEnd);
        }
        MinWord = int.MaxValue;
        MaxWord = -1;
    }
}
