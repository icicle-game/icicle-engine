using System.Numerics;
using Icicle.Render.Pools;

namespace Icicle.Nature;

/// <summary>A square of <see cref="WaterRings.Cells"/> by as many cells, each 2^<paramref name="Level"/> of the smallest; <paramref name="X"/> and <paramref name="Z"/> count squares of that size from the middle of the box.</summary>
internal readonly record struct WaterTile(int Level, int X, int Z);

/// <summary>
/// The grid of a surface: small cells around the eye and in each ring further out cells twice as large, so that what is drawn hardly depends
/// on how large the surface is. The squares keep their places, and only which of them there are depends on the eye.
/// </summary>
internal static class WaterRings
{
    /// <summary>One square is one Cluster: 64 vertices.</summary>
    public const int Cells = 7;

    /// <summary>A square is split in four as long as the eye is nearer than this many sides of the four.</summary>
    public const float Reach = 8f;

    // Where in its ring a vertex slides toward the next one, as a share of Reach. It is there before a larger square can lie beside it, and does
    // not set off while a smaller one can: those reach half a ring and the diagonal of the square they were split from.
    public const float SlideFrom = 0.72f;
    public const float SlideTo = 0.98f;

    /// <summary>The squares of a surface.</summary>
    /// <param name="eye">The eye along the axes of the box, from its middle.</param>
    /// <param name="above">How far the eye is over or under the calm surface.</param>
    /// <param name="half">Half the length and width; null reaches past the horizon.</param>
    /// <param name="cell">The size of the smallest cells.</param>
    public static void Select(Vector2 eye, float above, Vector2? half, float cell, List<WaterTile> into)
    {
        into.Clear();
        // An edge this far away is less than a pixel under the horizon.
        var horizon = new Vector2(MathF.Max(10_000f, 4096f * MathF.Abs(above)));
        var (low, high) = half is { } h ? (-h, h) : (eye - horizon, eye + horizon);
        var farthest = Vector2.Max(Vector2.Abs(low), Vector2.Abs(high));
        var level = 0;
        while (level < 30 && SideOf(level, cell) < MathF.Max(farthest.X, farthest.Y)) level++;
        for (var z = -1; z <= 0; z++)
        for (var x = -1; x <= 0; x++) Visit(new(level, x, z));

        void Visit(WaterTile tile)
        {
            var side = SideOf(tile.Level, cell);
            var from = new Vector2(tile.X, tile.Z) * side;
            var to = from + new Vector2(side);
            if (from.X >= high.X || from.Y >= high.Y || to.X <= low.X || to.Y <= low.Y) return;
            var away = Vector2.Clamp(eye, from, to) - eye;
            var distance = MathF.Sqrt(away.LengthSquared() + above * above);
            if (tile.Level == 0 || distance >= Reach * side / 2f)
            {
                into.Add(tile);
                return;
            }
            for (var z = 0; z <= 1; z++)
            for (var x = 0; x <= 1; x++) Visit(new(tile.Level - 1, 2 * tile.X + x, 2 * tile.Z + z));
        }
    }

    public static float SideOf(int level, float cell) => MathF.ScaleB(cell * Cells, level);

    /// <summary>The square all others are: its cells are 1 wide, its origin is in its middle, and its first UV set says where in it a vertex is.</summary>
    public static MeshData Mesh()
    {
        const int Row = Cells + 1;
        var positions = new float[Row * Row * 3];
        var normals = new float[Row * Row * 7];
        var places = new Vector2[Row * Row];
        var indices = new List<int>(Cells * Cells * 6);
        for (var z = 0; z < Row; z++)
        for (var x = 0; x < Row; x++)
        {
            var i = z * Row + x;
            places[i] = new(x - 0.5f * Cells, z - 0.5f * Cells);
            (positions[3 * i], positions[3 * i + 2]) = (places[i].X, places[i].Y);
            (normals[7 * i + 1], normals[7 * i + 3], normals[7 * i + 6]) = (1f, 1f, 1f);
            if (x < Cells && z < Cells) indices.AddRange([i, i + Row, i + 1, i + 1, i + Row, i + Row + 1]);
        }
        // A vertex may slide one cell away.
        const float Reach = 0.5f * Cells + 1f;
        return Primitives.BuildMeshData(positions, normals, places, indices) with { Bounds = [-Reach, 0f, -Reach, Reach, 0f, Reach] };
    }
}
