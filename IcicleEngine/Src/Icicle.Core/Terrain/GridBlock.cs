namespace Icicle.Core;

/// <summary>
/// A square of 32 by 32 whole numbers as text, short where neighbours differ evenly: each number is stored as how far it is from what the
/// three before it foretell. Large grids keep one text for each square, so that people who work in different places change different lines.
/// </summary>
internal static class GridBlock
{
    public const int Side = 32;
    public const int Length = Side * Side;

    /// <summary>The key of a square in a file.</summary>
    public static string Key(int x, int z) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{x},{z}");

    public static string Encode(ReadOnlySpan<int> values)
    {
        var bytes = new byte[5 * Length];
        var (at, zeros) = (0, 0);
        void Write(uint number)
        {
            for (; number > 127u; number >>= 7) bytes[at++] = (byte)(number | 128u);
            bytes[at++] = (byte)number;
        }
        void EndRun()
        {
            if (zeros == 0) return;
            Write(0u);
            Write((uint)zeros - 1u);
            zeros = 0;
        }
        for (var i = 0; i < Length; i++)
        {
            var off = values[i] - Foretold(values, i);
            if (off == 0)
            {
                zeros++;
                continue;
            }
            EndRun();
            // Small numbers of either sign become small ones without.
            Write((uint)((off << 1) ^ (off >> 31)));
        }
        EndRun();
        return Convert.ToBase64String(bytes, 0, at);
    }

    public static int[] Decode(string text)
    {
        var bytes = Convert.FromBase64String(text);
        var values = new int[Length];
        var (at, i) = (0, 0);
        uint Read()
        {
            var number = 0u;
            for (var shift = 0; shift < 35; shift += 7)
            {
                if (at == bytes.Length) break;
                var part = bytes[at++];
                number |= (part & 127u) << shift;
                if (part < 128) return number;
            }
            throw new FormatException("a number in it does not end");
        }
        while (at < bytes.Length)
        {
            var number = Read();
            var count = number == 0u ? Read() + 1L : 1L;
            if (i + count > Length) throw new FormatException($"it holds more than {Length} numbers");
            var off = (int)(number >> 1) ^ -(int)(number & 1u);
            for (; count > 0; count--, i++) values[i] = unchecked(Foretold(values, i) + off);
        }
        return i == Length ? values : throw new FormatException($"it holds {i} numbers instead of {Length}");
    }

    private static int Foretold(ReadOnlySpan<int> values, int i)
    {
        var left = i % Side > 0 ? values[i - 1] : 0;
        var above = i >= Side ? values[i - Side] : 0;
        return i % Side == 0 ? above : i < Side ? left : left + above - values[i - Side - 1];
    }
}
