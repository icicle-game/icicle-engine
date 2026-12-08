using System.Numerics;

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

    internal uint[] EnsureCapacityAndGetBits(int slotCount)
    {
        if (slotCount <= 0) return _bits;
        var neededWords = ((slotCount - 1) >>> 5) + 1;
        if (neededWords > _bits.Length)
        {
            var next = new uint[Math.Max(neededWords * 2, 16)];
            _bits.CopyTo(next, 0);
            _bits = next;
        }
        return _bits;
    }

    internal void MergeDirtyRange(int minWord, int maxWord)
    {
        if (maxWord < minWord) return;
        if (minWord < MinWord) MinWord = minWord;
        if (maxWord > MaxWord) MaxWord = maxWord;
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

    /// <summary>Returns a zero-allocation enumerator yielding contiguous dirty runs <c>[First, End)</c> clamped to <paramref name="maxSlot"/> while clearing bits.</summary>
    public RunEnumerator DrainRuns(int maxSlot) => new(this, maxSlot);

    /// <summary>Invokes <paramref name="visit"/> for each contiguous dirty run <c>[start, end)</c> clamped to <paramref name="maxSlot"/>, clearing bits as it goes.</summary>
    public void DrainRuns(int maxSlot, Action<int, int> visit)
    {
        foreach (var (first, end) in DrainRuns(maxSlot))
            visit(first, end);
    }

    public ref struct RunEnumerator
    {
        private readonly uint[] _bits;
        private readonly int _maxSlot;
        private readonly int _maxWord;
        private int _word;
        private uint _mask;

        internal RunEnumerator(DirtyBitset owner, int maxSlot)
        {
            _bits = owner._bits;
            _maxSlot = maxSlot;
            if (owner.MaxWord < owner.MinWord)
            {
                _word = 0;
                _maxWord = -1;
            }
            else
            {
                _word = owner.MinWord;
                _maxWord = owner.MaxWord;
                owner.MinWord = int.MaxValue;
                owner.MaxWord = -1;
            }
            _mask = 0;
            Current = default;
        }

        public (int First, int End) Current { get; private set; }

        public RunEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            while (_mask == 0)
            {
                if (_word > _maxWord)
                    return false;
                var w = _bits[_word];
                _bits[_word] = 0;
                if (w != 0)
                {
                    _mask = w;
                    break;
                }
                _word++;
            }

            var tz = BitOperations.TrailingZeroCount(_mask);
            var runStart = (_word << 5) + tz;
            var ones = BitOperations.TrailingZeroCount(~(_mask >>> tz));
            var endBit = tz + ones;
            int runEnd;
            if (endBit < 32)
            {
                runEnd = (_word << 5) + endBit;
                _mask &= uint.MaxValue << endBit;
                if (_mask == 0)
                    _word++;
            }
            else
            {
                _mask = 0;
                _word++;
                runEnd = _word << 5;
                while (_word <= _maxWord)
                {
                    var next = _bits[_word];
                    _bits[_word] = 0;
                    if (next == uint.MaxValue)
                    {
                        _word++;
                        runEnd = _word << 5;
                        continue;
                    }
                    var leadOnes = BitOperations.TrailingZeroCount(~next);
                    runEnd = (_word << 5) + leadOnes;
                    _mask = leadOnes == 0 ? next : next & (uint.MaxValue << leadOnes);
                    if (_mask == 0)
                        _word++;
                    break;
                }
            }

            if (runStart >= _maxSlot)
            {
                ClearRemaining();
                return false;
            }
            if (runEnd > _maxSlot)
                runEnd = _maxSlot;
            Current = (runStart, runEnd);
            return true;
        }

        public void Dispose() => ClearRemaining();

        private void ClearRemaining()
        {
            _mask = 0;
            if (_word <= _maxWord)
            {
                Array.Clear(_bits, _word, _maxWord - _word + 1);
                _word = _maxWord + 1;
            }
        }
    }
}
