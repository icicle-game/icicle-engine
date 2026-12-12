using System.Numerics;

namespace Icicle.Core;

/// <summary>An 8 by 8 patch. Coarse patches retain all boundary samples to match adjacent fine patches.</summary>
public sealed class TerrainPatch
{
    public const int Size = 8;
    public TerrainKey Key { get; }
    public bool Coarse { get; }
    public IReadOnlyList<TerrainVertex> Vertices { get; }
    public IReadOnlyList<int> Indices { get; }
    public IReadOnlyList<Vector3> Vegetation { get; }
    public int PayloadBytes => 24 * Vertices.Count + 4 * Indices.Count + 12 * Vegetation.Count + _samples.Length * 4;
    private readonly int _seed;
    private readonly float[] _samples = new float[(Size + 3) * (Size + 3)];

    internal bool Matches(TerrainField field)
    {
        if (field.Seed != _seed) return false;
        int i = 0;
        for (int z = -1; z <= Size + 1; z++)
        for (int x = -1; x <= Size + 1; x++)
            if (field[Key.X * Size + x, Key.Z * Size + z] != _samples[i++]) return false;
        return true;
    }

    internal TerrainPatch(TerrainField field, TerrainKey key, bool coarse)
    {
        if (Math.Abs((long)key.X * Size) > TerrainField.Limit || Math.Abs((long)key.Z * Size) > TerrainField.Limit)
            throw new ArgumentOutOfRangeException(nameof(key));
        (Key, Coarse, _seed) = (key, coarse, field.Seed);
        int x0 = key.X * Size, z0 = key.Z * Size, i = 0;
        for (int z = -1; z <= Size + 1; z++)
        for (int x = -1; x <= Size + 1; x++)
            _samples[i++] = field[x0 + x, z0 + z];

        float Height(int x, int z) => _samples[(z + 1) * (Size + 3) + x + 1];
        var vertices = new List<TerrainVertex>(coarse ? 53 : 81);
        var vegetation = new List<Vector3>(6);
        var indices = new List<int>(coarse ? 216 : 384);
        var lookup = new int[(Size + 1) * (Size + 1)];
        int Vertex(int x, int z)
        {
            ref int number = ref lookup[z * (Size + 1) + x];
            if (number != 0) return number - 1;
            Vector3 position = new(x + x0, Height(x, z), z + z0);
            var normal = Vector3.Normalize(new Vector3(Height(x - 1, z) - Height(x + 1, z), 2,
                Height(x, z - 1) - Height(x, z + 1)));
            vertices.Add(new TerrainVertex(position, normal));
            number = vertices.Count;
            return number - 1;
        }

        // Sample even grid points owned by this patch; both LODs include these vertices.
        for (int z = 0; z < Size; z += 2)
        for (int x = 0; x < Size; x += 2)
        {
            uint hash = unchecked((uint)((x0 + x) * 73856093 ^ (z0 + z) * 19349663 ^ _seed));
            hash = unchecked((hash ^ (hash >> 16)) * 0x7feb352du);
            if (((hash ^ (hash >> 15)) & 3) == 0)
                vegetation.Add(new Vector3(x + x0, Height(x, z), z + z0));
        }

        int step = coarse ? 2 : 1;
        for (int z = 0; z < Size; z += step)
        for (int x = 0; x < Size; x += step)
        {
            int a = Vertex(x, z), b = Vertex(x, z + step), c = Vertex(x + step, z + step), d = Vertex(x + step, z);
            if (!coarse || (x > 0 && x + step < Size && z > 0 && z + step < Size))
            {
                Triangle(a, b, c);
                Triangle(a, c, d);
                continue;
            }

            int center = Vertex(x + 1, z + 1);
            Edge(a, b, x == 0, x, z + 1);
            Edge(b, c, z + step == Size, x + 1, z + step);
            Edge(c, d, x + step == Size, x + step, z + 1);
            Edge(d, a, z == 0, x + 1, z);

            void Edge(int p, int q, bool split, int mx, int mz)
            {
                if (split)
                {
                    int mid = Vertex(mx, mz);
                    Triangle(center, p, mid);
                    Triangle(center, mid, q);
                }
                else Triangle(center, p, q);
            }
        }
        Vertices = vertices.AsReadOnly();
        Indices = indices.AsReadOnly();
        Vegetation = vegetation.AsReadOnly();

        void Triangle(int a, int b, int c)
        {
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
        }
    }
}
