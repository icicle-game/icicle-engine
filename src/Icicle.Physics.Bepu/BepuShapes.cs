using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Icicle.Physics.Bepu;

internal static class BepuShapes
{
    private const float MinDim = PhysicsConstants.MinShapeDimension;
    private const float MinMass = 1e-4f;

    public static bool HasValidPolygonArea(ReadOnlySpan<Vector2> corners)
    {
        if (corners.Length < 3) return false;
        var p0 = corners[0];
        for (var i = 1; i < corners.Length; i++)
        {
            if (!float.IsFinite(corners[i].X) || !float.IsFinite(corners[i].Y)) return false;
            var ax = corners[i].X - p0.X;
            var ay = corners[i].Y - p0.Y;
            for (var j = i + 1; j < corners.Length; j++)
            {
                var bx = corners[j].X - p0.X;
                var by = corners[j].Y - p0.Y;
                if (MathF.Abs(ax * by - ay * bx) > 1e-6f) return true;
            }
        }
        return false;
    }

    public static bool HasValidHullVolume(ReadOnlySpan<Vector3> points)
    {
        if (points.Length < 4) return false;
        var p0 = points[0];
        for (var i = 0; i < points.Length; i++)
        {
            if (!float.IsFinite(points[i].X) || !float.IsFinite(points[i].Y) || !float.IsFinite(points[i].Z))
                return false;
        }
        for (var i = 1; i < points.Length; i++)
        {
            var a = points[i] - p0;
            for (var j = i + 1; j < points.Length; j++)
            {
                var cross = Vector3.Cross(a, points[j] - p0);
                if (cross.LengthSquared() < 1e-10f) continue;
                for (var k = j + 1; k < points.Length; k++)
                {
                    if (MathF.Abs(Vector3.Dot(cross, points[k] - p0)) > 1e-7f) return true;
                }
            }
        }
        return false;
    }

    public static bool TryBuildConvexHull(
        ReadOnlySpan<Vector3> vertices,
        BufferPool pool,
        out ConvexHull hull,
        out Vector3 center,
        out float estimatedVolume)
    {
        if (!HasValidHullVolume(vertices))
        {
            hull = default;
            center = Vector3.Zero;
            estimatedVolume = 0f;
            return false;
        }

        var copy = vertices.ToArray();
        if (!ConvexHullHelper.CreateShape(copy.AsSpan(), pool, out center, out hull))
        {
            hull = default;
            center = Vector3.Zero;
            estimatedVolume = 0f;
            return false;
        }

        // Approximate volume from vertex bounds (positive, deterministic) when computing mass from density.
        var min = copy[0];
        var max = copy[0];
        for (var i = 1; i < copy.Length; i++)
        {
            min = Vector3.Min(min, copy[i]);
            max = Vector3.Max(max, copy[i]);
        }
        var ext = max - min;
        estimatedVolume = MathF.Max(1e-4f, ext.X * ext.Y * ext.Z * 0.5f);
        return true;
    }

    public static bool TryBuildPolygon2DHull(
        ReadOnlySpan<Vector2> corners,
        BufferPool pool,
        out ConvexHull hull,
        out Vector3 center,
        out float estimatedVolume)
    {
        if (!HasValidPolygonArea(corners))
        {
            hull = default;
            center = Vector3.Zero;
            estimatedVolume = 0f;
            return false;
        }

        var extruded = new Vector3[corners.Length * 2];
        const float hz = PhysicsConstants.PlanarHalfDepth;
        for (var i = 0; i < corners.Length; i++)
        {
            var c = corners[i];
            extruded[i * 2] = new Vector3(c.X, c.Y, -hz);
            extruded[i * 2 + 1] = new Vector3(c.X, c.Y, hz);
        }

        if (!ConvexHullHelper.CreateShape(extruded.AsSpan(), pool, out center, out hull))
        {
            hull = default;
            center = Vector3.Zero;
            estimatedVolume = 0f;
            return false;
        }

        var minX = corners[0].X;
        var maxX = minX;
        var minY = corners[0].Y;
        var maxY = minY;
        for (var i = 1; i < corners.Length; i++)
        {
            minX = MathF.Min(minX, corners[i].X);
            maxX = MathF.Max(maxX, corners[i].X);
            minY = MathF.Min(minY, corners[i].Y);
            maxY = MathF.Max(maxY, corners[i].Y);
        }
        estimatedVolume = MathF.Max(1e-4f, (maxX - minX) * (maxY - minY) * (2f * hz) * 0.5f);
        return true;
    }

    private static float ComputeMass(float massOverride, float density, float volume)
    {
        if (massOverride > 0f && float.IsFinite(massOverride)) return MathF.Max(MinMass, massOverride);
        var d = density > 0f && float.IsFinite(density) ? density : 1000f;
        return MathF.Max(MinMass, d * MathF.Max(1e-6f, volume));
    }

    private static BodyInertia LockPlanarInertia(BodyInertia inertia)
    {
        // Zero inverse inertia around X and Y so solver only permits angular motion around Z.
        inertia.InverseInertiaTensor = new Symmetric3x3
        {
            XX = 0f,
            YX = 0f,
            YY = 0f,
            ZX = 0f,
            ZY = 0f,
            ZZ = inertia.InverseInertiaTensor.ZZ,
        };
        return inertia;
    }

    public static bool TryAddBodyShape(
        in RigidBodyDesc desc,
        Shapes shapes,
        BufferPool pool,
        out TypedIndex shapeIndex,
        out BodyInertia inertia,
        out Vector3 hullCenter,
        out float mass)
    {
        hullCenter = Vector3.Zero;
        if (desc.IsPlanar)
        {
            var s2 = desc.Shape2D;
            switch (s2.Kind)
            {
                case ColliderShape2DKind.Circle:
                {
                    var r = MathF.Max(MinDim, s2.Radius);
                    var shape = new Sphere(r);
                    var vol = (4f / 3f) * MathF.PI * r * r * r;
                    mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                    inertia = LockPlanarInertia(shape.ComputeInertia(mass));
                    shapeIndex = shapes.Add(shape);
                    return true;
                }
                case ColliderShape2DKind.Box:
                {
                    var hx = MathF.Max(MinDim, s2.HalfExtents.X);
                    var hy = MathF.Max(MinDim, s2.HalfExtents.Y);
                    const float hz = PhysicsConstants.PlanarHalfDepth;
                    var shape = new Box(hx * 2f, hy * 2f, hz * 2f);
                    var vol = 8f * hx * hy * hz;
                    mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                    inertia = LockPlanarInertia(shape.ComputeInertia(mass));
                    shapeIndex = shapes.Add(shape);
                    return true;
                }
                case ColliderShape2DKind.Capsule:
                {
                    var r = MathF.Max(MinDim, s2.Radius);
                    var hh = MathF.Max(MinDim, s2.HalfHeight);
                    var shape = new Capsule(r, hh * 2f);
                    var vol = MathF.PI * r * r * (2f * hh) + (4f / 3f) * MathF.PI * r * r * r;
                    mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                    inertia = LockPlanarInertia(shape.ComputeInertia(mass));
                    shapeIndex = shapes.Add(shape);
                    return true;
                }
                case ColliderShape2DKind.Polygon:
                {
                    if (s2.Vertices is null || !TryBuildPolygon2DHull(s2.Vertices, pool, out var hull, out hullCenter, out var vol))
                    {
                        shapeIndex = default;
                        inertia = default;
                        mass = 0f;
                        return false;
                    }
                    hullCenter.Z = 0f;
                    mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                    inertia = LockPlanarInertia(hull.ComputeInertia(mass));
                    shapeIndex = shapes.Add(hull);
                    return true;
                }
                default:
                    shapeIndex = default;
                    inertia = default;
                    mass = 0f;
                    return false;
            }
        }

        var s3 = desc.Shape3D;
        switch (s3.Kind)
        {
            case ColliderShapeKind.Sphere:
            {
                var r = MathF.Max(MinDim, s3.Radius);
                var shape = new Sphere(r);
                var vol = (4f / 3f) * MathF.PI * r * r * r;
                mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                inertia = shape.ComputeInertia(mass);
                shapeIndex = shapes.Add(shape);
                return true;
            }
            case ColliderShapeKind.Box:
            {
                var hx = MathF.Max(MinDim, s3.HalfExtents.X);
                var hy = MathF.Max(MinDim, s3.HalfExtents.Y);
                var hz = MathF.Max(MinDim, s3.HalfExtents.Z);
                var shape = new Box(hx * 2f, hy * 2f, hz * 2f);
                var vol = 8f * hx * hy * hz;
                mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                inertia = shape.ComputeInertia(mass);
                shapeIndex = shapes.Add(shape);
                return true;
            }
            case ColliderShapeKind.Capsule:
            {
                var r = MathF.Max(MinDim, s3.Radius);
                var hh = MathF.Max(MinDim, s3.HalfHeight);
                var shape = new Capsule(r, hh * 2f);
                var vol = MathF.PI * r * r * (2f * hh) + (4f / 3f) * MathF.PI * r * r * r;
                mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                inertia = shape.ComputeInertia(mass);
                shapeIndex = shapes.Add(shape);
                return true;
            }
            case ColliderShapeKind.Cylinder:
            {
                var r = MathF.Max(MinDim, s3.Radius);
                var hh = MathF.Max(MinDim, s3.HalfHeight);
                var shape = new Cylinder(r, hh * 2f);
                var vol = MathF.PI * r * r * (2f * hh);
                mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                inertia = shape.ComputeInertia(mass);
                shapeIndex = shapes.Add(shape);
                return true;
            }
            case ColliderShapeKind.ConvexHull:
            {
                if (s3.Vertices is null || !TryBuildConvexHull(s3.Vertices, pool, out var hull, out hullCenter, out var vol))
                {
                    shapeIndex = default;
                    inertia = default;
                    mass = 0f;
                    return false;
                }
                mass = ComputeMass(desc.Mass, desc.Surface.Density, vol);
                inertia = hull.ComputeInertia(mass);
                shapeIndex = shapes.Add(hull);
                return true;
            }
            default:
                shapeIndex = default;
                inertia = default;
                mass = 0f;
                return false;
        }
    }
}
