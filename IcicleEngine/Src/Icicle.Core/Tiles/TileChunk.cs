namespace Icicle.Core;

/// <summary>A rectangle of cells of a <see cref="TileMap"/>, such as those near the camera.</summary>
/// <param name="X">Its leftmost column.</param>
/// <param name="Y">Its lowest row: rows count upwards.</param>
/// <param name="Width">How many columns it has.</param>
/// <param name="Height">How many rows it has.</param>
public readonly record struct TileArea(int X, int Y, int Width, int Height);
public readonly record struct TileChunkKey(int Layer, int X, int Y);

/// <summary>Immutable block of an orthogonal layer. Cell coordinates increase right and up.</summary>
public sealed class TileChunk
{
    public const int Size = 16;
    public TileChunkKey Key { get; }
    private readonly int[] _ids;

    internal TileChunk(TileChunkKey key, int[] ids) => (Key, _ids) = (key, ids);
    internal void Initialize(int x, int y, int id)
    {
        ref int value = ref _ids[y % Size * Size + x % Size];
        if (value != 0) throw new FormatException($"Duplicate tile at ({Key.Layer}, {x}, {y}).");
        value = id;
    }

    internal int[] Copy() => (int[])_ids.Clone();
    internal int At(int x, int y) => _ids[(y % Size) * Size + x % Size];

    public IEnumerable<(int X, int Y, int Id)> Cells()
    {
        for (int i = 0; i < _ids.Length; i++)
            if (_ids[i] != 0)
                yield return (Key.X * Size + i % Size, Key.Y * Size + i / Size, _ids[i]);
    }

    public IEnumerable<TileArea> SolidRuns(TileSet tiles)
    {
        for (int y = 0; y < Size; y++)
        {
            int start = -1;
            for (int x = 0; x <= Size; x++)
            {
                if (x < Size && tiles.Tiles.TryGetValue(_ids[y * Size + x], out var tile) && tile.Solid)
                {
                    if (start < 0) start = x;
                }
                else if (start >= 0)
                {
                    yield return new TileArea(Key.X * Size + start, Key.Y * Size + y, x - start, 1);
                    start = -1;
                }
            }
        }
    }
}
