using System.Numerics;

namespace Icicle.Physics.Nav;

/// <summary>Immutable baked 2.5D NavMesh supporting nearest-point projection and pathfinding.</summary>
public sealed class NavMesh
{
    public static NavMesh Empty { get; } = new([], [], 0);

    private readonly NavPoly[] _polys;
    private readonly float[] _centerX;
    private readonly float[] _centerZ;
    private readonly NavPortal[][] _portals;

    internal NavMesh(NavPoly[] polys, NavPortal[][] portals, int portalCount)
    {
        _polys = polys;
        _portals = portals;
        _centerX = new float[polys.Length];
        _centerZ = new float[polys.Length];
        for (int i = 0; i < polys.Length; i++)
        {
            _centerX[i] = 0.5f * (polys[i].MinX + polys[i].MaxX);
            _centerZ[i] = 0.5f * (polys[i].MinZ + polys[i].MaxZ);
        }
        Polys = Array.AsReadOnly(polys);
        PortalCount = portalCount;
    }

    /// <summary>Walkable axis-aligned polygon rectangles in deterministic bake order.</summary>
    public IReadOnlyList<NavPoly> Polys { get; }

    /// <summary>Total number of undirected portals connecting adjacent polygons.</summary>
    public int PortalCount { get; }

    /// <summary>Projects a world-space point onto the nearest walkable polygon.</summary>
    public NavNearestResult? NearestPoint(float x, float y, float z)
    {
        if (_polys.Length == 0 || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return null;

        bool hasBest = false;
        int bestIdx = 0;
        float bestX = 0f;
        float bestY = 0f;
        float bestZ = 0f;
        float bestD2 = 0f;

        for (int idx = 0; idx < _polys.Length; idx++)
        {
            NavPoly p = _polys[idx];
            float cx = Math.Clamp(x, p.MinX, p.MaxX);
            float cz = Math.Clamp(z, p.MinZ, p.MaxZ);
            float dx = x - cx;
            float dy = y - p.Y;
            float dz = z - cz;
            float d2 = dx * dx + dz * dz + dy * dy * 2f;
            if (!hasBest || d2 < bestD2)
            {
                hasBest = true;
                bestIdx = idx;
                bestX = cx;
                bestY = p.Y;
                bestZ = cz;
                bestD2 = d2;
            }
        }

        return new NavNearestResult(bestX, bestY, bestZ, bestIdx);
    }

    /// <summary>Computes a smoothed 3D path from start to goal, capped at <paramref name="maxPoints"/>.</summary>
    public Vector3[] FindPath(
        float sx,
        float sy,
        float sz,
        float gx,
        float gy,
        float gz,
        int maxPoints = 512)
    {
        if (maxPoints <= 0 || _polys.Length == 0)
            return [];

        NavNearestResult? startOpt = NearestPoint(sx, sy, sz);
        if (startOpt is null)
            return [];
        NavNearestResult? goalOpt = NearestPoint(gx, gy, gz);
        if (goalOpt is null)
            return [];

        NavNearestResult start = startOpt.Value;
        NavNearestResult goal = goalOpt.Value;

        if (start.PolyIndex == goal.PolyIndex)
        {
            return maxPoints == 1
                ? [new Vector3(start.X, start.Y, start.Z)]
                : [new Vector3(start.X, start.Y, start.Z), new Vector3(goal.X, goal.Y, goal.Z)];
        }

        int n = _polys.Length;
        var gScore = new float[n];
        Array.Fill(gScore, float.PositiveInfinity);
        var cameFromPoly = new int[n];
        Array.Fill(cameFromPoly, -1);
        var cameFromPortal = new NavPortal[n];
        var closed = new bool[n];
        var open = new PriorityQueue<int, AStarKey>();

        float Heuristic(int p)
        {
            float dx = _centerX[p] - goal.X;
            float dy = _polys[p].Y - goal.Y;
            float dz = _centerZ[p] - goal.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        gScore[start.PolyIndex] = 0f;
        open.Enqueue(start.PolyIndex, new AStarKey(Heuristic(start.PolyIndex), start.PolyIndex));

        bool found = false;
        while (open.TryDequeue(out int cur, out _))
        {
            if (cur == goal.PolyIndex)
            {
                found = true;
                break;
            }
            if (closed[cur])
                continue;
            closed[cur] = true;

            float curCx = _centerX[cur];
            float curY = _polys[cur].Y;
            float curCz = _centerZ[cur];
            float curG = gScore[cur];

            NavPortal[] curPortals = _portals[cur];
            for (int pi = 0; pi < curPortals.Length; pi++)
            {
                NavPortal portal = curPortals[pi];
                int next = portal.To;
                if (closed[next])
                    continue;

                float dx = _centerX[next] - curCx;
                float dy = _polys[next].Y - curY;
                float dz = _centerZ[next] - curCz;
                float tentative = curG + MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (tentative < gScore[next])
                {
                    gScore[next] = tentative;
                    cameFromPoly[next] = cur;
                    cameFromPortal[next] = portal;
                    open.Enqueue(next, new AStarKey(tentative + Heuristic(next), next));
                }
            }
        }

        if (!found)
            return [];

        var corridor = new List<NavPortal>();
        for (int cur = goal.PolyIndex; cameFromPoly[cur] >= 0; cur = cameFromPoly[cur])
            corridor.Add(cameFromPortal[cur]);
        corridor.Reverse();

        return PullFunnel(
            new Vector3(start.X, start.Y, start.Z),
            new Vector3(goal.X, goal.Y, goal.Z),
            corridor,
            maxPoints);
    }

    private static Vector3[] PullFunnel(Vector3 start, Vector3 goal, List<NavPortal> portals, int maxPoints)
    {
        int count = portals.Count + 2;
        var leftPts = new Vector3[count];
        var rightPts = new Vector3[count];
        leftPts[0] = start;
        rightPts[0] = start;
        for (int k = 0; k < portals.Count; k++)
        {
            NavPortal p = portals[k];
            leftPts[k + 1] = new Vector3(p.Ax, p.Y, p.Az);
            rightPts[k + 1] = new Vector3(p.Bx, p.Y, p.Bz);
        }
        leftPts[count - 1] = goal;
        rightPts[count - 1] = goal;

        var result = new List<Vector3> { start };
        Vector3 apex = start;
        Vector3 left = leftPts[0];
        Vector3 right = rightPts[0];
        int leftIdx = 0;
        int rightIdx = 0;

        int i = 1;
        while (i < count)
        {
            Vector3 pLeft = leftPts[i];
            Vector3 pRight = rightPts[i];

            if (TriArea2(apex.X, apex.Z, right.X, right.Z, pRight.X, pRight.Z) <= 0f)
            {
                bool apexEqRight = MathF.Abs(apex.X - right.X) < 1e-5f && MathF.Abs(apex.Z - right.Z) < 1e-5f;
                if (apexEqRight || TriArea2(apex.X, apex.Z, left.X, left.Z, pRight.X, pRight.Z) > 0f)
                {
                    right = pRight;
                    rightIdx = i;
                }
                else
                {
                    PushUnique(result, left);
                    apex = left;
                    int apexIdx = leftIdx;
                    left = apex;
                    right = apex;
                    leftIdx = apexIdx;
                    rightIdx = apexIdx;
                    i = apexIdx + 1;
                    continue;
                }
            }

            if (TriArea2(apex.X, apex.Z, left.X, left.Z, pLeft.X, pLeft.Z) >= 0f)
            {
                bool apexEqLeft = MathF.Abs(apex.X - left.X) < 1e-5f && MathF.Abs(apex.Z - left.Z) < 1e-5f;
                if (apexEqLeft || TriArea2(apex.X, apex.Z, right.X, right.Z, pLeft.X, pLeft.Z) < 0f)
                {
                    left = pLeft;
                    leftIdx = i;
                }
                else
                {
                    PushUnique(result, right);
                    apex = right;
                    int apexIdx = rightIdx;
                    left = apex;
                    right = apex;
                    leftIdx = apexIdx;
                    rightIdx = apexIdx;
                    i = apexIdx + 1;
                    continue;
                }
            }

            i++;
        }

        PushUnique(result, goal);

        int outCount = Math.Min(result.Count, maxPoints);
        var output = new Vector3[outCount];
        result.CopyTo(0, output, 0, outCount);
        return output;
    }

    // Positive when c lies to the right of ray a->b in right-handed Y-up XZ space (matches portal left/right winding).
    private static float TriArea2(float ax, float az, float bx, float bz, float cx, float cz) =>
        (bx - ax) * (cz - az) - (cx - ax) * (bz - az);

    private static void PushUnique(List<Vector3> output, Vector3 pt)
    {
        if (output.Count > 0)
        {
            Vector3 last = output[^1];
            float dx = last.X - pt.X;
            float dy = last.Y - pt.Y;
            float dz = last.Z - pt.Z;
            if (dx * dx + dy * dy + dz * dz < 1e-6f)
                return;
        }
        output.Add(pt);
    }

    private readonly struct AStarKey(float f, int poly) : IComparable<AStarKey>
    {
        private readonly float _f = f;
        private readonly int _poly = poly;

        public int CompareTo(AStarKey other)
        {
            int cmp = FloatTotalOrder.Compare(_f, other._f);
            return cmp != 0 ? cmp : _poly.CompareTo(other._poly);
        }
    }
}
