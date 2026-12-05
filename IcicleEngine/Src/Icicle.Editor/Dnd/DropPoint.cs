namespace Icicle.Editor.Dnd;

/// <summary>3D world-space ray represented by origin and direction.</summary>
public readonly record struct DropRay((double X, double Y, double Z) Origin, (double X, double Y, double Z) Dir);

/// <summary>Intersects a viewport drop ray with the ground plane <c>y = 0</c>, falling back to 10 m ahead.</summary>
public static class DropPoint
{
    public const double FallbackDistance = 10.0;

    public static (double X, double Y, double Z) GroundPoint(DropRay ray) =>
        GroundPoint(ray.Origin, ray.Dir);

    public static (double X, double Y, double Z) GroundPoint(
        (double X, double Y, double Z) origin,
        (double X, double Y, double Z) dir)
    {
        var t = dir.Y < -1e-6 ? -origin.Y / dir.Y : -1.0;
        if (t >= 0.0)
            return (origin.X + dir.X * t, 0.0, origin.Z + dir.Z * t);
        return (
            origin.X + dir.X * FallbackDistance,
            origin.Y + dir.Y * FallbackDistance,
            origin.Z + dir.Z * FallbackDistance);
    }
}
