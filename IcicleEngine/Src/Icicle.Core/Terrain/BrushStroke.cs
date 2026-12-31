using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>What the grids of the ground share, heights and plants alike: squares of 32 by 32 points around a middle, a round brush, and their place in a file.</summary>
internal static class BrushStroke
{
    /// <summary>
    /// The blocks after a round brush went over them, with new ones where it changed something; null when it changed nothing. <paramref name="change"/>
    /// takes a point, what it holds, and how much the brush does there: 1 in the middle, softly down to 0 at the radius.
    /// </summary>
    public static T[]?[]? Paint<T>(T[]?[] blocks, int size, Vector2 center, float radius, Func<int, int, float, float, float> change, Func<float, T> keep)
        where T : unmanaged, INumberBase<T>
    {
        var (half, across) = (size / 2, size / GridBlock.Side);
        T[]?[]? painted = null;
        for (var z = Math.Max(-half, (int)MathF.Ceiling(center.Y - radius)); z < half && z <= center.Y + radius; z++)
        for (var x = Math.Max(-half, (int)MathF.Ceiling(center.X - radius)); x < half && x <= center.X + radius; x++)
        {
            var distance = Vector2.Distance(center, new(x, z));
            if (distance >= radius) continue;
            var t = 1f - distance / radius;
            var block = (z + half) / GridBlock.Side * across + (x + half) / GridBlock.Side;
            var at = (z + half) % GridBlock.Side * GridBlock.Side + (x + half) % GridBlock.Side;
            var now = blocks[block]?[at] ?? T.Zero;
            var next = keep(change(x, z, float.CreateChecked(now), t * t * (3f - 2f * t)));
            if (next == now) continue;
            painted ??= (T[]?[])blocks.Clone();
            if (ReferenceEquals(painted[block], blocks[block])) painted[block] = (T[]?)blocks[block]?.Clone() ?? new T[GridBlock.Length];
            painted[block]![at] = next;
        }
        return painted;
    }

    /// <summary>Copies the blocks that both grids have, middle on middle.</summary>
    public static void CopyMiddle<T>(T[]?[] from, int fromAcross, T[]?[] to, int toAcross)
    {
        var (across, away) = (Math.Min(fromAcross, toAcross), (fromAcross - toAcross) / 2);
        for (var z = 0; z < across; z++)
        for (var x = 0; x < across; x++)
        {
            var (skipFrom, skipTo) = (Math.Max(away, 0), Math.Max(-away, 0));
            to[(z + skipTo) * toAcross + x + skipTo] = from[(z + skipFrom) * fromAcross + x + skipFrom];
        }
    }

    /// <summary>Whether two grids of <paramref name="size"/> meters hold the same from <paramref name="x"/>, <paramref name="z"/> on; what lies past the edge is left out.</summary>
    public static bool SameIn<T>(T[]?[] one, T[]?[] other, int size, int x, int z, int width, int depth) where T : unmanaged, INumberBase<T>
    {
        const int Side = GridBlock.Side;
        var (across, half) = (size / Side, size / 2);
        var (left, right) = (Math.Max(x + half, 0), Math.Min(x + half + width, size));
        var (near, far) = (Math.Max(z + half, 0), Math.Min(z + half + depth, size));
        for (var row = near / Side; row * Side < far; row++)
        for (var column = left / Side; column * Side < right; column++)
        {
            var (mine, its) = (one[row * across + column], other[row * across + column]);
            if (ReferenceEquals(mine, its)) continue;
            var (from, to) = (Math.Max(left - column * Side, 0), Math.Min(right - column * Side, Side));
            for (var line = Math.Max(near - row * Side, 0); line < Math.Min(far - row * Side, Side); line++)
            {
                var at = line * Side + from;
                if (!Line(mine, at, to - from).SequenceEqual(Line(its, at, to - from))) return false;
            }
        }
        return true;

        static ReadOnlySpan<T> Line(T[]? block, int at, int length) => block is null ? Zeros<T>.Line.AsSpan(0, length) : block.AsSpan(at, length);
    }

    private static class Zeros<T>
    {
        public static readonly T[] Line = new T[GridBlock.Side];
    }

    /// <summary>Hands each block of a file to <paramref name="read"/> with its place in a grid of <paramref name="across"/> blocks, and says which one is wrong.</summary>
    public static void ReadBlocks(JsonNode? blocks, int across, Action<int, JsonObject> read)
    {
        if (blocks is null) return;
        if (blocks is not JsonObject table) throw new FormatException("The blocks are no table.");
        foreach (var (key, block) in table)
        {
            var comma = key.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || !int.TryParse(key.AsSpan(0, comma), CultureInfo.InvariantCulture, out var x) || !int.TryParse(key.AsSpan(comma + 1), CultureInfo.InvariantCulture, out var z) ||
                (uint)(x += across / 2) >= across || (uint)(z += across / 2) >= across)
            {
                throw new FormatException($"Block \"{key}\" is not on this ground.");
            }
            try
            {
                read(z * across + x, block as JsonObject ?? throw new FormatException("it is no table"));
            }
            catch (FormatException ex)
            {
                throw new FormatException($"Block \"{key}\" cannot be read: {ex.Message}", ex);
            }
        }
    }
}
