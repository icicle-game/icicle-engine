using System.Collections.Frozen;
using System.Numerics;
using System.Text.Json.Nodes;
using static Icicle.Core.AuthoredAsset;

namespace Icicle.Core;

/// <summary>A stable positive id and normalized texture rectangle (u, v, width, height).</summary>
public readonly record struct Tile(int Id, Vector4 Rect, bool Solid = false);

/// <summary>
/// The tiles that a <see cref="TileMap"/> is painted with: for each the part of one texture that it shows, and whether it is
/// solid.
/// </summary>
public sealed class TileSet
{
    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<TileSet>(
        "icicle.tileSet", AssetSuffixes.TileSet, new("Tile Set", "image", "texture"), Parse, static value => value.ToJson(),
        static (value, ctx) => value.TextureHandle = ctx.Load(value.Texture), static value => [value.Texture]);

    /// <summary>The Asset handle of the texture, which comes with a Tile Set that was loaded; code that makes one gives it.</summary>
    public uint TextureHandle { get; private set; }
    public string Texture { get; }
    public IReadOnlyDictionary<int, Tile> Tiles { get; }

    public TileSet(string texture, IEnumerable<Tile> tiles, uint textureHandle = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(texture);
        Texture = texture;
        TextureHandle = textureHandle;
        var entries = new Dictionary<int, Tile>();
        foreach (var tile in tiles)
        {
            var r = tile.Rect;
            if (tile.Id <= 0 || !entries.TryAdd(tile.Id, tile))
                throw new ArgumentException($"Duplicate or invalid tile id {tile.Id}.");
            if (!(r.X >= 0 && r.Y >= 0 && r.Z > 0 && r.W > 0 && r.X + r.Z <= 1 && r.Y + r.W <= 1))
                throw new ArgumentException($"Invalid rectangle for tile {tile.Id}.");
        }
        Tiles = entries.ToFrozenDictionary();
    }

    public JsonObject ToJson()
    {
        var tiles = new JsonArray();
        foreach (var (id, rect, solid) in Tiles.Values.OrderBy(t => t.Id))
            tiles.Add((JsonNode)new JsonObject
            {
                ["id"] = id, ["rect"] = new JsonArray(rect.X, rect.Y, rect.Z, rect.W), ["solid"] = solid,
            });
        return new JsonObject { ["format"] = "icicle.tileset@1", ["texture"] = Texture, ["tiles"] = tiles };
    }

    public static TileSet Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != "icicle.tileset@1" || doc["tiles"] is not JsonArray items ||
            (string?)doc["texture"] is not string texture) throw new FormatException("Invalid TileSet.");
        var entries = new List<Tile>();
        foreach (var item in items)
        {
            if (item?["rect"] is not JsonArray { Count: 4 } r || item["id"] is null)
                throw new FormatException("Expected a tile id and a four-element rectangle.");
            entries.Add(new Tile(Int(item["id"]), new(Float(r[0]), Float(r[1]), Float(r[2]), Float(r[3])),
                (bool?)item["solid"] ?? false));
        }
        return new TileSet(texture, entries);
    }
}
