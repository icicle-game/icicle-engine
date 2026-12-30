using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using static Icicle.Core.AuthoredAsset;

namespace Icicle.Core;

public readonly record struct TerrainKey(int X, int Z);
public readonly record struct TerrainVertex(Vector3 Position, Vector3 Normal);

/// <summary>World-space height samples on an integral XZ grid shared by neighboring patches.</summary>
public sealed class TerrainField
{
    public const int Limit = 4_000_000;
    public static AssetKindDefinition Kind { get; } = Define<TerrainField>(
        "icicle.terrain", AssetSuffixes.Terrain, new("Terrain", "mesh", "mesh"), Parse, static t => t.ToJson());

    public int Seed { get; }
    private readonly ImmutableDictionary<(int, int), float> _samples;
    // Keep the identity of the previous revision without retaining its height data.
    private readonly object _revision = new();
    private readonly record struct Brush(object Basis, Vector2 Center, float Radius);
    private readonly Brush? _brush;
    public float this[int x, int z] => _samples.GetValueOrDefault((x, z));

    public TerrainField(int seed) : this(seed, ImmutableDictionary<(int, int), float>.Empty) { }
    private TerrainField(int seed, ImmutableDictionary<(int, int), float> samples, Brush? brush = null) =>
        (Seed, _samples, _brush) = (seed, samples, brush);

    /// <summary>
    /// A copy of this ground with a smooth hill, <paramref name="amount"/> meters high in the middle and level at
    /// <paramref name="radius"/>, or with a hollow for a negative amount; the radius goes up to 256 meters.
    /// </summary>
    public TerrainField Raise(Vector2 center, float radius, float amount)
    {
        if (!(radius is > 0 and <= 256 && Math.Abs(center.X) + radius <= Limit && Math.Abs(center.Y) + radius <= Limit
            && float.IsFinite(amount))) throw new ArgumentOutOfRangeException(nameof(radius));
        if (amount == 0) return this;
        var samples = _samples.ToBuilder();
        for (int z = (int)MathF.Ceiling(center.Y - radius); z <= center.Y + radius; z++)
        for (int x = (int)MathF.Ceiling(center.X - radius); x <= center.X + radius; x++)
        {
            float distance = Vector2.Distance(center, new(x, z));
            if (distance >= radius) continue;
            float t = 1 - distance / radius;
            float next = this[x, z] + amount * (t * t * (3 - 2 * t));
            if (Math.Abs(next) > Limit) throw new ArgumentOutOfRangeException(nameof(amount));
            if (next == 0) samples.Remove((x, z));
            else samples[(x, z)] = next;
        }
        var changed = samples.ToImmutable();
        return ReferenceEquals(changed, _samples) ? this : new TerrainField(Seed, changed, new Brush(_revision, center, radius));
    }

    internal bool Unchanged(TerrainField previous, TerrainKey key)
    {
        if (this == previous) return true;
        Brush brush;
        if (_brush is { } edit && edit.Basis == previous._revision) brush = edit;
        else if (previous._brush is { } undo && undo.Basis == _revision) brush = undo;
        else return false;

        // Normals also depend on the samples one grid point beyond each edge.
        var origin = new Vector2(key.X, key.Z) * TerrainPatch.Size;
        var nearest = Vector2.Clamp(brush.Center, origin - Vector2.One, origin + new Vector2(TerrainPatch.Size + 1));
        return Vector2.Distance(brush.Center, nearest) >= brush.Radius;
    }

    public TerrainPatch Build(TerrainKey key, bool coarse) => new(this, key, coarse);

    public JsonObject ToJson()
    {
        var data = new JsonArray();
        foreach (var ((x, z), value) in _samples.OrderBy(kv => kv.Key))
            data.Add((JsonNode)new JsonArray(x, z, (double)value));
        return new JsonObject { ["format"] = "icicle.terrain@1", ["seed"] = Seed, ["samples"] = data };
    }

    public static TerrainField Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != "icicle.terrain@1" || doc["samples"] is not JsonArray data)
            throw new FormatException("Invalid terrain.");
        var samples = ImmutableDictionary.CreateBuilder<(int, int), float>();
        foreach (var e in data)
        {
            if (e is not JsonArray { Count: 3 } point) throw new FormatException("Expected [x, z, height].");
            int x = Int(point[0]), z = Int(point[1]);
            float height = Float(point[2]);
            if (x is < -Limit or > Limit || z is < -Limit or > Limit || Math.Abs(height) > Limit || height == 0 ||
                !samples.TryAdd((x, z), height)) throw new FormatException($"Invalid sample at ({x}, {z}).");
        }
        return new TerrainField(Int(doc["seed"]), samples.ToImmutable());
    }
}
