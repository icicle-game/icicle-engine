using System.Numerics;
using System.Text.Json.Nodes;
using static Icicle.Core.AuthoredAsset;

namespace Icicle.Core;

/// <summary>
/// The heights of a square of ground, one for every meter, with the origin in the middle. It never changes: a brush gives a new one, which
/// shares with the old what it left alone.
/// </summary>
public sealed class TerrainField
{
    /// <summary>The ground is kept in squares of this many meters.</summary>
    public const int BlockSize = GridBlock.Side;
    /// <summary>The size of a ground is a multiple of this, and no less.</summary>
    public const int SizeStep = 64;
    public const int MaxSize = 2048;
    /// <summary>How far up and down the ground may go, in meters.</summary>
    public const float MaxHeight = 4096f;
    public const float MaxBrushRadius = 256f;
    private const string Format = "icicle.terrain@2";
    // A file keeps heights in steps that a float holds exactly.
    private const float StepsPerMeter = 256f;

    public static AssetKindDefinition Kind { get; } = Define<TerrainField>(
        "icicle.terrain", AssetSuffixes.Terrain, new("Terrain", "mesh", "mesh"), Parse, static t => t.ToJson(), patch: static (t, json) => t.Patched(json),
        describe: static t => new JsonObject { ["size"] = t.Size });

    /// <summary>How many meters the ground is long and wide.</summary>
    public int Size { get; }

    // Row by row along Z; one that is flat at 0 is null.
    private readonly float[]?[] _blocks;
    private int Half => Size / 2;
    private int Across => Size / BlockSize;

    /// <summary>Flat ground at height 0, <paramref name="size"/> meters long and wide: a multiple of 64, up to 2048.</summary>
    public TerrainField(int size) : this(size, null)
    {
    }

    private TerrainField(int size, float[]?[]? blocks)
    {
        if (!IsSize(size)) throw new ArgumentOutOfRangeException(nameof(size));
        (Size, _blocks) = (size, blocks ?? new float[]?[size / BlockSize * (size / BlockSize)]);
    }

    /// <summary>Why ground whose Entity has this world matrix, 3 rows of 4, is left out of the World; null where it is not.</summary>
    public static string? Refusal(float[] m)
    {
        const float Close = 1e-4f;
        var turned = MathF.Abs(m[1]) + MathF.Abs(m[2]) + MathF.Abs(m[4]) + MathF.Abs(m[6]) + MathF.Abs(m[8]) + MathF.Abs(m[9]);
        if (turned > Close) return "it is turned, and ground can only be moved";
        return MathF.Abs(m[0] - 1f) + MathF.Abs(m[5] - 1f) + MathF.Abs(m[10] - 1f) > Close ? "it is scaled, and ground can only be moved" : null;
    }

    internal static bool IsSize(int size) => size is >= SizeStep and <= MaxSize && size % SizeStep == 0;

    /// <summary>The height at a whole meter from the middle; past the edge it is that of the nearest place on it.</summary>
    public float this[int x, int z]
    {
        get
        {
            (x, z) = (Math.Clamp(x + Half, 0, Size - 1), Math.Clamp(z + Half, 0, Size - 1));
            return _blocks[z / BlockSize * Across + x / BlockSize]?[z % BlockSize * BlockSize + x % BlockSize] ?? 0f;
        }
    }

    /// <summary>All heights row by row along X, with <see cref="Size"/> + 1 to a row.</summary>
    public float[] ToHeights()
    {
        var side = Size + 1;
        var heights = new float[side * side];
        for (var z = 0; z < side; z++)
        {
            var row = Math.Min(z, Size - 1);
            for (var x = 0; x < Across; x++)
                _blocks[row / BlockSize * Across + x]?.AsSpan(row % BlockSize * BlockSize, BlockSize).CopyTo(heights.AsSpan(z * side + x * BlockSize));
            heights[z * side + Size] = heights[z * side + Size - 1];
        }
        return heights;
    }

    /// <summary>The height between the points, on the triangles that are drawn and collided with.</summary>
    public float HeightAt(float x, float z)
    {
        (x, z) = (Math.Clamp(x, -Half, Half), Math.Clamp(z, -Half, Half));
        var (left, near) = ((int)MathF.Floor(x), (int)MathF.Floor(z));
        var (u, v) = (x - left, z - near);
        var (from, to) = (this[left, near], this[left + 1, near + 1]);
        var side = v >= u ? this[left, near + 1] : this[left + 1, near];
        return v >= u ? from + v * (side - from) + u * (to - side) : from + u * (side - from) + v * (to - side);
    }

    /// <summary>How far along <paramref name="direction"/>, a unit vector, the ground is met from above; null where it is not.</summary>
    public float? Raycast(Vector3 origin, Vector3 direction)
    {
        var (near, far) = (0f, float.PositiveInfinity);
        foreach (var (at, along) in new[] { (origin.X, direction.X), (origin.Z, direction.Z) })
        {
            if (along == 0f && MathF.Abs(at) > Half) return null;
            if (along == 0f) continue;
            var (a, b) = ((-Half - at) / along, (Half - at) / along);
            (near, far) = (MathF.Max(near, MathF.Min(a, b)), MathF.Min(far, MathF.Max(a, b)));
        }
        if (!(near < far)) return null;
        float Above(float t) => origin.Y + t * direction.Y - HeightAt(origin.X + t * direction.X, origin.Z + t * direction.Z);
        // Straight up or down stays over one point.
        if (float.IsPositiveInfinity(far)) return Above(0f) is >= 0f and var height && direction.Y < 0f ? height : null;

        // Between the edges of the triangles, which lie along X, along Z and across, the ground is as straight as the ray.
        Span<float> start = [origin.X, origin.Z, origin.X - origin.Z];
        Span<float> speed = [direction.X, direction.Z, direction.X - direction.Z];
        Span<float> next = stackalloc float[3];
        for (var i = 0; i < 3; i++)
        {
            var at = start[i] + near * speed[i];
            next[i] = speed[i] == 0f ? float.PositiveInfinity : ((speed[i] > 0f ? MathF.Floor(at) + 1f : MathF.Ceiling(at) - 1f) - start[i]) / speed[i];
        }
        var (last, over) = (near, Above(near));
        while (last < far)
        {
            var t = MathF.Min(far, MathF.Min(next[0], MathF.Min(next[1], next[2])));
            for (var i = 0; i < 3; i++)
            {
                if (next[i] <= t) next[i] += 1f / MathF.Abs(speed[i]);
            }
            var now = Above(t);
            if (over >= 0f && now < 0f) return last + (t - last) * over / (over - now);
            (last, over) = (t, now);
        }
        return null;
    }

    /// <summary>With a smooth hill, <paramref name="amount"/> meters high in the middle and level at <paramref name="radius"/>, or with a hollow for a negative amount.</summary>
    public TerrainField Raise(Vector2 center, float radius, float amount) =>
        amount == 0f ? this : Brush(center, radius, amount, (_, _, height, share) => height + amount * share);

    /// <summary>With less difference between neighbours. A <paramref name="strength"/> of 1 takes the mean of what is around in the middle of the brush.</summary>
    public TerrainField Smooth(Vector2 center, float radius, float strength) => Brush(center, radius, strength, (x, z, height, share) =>
    {
        var sum = 0f;
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++) sum += this[x + dx, z + dz];
        return height + (sum / 9f - height) * share * strength;
    });

    /// <summary>Nearer to <paramref name="height"/>. A <paramref name="strength"/> of 1 reaches it in the middle of the brush.</summary>
    public TerrainField Level(Vector2 center, float radius, float height, float strength) =>
        Brush(center, radius, strength, (_, _, now, share) => now + (height - now) * share * strength);

    internal static void CheckBrush(Vector2 center, float radius, float strength)
    {
        if (!(radius is > 0f and <= MaxBrushRadius)) throw new ArgumentOutOfRangeException(nameof(radius));
        if (!float.IsFinite(center.X + center.Y)) throw new ArgumentOutOfRangeException(nameof(center));
        if (!float.IsFinite(strength)) throw new ArgumentOutOfRangeException(nameof(strength));
    }

    private TerrainField Brush(Vector2 center, float radius, float strength, Func<int, int, float, float, float> change)
    {
        CheckBrush(center, radius, strength);
        var blocks = BrushStroke.Paint(_blocks, Size, center, radius, change, static value => Math.Clamp(value, -MaxHeight, MaxHeight));
        return blocks is null ? this : new(Size, blocks);
    }

    /// <summary>With another size: what lies outside is gone, and what is new is flat.</summary>
    public TerrainField WithSize(int size)
    {
        if (size == Size) return this;
        var other = new TerrainField(size);
        BrushStroke.CopyMiddle(_blocks, Across, other._blocks, other.Across);
        return other;
    }

    /// <summary>Whether both have the same heights from <paramref name="x"/>, <paramref name="z"/> on, over that many meters; what lies past the edge is left out.</summary>
    public bool SameIn(TerrainField other, int x, int z, int width, int depth)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.Size == Size && BrushStroke.SameIn(_blocks, other._blocks, Size, x, z, width, depth);
    }

    private static readonly float[] Flat = new float[GridBlock.Length];

    public JsonObject ToJson() => new() { ["format"] = Format, ["size"] = Size, ["blocks"] = Blocks(static (_, _) => true) };

    /// <summary>What <see cref="Patched"/> needs to make this from <paramref name="before"/>, which has the same size.</summary>
    public JsonObject ChangesFrom(TerrainField before)
    {
        ArgumentNullException.ThrowIfNull(before);
        return new() { ["blocks"] = Blocks((x, z) => !SameIn(before, x * BlockSize, z * BlockSize, BlockSize, BlockSize)) };
    }

    private JsonObject Blocks(Func<int, int, bool> wanted)
    {
        var blocks = new JsonObject();
        Span<int> steps = stackalloc int[GridBlock.Length];
        for (var i = 0; i < _blocks.Length; i++)
        {
            var (x, z) = (i % Across - Across / 2, i / Across - Across / 2);
            if (!wanted(x, z)) continue;
            var block = _blocks[i] ?? Flat;
            for (var k = 0; k < steps.Length; k++) steps[k] = (int)MathF.Round(block[k] * StepsPerMeter);
            var heights = steps.ContainsAnyExcept(steps[0]) ? (JsonNode)GridBlock.Encode(steps) : (double)(steps[0] / StepsPerMeter);
            blocks[GridBlock.Key(x, z)] = new JsonObject { ["heights"] = heights };
        }
        return blocks;
    }

    public static TerrainField Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != Format) throw new FormatException($"The format is \"{doc["format"]}\" and not \"{Format}\".");
        return new TerrainField(ParseSize(doc)).Patched(doc);
    }

    internal static int ParseSize(JsonObject doc) => Int(doc["size"]) is var size && IsSize(size) ? size : throw new FormatException($"The size is {size} and not a multiple of {SizeStep} up to {MaxSize}.");

    /// <summary>With the blocks of <paramref name="patch"/> in place of its own.</summary>
    public TerrainField Patched(JsonObject patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var blocks = (float[]?[])_blocks.Clone();
        BrushStroke.ReadBlocks(patch["blocks"], Across, (i, block) =>
        {
            var heights = new float[GridBlock.Length];
            if (block["heights"] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                var steps = GridBlock.Decode(text);
                for (var k = 0; k < heights.Length; k++) heights[k] = steps[k] / StepsPerMeter;
            }
            else
            {
                Array.Fill(heights, Float(block["heights"]));
            }
            foreach (var height in heights)
            {
                if (!(MathF.Abs(height) <= MaxHeight)) throw new FormatException($"a height of {height} m is past {MaxHeight} m");
            }
            blocks[i] = heights.AsSpan().ContainsAnyExcept(0f) ? heights : null;
        });
        return new(Size, blocks);
    }
}
