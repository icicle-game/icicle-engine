using System.Numerics;

namespace Icicle.Physics.Nav;

/// <summary>Finds the surface of a convex hull, which a physics backend keeps to itself.</summary>
internal static class ConvexHullFaces
{
    private readonly record struct Face(int A, int B, int C, Vector3 Normal)
    {
        public static Face Of(Vector3[] points, int a, int b, int c) =>
            new(a, b, c, Vector3.Normalize(Vector3.Cross(points[b] - points[a], points[c] - points[a])));
    }

    /// <summary>
    /// The hull's triangles as indices into <paramref name="points"/>, counter-clockwise from outside.
    /// Empty when the points span no volume; such a hull gets no body either.
    /// </summary>
    public static IReadOnlyList<int> Triangulate(Vector3[] points)
    {
        if (!QueryShape.SpansVolume(points)) return [];

        // Start from four points far apart, so that the tolerance is small against the first faces.
        var a = points[0];
        var b = Farthest(points, p => Vector3.DistanceSquared(p, a));
        var c = Farthest(points, p => Vector3.Cross(points[b] - a, p - a).LengthSquared());
        var normal = Vector3.Cross(points[b] - a, points[c] - a);
        var d = Farthest(points, p => MathF.Abs(Vector3.Dot(normal, p - a)));
        if (Vector3.Dot(normal, points[d] - a) > 0) (b, c) = (c, b);
        var faces = new List<Face> { Face.Of(points, 0, b, c), Face.Of(points, 0, d, b), Face.Of(points, b, d, c), Face.Of(points, c, d, 0) };
        var tolerance = 1e-5f * Vector3.Distance(points[b], a);

        // shortcut: every point looks at every face, sort the points into the faces they see when hulls reach many thousand points.
        for (var i = 0; i < points.Length; i++)
        {
            bool Sees(Face f) => Vector3.Dot(f.Normal, points[i] - points[f.A]) > tolerance;
            var edges = new HashSet<(int From, int To)>();
            foreach (var f in faces.Where(Sees)) edges.UnionWith([(f.A, f.B), (f.B, f.C), (f.C, f.A)]);
            if (edges.Count == 0) continue;
            faces.RemoveAll(Sees);
            faces.AddRange(edges.Where(e => !edges.Contains((e.To, e.From))).Select(e => Face.Of(points, e.From, e.To, i)));
        }
        return [.. faces.SelectMany(static f => new[] { f.A, f.B, f.C })];
    }

    private static int Farthest(Vector3[] points, Func<Vector3, float> distance)
    {
        var best = 0;
        for (var i = 1; i < points.Length; i++)
        {
            if (distance(points[i]) > distance(points[best])) best = i;
        }
        return best;
    }
}
