using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Nature;

/// <summary>The plants that come with the engine: their meshes, built here, and Materials that go with them.</summary>
internal static class PlantShapes
{
    /// <summary>The mesh and the Material that a kind is drawn with. A mesh of 0 has nothing to draw; a Material of 0 is that of the mesh itself.</summary>
    public static (uint Mesh, uint Material) Load(AssetStore assets, PlantKind kind)
    {
        var material = kind.Material.Length > 0 ? assets.Load(kind.Material) : 0u;
        if (kind.Shape == PlantShape.Mesh) return (kind.Mesh.Length > 0 ? assets.Load(kind.Mesh) : 0u, material);
        var name = "#plants/" + kind.Shape.ToString().ToLowerInvariant();
        return (Own(assets, "icicle.mesh:" + name, () => Mesh(kind.Shape)), material != 0u ? material : Own(assets, "icicle.material:" + name, () => Look(kind.Shape)));
    }

    // Made when the first one is planted.
    private static uint Own(AssetStore assets, string reference, Func<object> make) =>
        assets.GetInfo(reference) is { State: not AssetState.Released } known ? known.Handle : assets.Create(reference, make());

    private static MaterialData Look(PlantShape shape)
    {
        // Sway, the height it is reached at, how much light shines through, how much the color changes over the land.
        var (sway, height, through, variation) = shape switch
        {
            PlantShape.Grass => (0.2, 0.4, 0.9, 0.8),
            PlantShape.Flower => (0.16, 0.45, 0.5, 0.0),
            PlantShape.Bush => (0.07, 1.0, 0.6, 0.45),
            _ => (0.3, 5.0, 0.6, 0.4),
        };
        return MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["metallicFactor"] = 0.0,
            ["roughnessFactor"] = 0.75,
            ["specularFactor"] = 0.4,
            ["translucencyFactor"] = through,
            ["variationFactor"] = variation,
            ["windSway"] = sway,
            ["windHeight"] = height,
        });
    }

    public static BakedMesh Mesh(PlantShape shape) => shape switch
    {
        PlantShape.Grass => Grass(),
        PlantShape.Flower => Flower(),
        PlantShape.Bush => Bush(),
        PlantShape.Tree => Tree(),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    /// <summary>Nine blades, as many as fit into a Cluster: fewer cost as much to draw.</summary>
    private static BakedMesh Grass()
    {
        var sketch = new Sketch(7);
        for (var i = 0; i < 9; i++)
        {
            var angle = i * 2.4f + 0.7f * sketch.Next();
            var away = new Vector3(SimMath.Cos(angle), 0f, SimMath.Sin(angle));
            var root = away * 0.17f * MathF.Sqrt((i + 0.5f) / 9f);
            var tall = 0.2f + 0.24f * sketch.Next();
            var dry = sketch.Next() > 0.8f;
            var color = dry ? new Vector3(0.42f, 0.38f, 0.16f) : SimMath.Lerp(new Vector3(0.15f, 0.26f, 0.04f), new(0.27f, 0.36f, 0.07f), sketch.Next());
            sketch.Blade(root, angle + 1.2f * (sketch.Next() - 0.5f), tall, 0.015f, tall * (0.15f + 0.4f * sketch.Next()), color, 0.22f);
        }
        return sketch.Build([(0, 0f)]);
    }

    /// <summary>Three daisies on stems of different height.</summary>
    private static BakedMesh Flower()
    {
        var sketch = new Sketch(3);
        for (var i = 0; i < 3; i++)
        {
            var angle = i * 2.1f + 0.5f;
            var root = new Vector3(SimMath.Cos(angle), 0f, SimMath.Sin(angle)) * 0.11f;
            var tall = 0.3f + 0.07f * i;
            var head = sketch.Blade(root, angle, tall, 0.007f, 0.07f, new(0.18f, 0.28f, 0.06f), 0.4f);
            sketch.Blade(root, angle + 2f, 0.14f, 0.02f, 0.08f, new(0.16f, 0.27f, 0.05f), 0.3f);
            sketch.Daisy(head, Vector3.Normalize(new(SimMath.Cos(angle) * 0.35f, 1f, SimMath.Sin(angle) * 0.35f)), 0.034f);
        }
        return sketch.Build([(0, 0f)]);
    }

    private static BakedMesh Bush()
    {
        var sketch = new Sketch(11);
        (Vector3 At, float Radius)[] clumps = [(new(0f, 0.5f, 0f), 0.48f), (new(0.34f, 0.36f, 0.12f), 0.34f), (new(-0.28f, 0.38f, 0.22f), 0.36f), (new(-0.05f, 0.34f, -0.36f), 0.34f)];
        return Leafy(sketch, clumps, leaves: 850, size: 0.12f, middle: new(0f, 0.3f, 0f), new(0.08f, 0.14f, 0.025f), new(0.2f, 0.29f, 0.06f), near: 14f, far: 45f);
    }

    private static BakedMesh Tree()
    {
        var sketch = new Sketch(5);
        // A big clump inside, and the others around it from the bottom up.
        var (middle, clumps) = (new Vector3(0f, 4.05f, 0f), new List<(Vector3 At, float Radius)> { (new(0f, 4.2f, 0f), 1.25f) });
        for (var i = 0; i < 15; i++)
        {
            var up = -0.72f + 1.64f * (i + 0.5f) / 15f;
            var (sin, cos) = SimMath.SinCos(i * 2.4f + 0.5f * sketch.Next());
            var way = new Vector3(cos, 0f, sin) * MathF.Sqrt(1f - up * up) + new Vector3(0f, up, 0f);
            clumps.Add((middle + way * new Vector3(1.4f, 1.6f, 1.4f) * (0.78f + 0.42f * sketch.Next()), 0.6f + 0.32f * sketch.Next()));
        }
        var bark = new Vector3(0.16f, 0.12f, 0.085f);
        var fork = new Vector3(0.06f, 1.7f, 0.03f);
        sketch.Limb(new(0f, -0.15f, 0f), fork, 0.2f, 0.13f, bark);
        sketch.Limb(fork, middle, 0.13f, 0.05f, bark);
        for (var i = 1; i < 9; i++) sketch.Limb(SimMath.Lerp(fork, middle, 0.09f * i - 0.09f), clumps[i].At, 0.075f, 0.03f, bark);
        return Leafy(sketch, [.. clumps], leaves: 4200, size: 0.25f, middle, new(0.06f, 0.11f, 0.02f), new(0.18f, 0.26f, 0.055f), near: 28f, far: 90f);
    }

    /// <summary>Clumps of leaves around dark cores, in three levels of detail: with a third of the leaves from <paramref name="near"/> meters on, and an eighth from <paramref name="far"/>, each as much larger.</summary>
    private static BakedMesh Leafy(Sketch sketch, (Vector3 At, float Radius)[] clumps, int leaves, float size, Vector3 middle, Vector3 inside, Vector3 outside, float near, float far)
    {
        foreach (var (at, radius) in clumps) sketch.Core(at, 0.66f * radius, inside * 0.5f);
        var solid = sketch.Count;
        var all = clumps.Sum(static clump => clump.Radius * clump.Radius);
        var placed = new List<(Vector3 At, Vector3 Out, float Turn, float Tilt, Vector3 Color)>();
        foreach (var (at, radius) in clumps)
        {
            for (var i = 0; i < leaves * radius * radius / all; i++)
            {
                // Evenly around, and more of them near the surface.
                var up = 1f - 2f * sketch.Next();
                var (sin, cos) = SimMath.SinCos(sketch.Next() * MathF.Tau);
                var way = new Vector3(cos, 0f, sin) * MathF.Sqrt(1f - up * up) + new Vector3(0f, up, 0f);
                var deep = 0.7f + 0.36f * MathF.Sqrt(sketch.Next());
                var place = at + way * radius * deep;
                // One that lies inside another clump is not seen.
                if (clumps.Any(other => other.At != at && Vector3.Distance(place, other.At) < 0.7f * other.Radius)) continue;
                var light = Math.Clamp((deep - 0.7f) / 0.36f, 0f, 1f) * (0.75f + 0.25f * up);
                placed.Add((place, Vector3.Normalize(0.6f * way + Vector3.Normalize(place - middle) + new Vector3(0f, 0.35f, 0f)), sketch.Next() * MathF.Tau, sketch.Next() - 0.5f, SimMath.Lerp(inside, outside, light) * (0.8f + 0.4f * sketch.Next())));
            }
        }
        var levels = new List<(int From, float Error)>();
        foreach (var (every, larger, meters) in new[] { (1, 1f, 0f), (3, 1.7f, near), (8, 2.75f, far) })
        {
            // A pixel at that distance, in the usual window.
            levels.Add((sketch.Count, meters / 1100f));
            for (var i = 0; i < placed.Count; i += every)
            {
                var leaf = placed[i];
                sketch.Leaf(leaf.At, leaf.Out, leaf.Turn, leaf.Tilt, size * larger, leaf.Color);
            }
        }
        return sketch.Build(levels, always: solid);
    }

    /// <summary>Collects triangles that are seen from both sides, with normals that let light fall on them as on what they are a part of.</summary>
    private sealed class Sketch(int seed)
    {
        private readonly Random _random = new(seed);
        private readonly List<float> _positions = [], _normals = [];
        private readonly List<Vector2> _uvs = [];
        private readonly List<Vector3> _colors = [];
        private readonly List<int> _indices = [];

        public int Count => _indices.Count;

        public float Next() => _random.NextSingle();

        private int Add(Vector3 at, Vector3 normal, Vector3 color)
        {
            _positions.AddRange([at.X, at.Y, at.Z]);
            normal = Vector3.Normalize(normal);
            _normals.AddRange([normal.X, normal.Y, normal.Z, 0f, 0f, 0f, 0f]);
            _uvs.Add(default);
            _colors.Add(color);
            return _colors.Count - 1;
        }

        // The Material shows one side of a triangle, and would turn the normal of the other.
        private void Both(int a, int b, int c) => _indices.AddRange([a, b, c, a, c, b]);

        /// <summary>A blade that rises <paramref name="tall"/> meters and leans over by <paramref name="lean"/>. Gives the place of its tip.</summary>
        public Vector3 Blade(Vector3 root, float angle, float tall, float wide, float lean, Vector3 color, float dark)
        {
            var toward = new Vector3(SimMath.Cos(angle), 0f, SimMath.Sin(angle));
            var side = new Vector3(-toward.Z, 0f, toward.X);
            Vector3 At(float t) => root + toward * (lean * t * t) + new Vector3(0f, tall * (t - 0.18f * t * t * (lean / tall)), 0f);
            Span<(float T, float Wide)> rows = [(-0.12f, 0.8f), (0.38f, 1f), (0.74f, 0.7f)];
            var last = (-1, -1);
            foreach (var (t, share) in rows)
            {
                // Lit like the meadow it stands in, a little rounded.
                var normal = new Vector3(0f, 1f, 0f) - 0.35f * toward * t;
                var shade = color * SimMath.Lerp(dark, 1f, MathF.Max(t, 0f));
                var (left, right) = (Add(At(t) - side * (0.5f * wide * share), normal - 0.3f * side, shade), Add(At(t) + side * (0.5f * wide * share), normal + 0.3f * side, shade));
                if (last.Item1 >= 0)
                {
                    Both(last.Item1, last.Item2, right);
                    Both(last.Item1, right, left);
                }
                last = (left, right);
            }
            Both(last.Item1, last.Item2, Add(At(1f), new Vector3(0f, 1f, 0f) - 0.35f * toward, color));
            return At(1f);
        }

        public void Daisy(Vector3 at, Vector3 up, float radius)
        {
            var side = Vector3.Normalize(Vector3.Cross(up, Vector3.UnitX));
            var other = Vector3.Cross(up, side);
            Vector3 Around(float turn, float far) => at + (side * SimMath.Cos(turn * MathF.Tau) + other * SimMath.Sin(turn * MathF.Tau)) * (radius * far);
            const int Petals = 9;
            var (white, yellow) = (new Vector3(0.78f, 0.78f, 0.72f), new Vector3(0.75f, 0.48f, 0.03f));
            for (var i = 0; i < Petals; i++)
            {
                var (a, b, c) = (i / (float)Petals, (i + 0.42f) / Petals, (i - 0.42f) / Petals);
                Both(Add(Around(a, 0.2f), up, white * 0.7f), Add(Around(b, 1f) - up * radius * 0.12f, up, white), Add(Around(c, 1f) - up * radius * 0.12f, up, white));
            }
            var middle = Add(at + up * radius * 0.22f, up, yellow);
            var ring = Enumerable.Range(0, 6).Select(i => Add(Around(i / 6f, 0.34f) + up * radius * 0.06f, up + 0.6f * (Around(i / 6f, 1f) - at) / radius, yellow * 0.8f)).ToArray();
            for (var i = 0; i < 6; i++) Both(middle, ring[i], ring[(i + 1) % 6]);
        }

        /// <summary>A leaf folded along its middle.</summary>
        public void Leaf(Vector3 at, Vector3 normal, float turn, float tilt, float size, Vector3 color)
        {
            var side = Vector3.Normalize(Vector3.Cross(MathF.Abs(normal.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY, normal));
            var along = Vector3.Normalize(side * SimMath.Cos(turn) + Vector3.Cross(normal, side) * SimMath.Sin(turn) + normal * tilt);
            var across = Vector3.Normalize(Vector3.Cross(normal, along));
            var (stem, tip) = (Add(at - along * size * 0.5f, normal, color * 0.7f), Add(at + along * size * 0.5f, normal, color * 1.1f));
            var lift = Vector3.Cross(along, across) * (size * 0.1f);
            var (left, right) = (Add(at - across * size * 0.3f + lift, normal - 0.3f * across, color), Add(at + across * size * 0.3f + lift, normal + 0.3f * across, color));
            Both(stem, left, tip);
            Both(stem, tip, right);
        }

        /// <summary>A dark ball that fills a clump, so that one does not look through it.</summary>
        public void Core(Vector3 at, float radius, Vector3 color)
        {
            const int Around = 7;
            var (bottom, top) = (Add(at - new Vector3(0f, radius, 0f), -Vector3.UnitY, color * 0.6f), Add(at + new Vector3(0f, radius, 0f), Vector3.UnitY, color));
            var rings = new int[2, Around];
            for (var row = 0; row < 2; row++)
            for (var i = 0; i < Around; i++)
            {
                var (sin, cos) = SimMath.SinCos((i + 0.5f * row) * MathF.Tau / Around);
                var way = new Vector3(cos * 0.88f, row == 0 ? -0.47f : 0.47f, sin * 0.88f);
                rings[row, i] = Add(at + way * radius, way, color * (row == 0 ? 0.7f : 0.95f));
            }
            for (var i = 0; i < Around; i++)
            {
                var next = (i + 1) % Around;
                _indices.AddRange([bottom, rings[0, i], rings[0, next], rings[0, i], rings[1, i], rings[0, next], rings[0, next], rings[1, i], rings[1, next], rings[1, i], top, rings[1, next]]);
            }
        }

        public void Limb(Vector3 from, Vector3 to, float thick, float thin, Vector3 color)
        {
            const int Sides = 7;
            var along = Vector3.Normalize(to - from);
            var side = Vector3.Normalize(Vector3.Cross(along, MathF.Abs(along.X) > 0.9f ? Vector3.UnitZ : Vector3.UnitX));
            var other = Vector3.Cross(side, along);
            var (low, high) = (new int[Sides], new int[Sides]);
            for (var i = 0; i < Sides; i++)
            {
                var (sin, cos) = SimMath.SinCos(i * MathF.Tau / Sides);
                var way = side * cos + other * sin;
                (low[i], high[i]) = (Add(from + way * thick, way, color), Add(to + way * thin, way, color * 0.8f));
            }
            for (var i = 0; i < Sides; i++)
            {
                var next = (i + 1) % Sides;
                _indices.AddRange([low[i], high[i], low[next], low[next], high[i], high[next]]);
            }
        }

        /// <summary>
        /// The mesh. Each level begins at a number of indices and ends where the next one begins, and is how far from the true shape its error says;
        /// the first <paramref name="always"/> indices are part of every level.
        /// </summary>
        public BakedMesh Build(IReadOnlyList<(int From, float Error)> levels, int always = 0)
        {
            var (positions, normals) = (_positions.ToArray(), _normals.ToArray());
            var whole = Primitives.BuildMeshData(positions, normals, _uvs, _indices);
            var (clusters, bounds, vertices, triangles, lod) = (new List<uint>(), new List<float>(), new List<uint>(), new List<byte>(), new List<uint>());
            var (low, high) = (new Vector3(whole.Bounds.AsSpan(0, 3)), new Vector3(whole.Bounds.AsSpan(3, 3)));
            var sphere = new Vector4((low + high) / 2f, Vector3.Distance(low, high) / 2f);
            var leaves = 0;
            for (var level = 0; level < levels.Count; level++)
            {
                var (from, end) = (levels[level].From, level + 1 < levels.Count ? levels[level + 1].From : _indices.Count);
                var part = Primitives.BuildMeshData(positions, normals, _uvs, [.. _indices[..always], .. _indices[from..end]]);
                for (var c = 0; c < part.Clusters.Length; c += 4)
                {
                    clusters.AddRange([part.Clusters[c] + (uint)vertices.Count, part.Clusters[c + 1] + (uint)triangles.Count, part.Clusters[c + 2], part.Clusters[c + 3]]);
                    foreach (var number in new[] { sphere.X, sphere.Y, sphere.Z, sphere.W, sphere.X, sphere.Y, sphere.Z, sphere.W, levels[level].Error, level + 1 < levels.Count ? levels[level + 1].Error : -1f })
                        lod.Add(BitConverter.SingleToUInt32Bits(number));
                    lod.AddRange([(uint)level | (level == 0 ? 0x100u : 0u) | (level + 1 == levels.Count ? 0x200u : 0u) | (uint)level << 16, 0u]);
                }
                bounds.AddRange(part.ClusterBounds);
                vertices.AddRange(part.ClusterVertices);
                triangles.AddRange(part.ClusterTriangles);
                if (level == 0) leaves = clusters.Count / 4;
            }
            for (var i = 0; i < _colors.Count; i++)
            {
                static uint Byte(float value) => (uint)(Math.Clamp(value, 0f, 1f) * 255f + 0.5f);
                whole.Attributes[i * 3 + 2] = Byte(_colors[i].X) | Byte(_colors[i].Y) << 8 | Byte(_colors[i].Z) << 16 | 0xff000000u;
            }
            return BakedMesh.FromMeshData(whole with
            {
                Sections = [new(0, clusters.Count / 4, leaves)],
                Clusters = [.. clusters],
                ClusterBounds = [.. bounds],
                ClusterLod = [.. lod],
                ClusterVertices = [.. vertices],
                ClusterTriangles = [.. triangles],
            });
        }
    }
}
