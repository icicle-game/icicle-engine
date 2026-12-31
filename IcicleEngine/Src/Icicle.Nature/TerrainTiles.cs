using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Render.Pools;

namespace Icicle.Nature;

/// <summary>
/// The meshes of a ground, one for every 64 by 64 meters. Each holds four levels of detail with 1, 2, 4 and 8 meters between points. A level is
/// made of square regions that keep all their points along the edge, so whatever level two neighbours are drawn at, no gap opens between them.
/// </summary>
internal static class TerrainTiles
{
    public const int Size = 64;
    private const int Side = Size + 1;
    private const int Points = Side * Side;
    private const int Levels = 4;
    // Meters between two values of the distance field, and how many lie above each other.
    private const int SdfStep = 4, SdfHeight = 8;

    /// <summary>A square that is drawn at one level or not at all.</summary>
    /// <param name="Level">The level it belongs to; 0 is the finest.</param>
    /// <param name="Parent">The region of the next level that covers it, or -1.</param>
    private sealed record Region(int Level, int X, int Z, int Meters, int Parent, int FirstCluster, int ClusterCount);

    /// <summary>A point that a level leaves out, and the triangle that is there instead.</summary>
    private readonly record struct Skipped(int Region, int Point, int A, int B, int C, float OfB, float OfC);

    private static readonly Region[] Regions;
    private static readonly Skipped[] Coarse;
    private static readonly int LeafClusters;
    // The same for every tile: only heights differ.
    private static readonly uint[] Clusters, ClusterVertices;
    private static readonly byte[] ClusterTriangles;
    private static readonly float[] Uv1;

    static TerrainTiles()
    {
        var (flat, up, none) = (new float[Points * 3], new float[Points * 7], new Vector2[Points]);
        Uv1 = new float[Points * 2];
        for (var i = 0; i < Points; i++)
        {
            var (x, z) = (i % Side, i / Side);
            (flat[i * 3], flat[i * 3 + 2]) = (x, z);
            (Uv1[i * 2], Uv1[i * 2 + 1]) = ((x + 0.5f) / Side, (z + 0.5f) / Side);
        }

        var regions = new List<Region>();
        var coarse = new List<Skipped>();
        var (clusters, vertices, triangles) = (new List<uint>(), new List<uint>(), new List<byte>());
        for (var level = 0; level < Levels; level++)
        {
            var (step, meters) = (1 << level, 8 << Math.Max(level, 1));
            var above = regions.Count + (Size / meters) * (Size / meters);
            for (var z = 0; z < Size; z += meters)
            for (var x = 0; x < Size; x += meters)
            {
                var parent = level == Levels - 1 ? -1 : above + z / (2 * meters) * (Size / (2 * meters)) + x / (2 * meters);
                // The finest level and the next have the same squares.
                if (level == 0) parent = above + z / meters * (Size / meters) + x / meters;
                var first = clusters.Count / 4;
                foreach (var indices in Triangulate(x, z, meters, step))
                {
                    if (level > 0) AddSkipped(coarse, regions.Count, indices);
                    var part = Primitives.BuildMeshData(flat, up, none, indices);
                    for (var c = 0; c < part.Clusters.Length; c += 4)
                        clusters.AddRange([part.Clusters[c] + (uint)vertices.Count, part.Clusters[c + 1] + (uint)triangles.Count, part.Clusters[c + 2], part.Clusters[c + 3]]);
                    vertices.AddRange(part.ClusterVertices);
                    triangles.AddRange(part.ClusterTriangles);
                }
                regions.Add(new(level, x, z, meters, parent, first, clusters.Count / 4 - first));
            }
            if (level == 0) LeafClusters = clusters.Count / 4;
        }
        (Regions, Coarse) = ([.. regions], [.. coarse]);
        (Clusters, ClusterVertices, ClusterTriangles) = ([.. clusters], [.. vertices], [.. triangles]);
    }

    /// <summary>The triangles of a region with cells <paramref name="step"/> meters wide, and all points along its edge.</summary>
    private static List<List<int>> Triangulate(int left, int near, int meters, int step)
    {
        // Cells next to each other share points, and a Cluster holds 64: at the finest level that is a block of 8 by 6 cells.
        const int Wide = 8, Deep = 6;
        var blocks = new List<List<int>>();
        var ring = new List<int>();
        var cells = meters / step;
        for (var blockZ = 0; blockZ < cells; blockZ += Deep)
        for (var blockX = 0; blockX < cells; blockX += Wide)
        {
            if (step == 1 || blocks.Count == 0) blocks.Add([]);
            for (var cz = blockZ; cz < Math.Min(blockZ + Deep, cells); cz++)
            for (var cx = blockX; cx < Math.Min(blockX + Wide, cells); cx++)
            {
                int At(int x, int z) => (near + cz * step + z) * Side + left + cx * step + x;
                ring.Clear();
                void Along(bool isEdge, int x, int z, int dx, int dz)
                {
                    for (var i = 0; i < step; i += isEdge ? 1 : step) ring.Add(At(x + dx * i, z + dz * i));
                }
                // From the near left corner around, as seen from above.
                Along(cx == 0, 0, 0, 0, 1);
                Along(cz == cells - 1, 0, step, 1, 0);
                Along(cx == cells - 1, step, step, 0, -1);
                Along(cz == 0, step, 0, -1, 0);
                // The cut runs from the near left corner as in the heights, but where that touches an edge with points in between: triangles meet in a corner that does not.
                var apex = step > 1 && (cx == 0 || cz == 0) ? (cx == cells - 1 ? At(0, step) : cz == cells - 1 ? At(step, 0) : At(step, step)) : At(0, 0);
                var first = ring.IndexOf(apex);
                for (var i = 1; i < ring.Count - 1; i++)
                    blocks[^1].AddRange([apex, ring[(first + i) % ring.Count], ring[(first + i + 1) % ring.Count]]);
            }
        }
        return blocks;
    }

    private static void AddSkipped(List<Skipped> skipped, int region, List<int> indices)
    {
        for (var t = 0; t < indices.Count; t += 3)
        {
            var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
            var ((ax, az), (bx, bz), (cx, cz)) = ((a % Side, a / Side), (b % Side, b / Side), (c % Side, c / Side));
            float twice = (bx - ax) * (cz - az) - (cx - ax) * (bz - az);
            for (var z = Math.Min(az, Math.Min(bz, cz)); z <= Math.Max(az, Math.Max(bz, cz)); z++)
            for (var x = Math.Min(ax, Math.Min(bx, cx)); x <= Math.Max(ax, Math.Max(bx, cx)); x++)
            {
                var ofB = ((x - ax) * (cz - az) - (cx - ax) * (z - az)) / twice;
                var ofC = ((bx - ax) * (z - az) - (x - ax) * (bz - az)) / twice;
                var isCorner = ofB is 0f or 1f && ofC is 0f or 1f;
                if (ofB >= 0f && ofC >= 0f && ofB + ofC <= 1f && !isCorner) skipped.Add(new(region, z * Side + x, a, b, c, ofB, ofC));
            }
        }
    }

    /// <summary>The mesh of the tile that begins <paramref name="left"/>, <paramref name="near"/> meters from the middle of the ground.</summary>
    public static BakedMesh Bake(TerrainField field, int left, int near)
    {
        // One more on each side, for the slopes.
        const int Wide = Side + 2;
        Span<float> heights = stackalloc float[Wide * Wide];
        for (var z = 0; z < Wide; z++)
        for (var x = 0; x < Wide; x++) heights[z * Wide + x] = field[left + x - 1, near + z - 1];

        var (positions, normals, attributes) = (new float[Points * 3], new float[Points * 7], new uint[Points * 3]);
        var (low, high) = (float.PositiveInfinity, float.NegativeInfinity);
        for (var i = 0; i < Points; i++)
        {
            var (x, z) = (i % Side, i / Side);
            var at = (z + 1) * Wide + x + 1;
            var height = heights[at];
            (low, high) = (MathF.Min(low, height), MathF.Max(high, height));
            (positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]) = (x, height, z);
            var normal = Vector3.Normalize(new(heights[at - 1] - heights[at + 1], 2f, heights[at - Wide] - heights[at + Wide]));
            var tangent = Vector3.Normalize(new(normal.Y, -normal.X, 0f));
            normal.CopyTo(normals, i * 7);
            tangent.CopyTo(normals, i * 7 + 3);
            normals[i * 7 + 6] = -1f;
            // Meters, so that a Material repeats at the same size on every ground.
            attributes[i * 3] = BitConverter.SingleToUInt32Bits(left + x);
            attributes[i * 3 + 1] = BitConverter.SingleToUInt32Bits(near + z);
            attributes[i * 3 + 2] = 0xffffffffu;
        }

        var bounds = new float[Clusters.Length * 2];
        for (var c = 0; c < Clusters.Length / 4; c++)
        {
            var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
            foreach (var vertex in ClusterVertices.AsSpan((int)Clusters[c * 4], (int)Clusters[c * 4 + 2]))
            {
                var point = new Vector3(positions.AsSpan((int)vertex * 3, 3));
                (min, max) = (Vector3.Min(min, point), Vector3.Max(max, point));
            }
            new Vector4((min + max) / 2f, Vector3.Distance(min, max) / 2f).CopyTo(bounds, c * 8);
        }

        var sections = new[] { new BakedMeshSection("", 0, Clusters.Length / 4, LeafClusters) };
        return new BakedMesh
        {
            Bounds = [0f, low, 0f, Size, high, Size],
            Sections = [new(0, Clusters.Length / 4, LeafClusters)],
            BakedSections = sections,
            Clusters = Clusters,
            ClusterBounds = bounds,
            ClusterLod = Lod(positions),
            ClusterVertices = ClusterVertices,
            ClusterTriangles = ClusterTriangles,
            Positions = positions,
            Normals = normals,
            Attributes = attributes,
            Uv1 = Uv1,
            Sdfs = [Sdf(positions, normals, low, high)],
        };
    }

    /// <summary>How far each region is from the ground it stands for, and around where, so that the renderer takes the coarsest that looks the same.</summary>
    private static uint[] Lod(float[] positions)
    {
        Span<float> errors = stackalloc float[Regions.Length];
        Span<Vector4> spheres = stackalloc Vector4[Regions.Length];
        Span<Vector2> reach = stackalloc Vector2[Regions.Length];
        float Height(int point) => positions[point * 3 + 1];
        foreach (ref readonly var point in Coarse.AsSpan())
        {
            var a = Height(point.A);
            var drawn = a + (Height(point.B) - a) * point.OfB + (Height(point.C) - a) * point.OfC;
            errors[point.Region] = MathF.Max(errors[point.Region], MathF.Abs(drawn - Height(point.Point)));
        }
        reach.Fill(new(float.PositiveInfinity, float.NegativeInfinity));
        for (var r = 0; r < Regions.Length; r++)
        {
            var region = Regions[r];
            if (region.Level == 0)
            {
                for (var z = region.Z; z <= region.Z + region.Meters; z++)
                for (var x = region.X; x <= region.X + region.Meters; x++)
                    reach[r] = new(MathF.Min(reach[r].X, Height(z * Side + x)), MathF.Max(reach[r].Y, Height(z * Side + x)));
            }
            // A region is never finer or smaller than those it stands for, which come first: only one level of each place is drawn.
            var half = region.Meters / 2f;
            var tall = (reach[r].Y - reach[r].X) / 2f;
            spheres[r] = new(region.X + half, reach[r].X + tall, region.Z + half, MathF.Sqrt(2f * half * half + tall * tall));
            if (region.Parent < 0) continue;
            errors[region.Parent] = MathF.Max(errors[region.Parent], errors[r]);
            reach[region.Parent] = new(MathF.Min(reach[region.Parent].X, reach[r].X), MathF.Max(reach[region.Parent].Y, reach[r].Y));
        }

        // A sphere holds those of the regions it stands for, which come first.
        for (var r = 0; r < Regions.Length; r++)
        {
            if (Regions[r].Parent is not (>= 0 and var parent)) continue;
            var away = Vector3.Distance(spheres[r].AsVector3(), spheres[parent].AsVector3());
            spheres[parent].W = MathF.Max(spheres[parent].W, away + spheres[r].W);
        }

        var words = new uint[Clusters.Length * 3];
        for (var r = 0; r < Regions.Length; r++)
        {
            var region = Regions[r];
            var isRoot = region.Parent < 0;
            for (var c = region.FirstCluster; c < region.FirstCluster + region.ClusterCount; c++)
            {
                var word = words.AsSpan(c * 12, 12);
                var numbers = MemoryMarshal.Cast<uint, float>(word);
                spheres[r].CopyTo(numbers);
                spheres[isRoot ? r : region.Parent].CopyTo(numbers[4..]);
                numbers[8] = errors[r];
                numbers[9] = isRoot ? -1f : errors[region.Parent];
                word[10] = (uint)region.Level | (region.Level == 0 ? 0x100u : 0u) | (isRoot ? 0x200u : 0u) | (uint)r << 16;
            }
        }
        return words;
    }

    /// <summary>The distance to the ground around it, without which global illumination takes a mesh for a solid box.</summary>
    private static BakedMeshSdf Sdf(float[] positions, float[] normals, float low, float high)
    {
        const int Across = Size / SdfStep + 1;
        var (bottom, top) = (low - SdfStep, high + SdfStep);
        var most = new Vector3(Size, top - bottom, Size).Length();
        var voxels = new uint[Across * SdfHeight * Across];
        for (var z = 0; z < Across; z++)
        for (var x = 0; x < Across; x++)
        {
            var point = (z * Side + x) * SdfStep;
            var uv = (uint)(x * 255 / (Across - 1)) << 16 | (uint)(z * 255 / (Across - 1)) << 24;
            for (var y = 0; y < SdfHeight; y++)
            {
                // Exact over an even slope.
                var distance = (bottom + (top - bottom) * y / (SdfHeight - 1) - positions[point * 3 + 1]) * normals[point * 7 + 1];
                voxels[(z * SdfHeight + y) * Across + x] = (uint)(int)MathF.Round(Math.Clamp(distance / most, -1f, 1f) * 32767f) & 0xffffu | uv;
            }
        }
        return new BakedMeshSdf { Min = [0f, bottom, 0f], Max = [Size, top, Size], Dims = [Across, SdfHeight, Across], MaxDist = most, Flags = 0u, Voxels = voxels };
    }
}
