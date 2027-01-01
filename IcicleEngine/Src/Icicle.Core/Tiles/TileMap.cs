using System.Collections.Immutable;
using System.Text.Json.Nodes;
using static Icicle.Core.TileChunk;
using static Icicle.Core.AuthoredAsset;

namespace Icicle.Core;

public sealed class TileFillLimitException(int maxCells)
    : InvalidOperationException($"Tile fill exceeded its budget of {maxCells} cells.");

/// <summary>Finite orthogonal map with sparse, immutable layers. Zero is empty.</summary>
public sealed class TileMap
{
    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<TileMap>(
        "icicle.tileMap", AssetSuffixes.TileMap, new("Tile Map", "grid", "scene"), Parse, static value => value.ToJson(),
        static (value, ctx) =>
        {
            if (value.TileSetRef is { } reference) value.TileSetHandle = ctx.Load(reference);
        }, static value => value.TileSetRef is { } reference ? [reference] : []);

    /// <summary>The Asset handle of the Tile Set that the map is painted with, which comes with a map that was loaded; code that makes one gives it. 0 when there is none.</summary>
    public uint TileSetHandle { get; private set; }

    /// <summary>Whether the log has told that there are tiles but no Tile Set. A painted copy has it too, so that is told once for a map.</summary>
    internal bool IsMissingSetTold { get; set; }

    private const int MaxBrush = 1_048_576;
    private readonly ImmutableDictionary<TileChunkKey, TileChunk> _chunks;
    /// <summary>How many columns the map has.</summary>
    public int Width { get; }
    /// <summary>How many rows the map has.</summary>
    public int Height { get; }
    public IReadOnlyList<string> Layers { get; }
    public string? TileSetRef { get; }
    public IReadOnlyDictionary<TileChunkKey, TileChunk> Chunks => _chunks;

    public TileMap(int width, int height, IEnumerable<string> layers, string? tileSetRef = null, uint tileSetHandle = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var names = layers.ToArray();
        if (names.Length is 0 or > 256 || names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("A TileMap needs 1 to 256 unique layers.", nameof(layers));
        Width = width;
        Height = height;
        Layers = Array.AsReadOnly(names);
        TileSetRef = tileSetRef;
        TileSetHandle = tileSetHandle;
        _chunks = ImmutableDictionary<TileChunkKey, TileChunk>.Empty;
    }

    private TileMap(TileMap map, ImmutableDictionary<TileChunkKey, TileChunk> chunks) =>
        (Width, Height, Layers, TileSetRef, TileSetHandle, IsMissingSetTold, _chunks) =
            (map.Width, map.Height, map.Layers, map.TileSetRef, map.TileSetHandle, map.IsMissingSetTold, chunks);

    public int this[int layer, int x, int y] =>
        (uint)x < Width && (uint)y < Height && _chunks.TryGetValue(new(layer, x / Size, y / Size), out var chunk)
            ? chunk.At(x, y) : 0;

    public IEnumerable<int> Missing(TileSet tiles) => _chunks.Values.SelectMany(c => c.Cells())
        .Select(c => c.Id).Distinct().Where(id => !tiles.Tiles.ContainsKey(id)).Order();

    public IEnumerable<TileChunk> Visible(TileArea view)
    {
        int x0 = Math.Max(0, view.X), y0 = Math.Max(0, view.Y);
        long x1 = Math.Min(Width, (long)view.X + view.Width), y1 = Math.Min(Height, (long)view.Y + view.Height);
        if (x0 >= x1 || y0 >= y1) yield break;
        int left = x0 / Size, bottom = y0 / Size, right = ((int)x1 - 1) / Size, top = ((int)y1 - 1) / Size;
        if ((long)(right - left + 1) * (top - bottom + 1) * Layers.Count > _chunks.Count * 2L)
        {
            foreach (var chunk in Ordered(_chunks.Values.Where(c =>
                c.Key.X >= left && c.Key.X <= right && c.Key.Y >= bottom && c.Key.Y <= top)))
                yield return chunk;
            yield break;
        }
        for (int layer = 0; layer < Layers.Count; layer++)
            for (int y = bottom; y <= top; y++)
                for (int x = left; x <= right; x++)
                    if (_chunks.TryGetValue(new(layer, x, y), out var c)) yield return c;
    }

    private static IEnumerable<TileChunk> Ordered(IEnumerable<TileChunk> chunks) =>
        chunks.OrderBy(c => c.Key.Layer).ThenBy(c => c.Key.Y).ThenBy(c => c.Key.X);

    public TileMap Paint(int layer, TileArea area, int id)
    {
        if (area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0 ||
            area.Width > Width - area.X || area.Height > Height - area.Y ||
            (long)area.Width * area.Height > MaxBrush)
            throw new ArgumentOutOfRangeException(nameof(area));
        return Edit(layer, Rectangle(), id);

        IEnumerable<(int, int)> Rectangle()
        {
            for (int y = area.Y; y < area.Y + area.Height; y++)
                for (int x = area.X; x < area.X + area.Width; x++)
                    yield return (x, y);
        }
    }

    public TileMap Fill(int layer, int x, int y, int id, int maxCells = MaxBrush)
    {
        if ((uint)x >= Width || (uint)y >= Height || maxCells is <= 0 or > MaxBrush)
            throw new ArgumentOutOfRangeException(nameof(maxCells), "Invalid fill start or cell limit.");
        return Edit(layer, Connected(), id);

        IEnumerable<(int, int)> Connected()
        {
            int match = this[layer, x, y];
            if (id == match) yield break;
            HashSet<(int, int)> seen = [];
            Queue<(int, int)> pending = new();
            void Visit(int cx, int cy)
            {
                if ((uint)cx >= Width || (uint)cy >= Height || this[layer, cx, cy] != match || !seen.Add((cx, cy))) return;
                if (seen.Count > maxCells) throw new TileFillLimitException(maxCells);
                pending.Enqueue((cx, cy));
            }
            Visit(x, y);
            while (pending.TryDequeue(out var cell))
            {
                yield return cell;
                var (cx, cy) = cell;
                Visit(cx - 1, cy);
                Visit(cx + 1, cy);
                Visit(cx, cy - 1);
                Visit(cx, cy + 1);
            }
        }
    }

    private TileMap Edit(int layer, IEnumerable<(int, int)> cells, int id)
    {
        if ((uint)layer >= Layers.Count) throw new ArgumentOutOfRangeException(nameof(layer));
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        var changed = new Dictionary<TileChunkKey, int[]>();
        foreach (var (x, y) in cells)
        {
            var key = new TileChunkKey(layer, x / Size, y / Size);
            if (!changed.TryGetValue(key, out var ids))
            {
                _chunks.TryGetValue(key, out var old);
                if ((old?.At(x, y) ?? 0) == id) continue;
                changed[key] = ids = old?.Copy() ?? new int[Size * Size];
            }
            ids[y % Size * Size + x % Size] = id;
        }
        if (changed.Count == 0) return this;
        var next = _chunks.ToBuilder();
        foreach (var (key, ids) in changed)
        {
            if (Array.TrueForAll(ids, static n => n == 0)) next.Remove(key);
            else next[key] = new TileChunk(key, ids);
        }
        return new TileMap(this, next.ToImmutable());
    }

    public JsonObject ToJson()
    {
        var cells = new JsonArray();
        foreach (var chunk in Ordered(_chunks.Values))
            foreach (var (x, y, id) in chunk.Cells())
                cells.Add((JsonNode)new JsonArray(chunk.Key.Layer, x, y, id));
        var doc = new JsonObject
        {
            ["format"] = "icicle.tilemap@1", ["width"] = Width, ["height"] = Height,
            ["layers"] = JsonUtil.StringArray(Layers), ["cells"] = cells,
        };
        if (TileSetRef is not null) doc["tileSet"] = TileSetRef;
        return doc;
    }

    public static TileMap Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != "icicle.tilemap@1" || doc["layers"] is not JsonArray layers ||
            doc["cells"] is not JsonArray cells || doc["height"] is null || doc["width"] is null)
            throw new FormatException("Invalid TileMap.");
        var map = new TileMap(Int(doc["width"]), Int(doc["height"]), layers.Select(x => (string)x!), (string?)doc["tileSet"]);
        var chunks = map._chunks.ToBuilder();
        foreach (var cell in cells)
        {
            if (cell is not JsonArray { Count: 4 } a || a.Any(v => v is null))
                throw new FormatException("Expected [layer, x, y, id].");
            int layer = Int(a[0]), x = Int(a[1]), y = Int(a[2]), id = Int(a[3]);
            if ((uint)layer >= map.Layers.Count || (uint)x >= map.Width || (uint)y >= map.Height || id <= 0)
                throw new FormatException($"Invalid tile at ({layer}, {x}, {y}).");
            var key = new TileChunkKey(layer, x / Size, y / Size);
            if (!chunks.TryGetValue(key, out var chunk)) chunks[key] = chunk = new TileChunk(key, new int[Size * Size]);
            chunk.Initialize(x, y, id);
        }
        return new TileMap(map, chunks.ToImmutable());
    }
}
