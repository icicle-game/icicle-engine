namespace Icicle.Physics.Nav;

/// <summary>Tuning parameters for baking a 2.5D heightfield NavMesh.</summary>
public readonly record struct NavBakeParams(
    float CellSize = 0.25f,
    float AgentRadius = 0.35f,
    float AgentHeight = 1.8f,
    float MaxClimb = 0.45f,
    float MaxSlopeRad = 0.7853982f)
{
    public NavBakeParams()
        : this(0.25f, 0.35f, 1.8f, 0.45f, 0.7853982f)
    {
    }
}

/// <summary>Axis-aligned convex walkable polygon rectangle at height <see cref="Y"/>.</summary>
public readonly record struct NavPoly(
    float MinX,
    float MaxX,
    float MinZ,
    float MaxZ,
    float Y);

/// <summary>The point of the NavMesh that is nearest to a place.</summary>
/// <param name="X">Its place in the world on X.</param>
/// <param name="Y">Its height in the world.</param>
/// <param name="Z">Its place in the world on Z.</param>
/// <param name="PolyIndex">The number of the polygon of the NavMesh that it lies on.</param>
public readonly record struct NavNearestResult(
    float X,
    float Y,
    float Z,
    int PolyIndex);

internal readonly record struct NavPortal(
    int To,
    float Ax,
    float Az,
    float Bx,
    float Bz,
    float Y);

internal static class FloatTotalOrder
{
    /// <summary>IEEE 754 total order comparison matching f32 total_cmp semantics.</summary>
    public static int Compare(float left, float right)
    {
        int a = BitConverter.SingleToInt32Bits(left);
        int b = BitConverter.SingleToInt32Bits(right);
        a ^= (a >> 31) & int.MaxValue;
        b ^= (b >> 31) & int.MaxValue;
        return a.CompareTo(b);
    }
}
