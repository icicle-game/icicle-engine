using System.Numerics;
using System.Text.Json.Nodes;
using static Icicle.Core.AuthoredAsset;

namespace Icicle.Core;

/// <summary>
/// Which plants grow on a <see cref="TerrainField"/> and how close, one number for each kind and meter. It never changes: a brush gives a new
/// one, which shares with the old what it left alone.
/// </summary>
public sealed class PlantField
{
    private const string Format = "icicle.plants@1";
    // Finer than the 255 steps of a file, or the small steps of a brush that is held would round to none.
    private const int FileStep = 256;
    private const int Full = 255 * FileStep;

    // Each kind is a table of its own.
    private static readonly TomlEmitSchema Layout = new(new JsonObject
    {
        ["properties"] = new JsonObject
        {
            ["format"] = new JsonObject(),
            ["size"] = new JsonObject(),
            ["kinds"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() } },
        },
    });

    public static AssetKindDefinition Kind { get; } = Define<PlantField>(
        "icicle.plants", AssetSuffixes.Plants, new("Plants", "mesh", "mesh"), Parse, static p => p.ToJson(),
        dependencies: static p => p.Kinds.SelectMany(static kind => new[] { kind.Mesh, kind.Material }).Where(static reference => reference.Length > 0),
        layout: Layout,
        patch: static (p, json) => p.Patched(json),
        describe: static p => new JsonObject { ["size"] = p.Size, ["kinds"] = new JsonArray([.. p.Kinds.Select(static kind => (JsonNode)kind.Name)]) });

    /// <summary>How many meters it is long and wide, around the middle of the ground.</summary>
    public int Size { get; }
    public IReadOnlyList<PlantKind> Kinds { get; }

    // For each kind row by row along Z; a block where nothing grows is null.
    private readonly ushort[]?[][] _paint;
    private int Across => Size / GridBlock.Side;

    /// <summary>Ground where nothing grows yet, <paramref name="size"/> meters long and wide like that of a <see cref="TerrainField"/>.</summary>
    public PlantField(int size, IReadOnlyList<PlantKind> kinds) : this(size, kinds, [])
    {
    }

    private PlantField(int size, IReadOnlyList<PlantKind> kinds, ushort[]?[][] paint)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        if (!TerrainField.IsSize(size)) throw new ArgumentOutOfRangeException(nameof(size));
        if (kinds.GroupBy(static kind => kind.Name, StringComparer.Ordinal).FirstOrDefault(static same => same.Count() > 1) is { } twice)
            throw new ArgumentException($"Two kinds are named \"{twice.Key}\".", nameof(kinds));
        (Size, Kinds) = (size, [.. kinds]);
        _paint = [.. Enumerable.Range(0, kinds.Count).Select(kind => kind < paint.Length ? paint[kind] : new ushort[]?[Across * Across])];
    }

    /// <summary>From 0 to 1, how much of the kind with that number grows around a whole meter from the middle.</summary>
    public float Density(int kind, int x, int z)
    {
        (x, z) = (x + Size / 2, z + Size / 2);
        if ((uint)x >= Size || (uint)z >= Size) return 0f;
        var block = _paint[kind][z / GridBlock.Side * Across + x / GridBlock.Side];
        return block is null ? 0f : block[z % GridBlock.Side * GridBlock.Side + x % GridBlock.Side] / FileStep / 255f;
    }

    /// <summary>How many square meters the blocks have in which the kind grows at all.</summary>
    public int AreaOf(int kind) => _paint[kind].Count(static block => block is not null) * GridBlock.Length;

    /// <summary>With more plants of a kind under a round brush, up to all, or with fewer for a negative <paramref name="amount"/>. 1 is all there can be in the middle.</summary>
    public PlantField Paint(int kind, Vector2 center, float radius, float amount)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)kind, (uint)Kinds.Count, nameof(kind));
        TerrainField.CheckBrush(center, radius, amount);
        var blocks = BrushStroke.Paint(_paint[kind], Size, center, radius, (_, _, now, share) => now + amount * share * Full, static value => (ushort)Math.Clamp(MathF.Round(value), 0f, Full));
        if (blocks is null) return this;
        var paint = (ushort[]?[][])_paint.Clone();
        paint[kind] = blocks;
        return new(Size, Kinds, paint);
    }

    /// <summary>With other kinds. Each takes the paint of the kind that had the number <c>PaintOf</c>; none has -1.</summary>
    public PlantField WithKinds(IReadOnlyList<(PlantKind Kind, int PaintOf)> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        return new(Size, [.. kinds.Select(static kind => kind.Kind)], [.. kinds.Select(kind => kind.PaintOf >= 0 ? _paint[kind.PaintOf] : new ushort[]?[Across * Across])]);
    }

    /// <summary>With another size: what lies outside is gone.</summary>
    public PlantField WithSize(int size)
    {
        if (size == Size) return this;
        var other = new PlantField(size, Kinds);
        for (var kind = 0; kind < Kinds.Count; kind++) BrushStroke.CopyMiddle(_paint[kind], Across, other._paint[kind], other.Across);
        return other;
    }

    /// <summary>Whether a kind grows in both the same from <paramref name="x"/>, <paramref name="z"/> on, over that many meters. The kind has the same number in both.</summary>
    public bool SameIn(PlantField other, int kind, int x, int z, int width, int depth)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.Size == Size && BrushStroke.SameIn(_paint[kind], other._paint[kind], Size, x, z, width, depth);
    }

    public JsonObject ToJson() => new() { ["format"] = Format, ["size"] = Size, ["kinds"] = KindsJson(), ["blocks"] = Blocks(static (_, _) => true) };

    private JsonArray KindsJson() => [.. Kinds.Select(static kind => (JsonNode)kind.ToJson())];

    /// <summary>What <see cref="Patched"/> needs to make this from <paramref name="before"/>, which has the same size.</summary>
    public JsonObject ChangesFrom(PlantField before)
    {
        ArgumentNullException.ThrowIfNull(before);
        if (!Kinds.SequenceEqual(before.Kinds)) return new() { ["kinds"] = KindsJson(), ["blocks"] = Blocks(static (_, _) => true) };
        const int Side = GridBlock.Side;
        return new() { ["blocks"] = Blocks((x, z) => !Enumerable.Range(0, Kinds.Count).All(kind => SameIn(before, kind, x * Side, z * Side, Side, Side))) };
    }

    private JsonObject Blocks(Func<int, int, bool> wanted)
    {
        var blocks = new JsonObject();
        Span<int> steps = stackalloc int[GridBlock.Length];
        for (var i = 0; i < Across * Across; i++)
        {
            var (x, z) = (i % Across - Across / 2, i / Across - Across / 2);
            if (!wanted(x, z)) continue;
            var block = new JsonObject();
            for (var kind = 0; kind < Kinds.Count; kind++)
            {
                if (_paint[kind][i] is not { } paint) continue;
                for (var k = 0; k < steps.Length; k++) steps[k] = paint[k] / FileStep;
                if (steps.ContainsAnyExcept(steps[0])) block[Kinds[kind].Name] = GridBlock.Encode(steps);
                else if (steps[0] != 0) block[Kinds[kind].Name] = steps[0];
            }
            blocks[GridBlock.Key(x, z)] = block;
        }
        return blocks;
    }

    public static PlantField Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != Format) throw new FormatException($"The format is \"{doc["format"]}\" and not \"{Format}\".");
        return new PlantField(TerrainField.ParseSize(doc), []).Patched(new() { ["kinds"] = doc["kinds"]?.DeepClone() ?? new JsonArray(), ["blocks"] = doc["blocks"]?.DeepClone() });
    }

    /// <summary>With the kinds of <paramref name="patch"/>, if it has some, and its blocks in place of its own.</summary>
    public PlantField Patched(JsonObject patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var (kinds, paint) = (Kinds, _paint);
        if (patch["kinds"] is { } given)
        {
            kinds = [.. (given as JsonArray ?? throw new FormatException("kinds must be an array.")).Select(static (kind, i) => PlantKind.Parse(kind, $"kinds[{i}]"))];
            if (kinds.GroupBy(static kind => kind.Name, StringComparer.Ordinal).FirstOrDefault(static same => same.Count() > 1) is { } twice)
                throw new FormatException($"Two kinds are named \"{twice.Key}\".");
            paint = [];
        }
        var field = new PlantField(Size, kinds, [.. paint.Select(static blocks => (ushort[]?[])blocks.Clone())]);
        BrushStroke.ReadBlocks(patch["blocks"], Across, (i, block) =>
        {
            foreach (var blocks in field._paint) blocks[i] = null;
            foreach (var (name, node) in block)
            {
                var kind = field.Kinds.Index().Where(kind => kind.Item.Name == name).Select(static kind => kind.Index).DefaultIfEmpty(-1).First();
                if (kind < 0) throw new FormatException($"there is no kind \"{name}\"");
                var steps = node is JsonValue value && value.TryGetValue<string>(out var text) ? GridBlock.Decode(text) : [.. Enumerable.Repeat(Int(node), GridBlock.Length)];
                var filled = new ushort[GridBlock.Length];
                for (var k = 0; k < filled.Length; k++)
                    filled[k] = steps[k] is >= 0 and <= 255 ? (ushort)(steps[k] * FileStep) : throw new FormatException($"\"{name}\" has {steps[k]}, which is not from 0 to 255");
                if (filled.AsSpan().ContainsAnyExcept((ushort)0)) field._paint[kind][i] = filled;
            }
        });
        return field;
    }
}
