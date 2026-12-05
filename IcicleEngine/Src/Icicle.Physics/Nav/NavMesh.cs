using System.Numerics;

namespace Icicle.Physics.Nav;

/// <summary>Reusable A* and funnel scratch buffers eliminating per-query heap allocations.</summary>
public sealed class NavQueryScratch
{
    internal float[] GScore = [];
    internal int[] CameFromPoly = [];
    internal NavPortal[] CameFromPortal = [];
    internal int[] ScoreStamp = [];
    internal int[] ClosedStamp = [];
    internal int CurrentStamp;
    internal readonly PriorityQueue<int, NavAStarKey> Open = new();
    internal readonly List<NavPortal> Corridor = [];
    internal Vector3[] LeftPts = [];
    internal Vector3[] RightPts = [];
    internal readonly List<Vector3> FunnelResult = [];

    internal int BeginSearch(int polyCount)
    {
        if (GScore.Length < polyCount)
        {
            var cap = Math.Max(polyCount, GScore.Length * 2);
            GScore = new float[cap];
            CameFromPoly = new int[cap];
            CameFromPortal = new NavPortal[cap];
            ScoreStamp = new int[cap];
            ClosedStamp = new int[cap];
            CurrentStamp = 0;
        }
        if (CurrentStamp == int.MaxValue)
        {
            Array.Clear(ScoreStamp, 0, polyCount);
            Array.Clear(ClosedStamp, 0, polyCount);
            CurrentStamp = 0;
        }
        CurrentStamp++;
        Open.Clear();
        Corridor.Clear();
        return CurrentStamp;
    }

    internal void EnsureFunnelCapacity(int count)
    {
        if (LeftPts.Length < count)
        {
            var cap = Math.Max(count, LeftPts.Length * 2);
            LeftPts = new Vector3[cap];
            RightPts = new Vector3[cap];
        }
        FunnelResult.Clear();
    }
}

internal readonly struct NavAStarKey(float f, int poly) : IComparable<NavAStarKey>
{
    private readonly float _f = f;
    private readonly int _poly = poly;

    public int CompareTo(NavAStarKey other)
    {
        int cmp = FloatTotalOrder.Compare(_f, other._f);
        return cmp != 0 ? cmp : _poly.CompareTo(other._poly);
    }
}

/// <summary>Immutable baked 2.5D NavMesh supporting grid-indexed nearest-point projection and reusable-scratch pathfinding.</summary>
public sealed class NavMesh
{
    private const int GridThreshold = 16;
    private const int MaxGridDim = 64;

    public static NavMesh Empty { get; } = new([], [], 0);

    [ThreadStatic]
    private static NavQueryScratch? t_scratch;

    private readonly NavPoly[] _polys;
    private readonly float[] _centerX;
    private readonly float[] _centerZ;
    private readonly NavPortal[][] _portals;

    // Optional uniform 2D XZ CSR grid index for fast exact NearestPoint queries.
    private readonly float _gridMinX;
    private readonly float _gridMinZ;
    private readonly float _cellSize;
    private readonly float _invCellSize;
    private readonly int _gridW;
    private readonly int _gridH;
    private readonly int[]? _cellStarts;
    private readonly int[]? _cellPolys;

    internal NavMesh(NavPoly[] polys, NavPortal[][] portals, int portalCount)
    {
        _polys = polys;
        _portals = portals;
        _centerX = new float[polys.Length];
        _centerZ = new float[polys.Length];

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        for (int i = 0; i < polys.Length; i++)
        {
            var p = polys[i];
            _centerX[i] = 0.5f * (p.MinX + p.MaxX);
            _centerZ[i] = 0.5f * (p.MinZ + p.MaxZ);
            if (p.MinX < minX) minX = p.MinX;
            if (p.MaxX > maxX) maxX = p.MaxX;
            if (p.MinZ < minZ) minZ = p.MinZ;
            if (p.MaxZ > maxZ) maxZ = p.MaxZ;
        }

        if (polys.Length >= GridThreshold)
        {
            float spanX = maxX - minX;
            float spanZ = maxZ - minZ;
            float maxSpan = MathF.Max(spanX, spanZ);
            if (maxSpan > 1e-4f)
            {
                int target = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(polys.Length)), 4, MaxGridDim);
                float cellSize = maxSpan / target;
                float invCellSize = 1f / cellSize;
                int gw = Math.Clamp((int)MathF.Floor(spanX * invCellSize) + 1, 1, MaxGridDim);
                int gh = Math.Clamp((int)MathF.Floor(spanZ * invCellSize) + 1, 1, MaxGridDim);
                int cellCount = gw * gh;
                var counts = new int[cellCount];

                for (int i = 0; i < polys.Length; i++)
                {
                    var p = polys[i];
                    int x0 = Math.Clamp((int)MathF.Floor((p.MinX - minX) * invCellSize), 0, gw - 1);
                    int x1 = Math.Clamp((int)MathF.Floor((p.MaxX - minX) * invCellSize), 0, gw - 1);
                    int z0 = Math.Clamp((int)MathF.Floor((p.MinZ - minZ) * invCellSize), 0, gh - 1);
                    int z1 = Math.Clamp((int)MathF.Floor((p.MaxZ - minZ) * invCellSize), 0, gh - 1);
                    for (int gz = z0; gz <= z1; gz++)
                    {
                        int rowBase = gz * gw;
                        for (int gx = x0; gx <= x1; gx++) counts[rowBase + gx]++;
                    }
                }

                var starts = new int[cellCount + 1];
                for (int c = 0; c < cellCount; c++) starts[c + 1] = starts[c] + counts[c];
                var cellPolys = new int[starts[cellCount]];
                Array.Copy(starts, counts, cellCount);

                for (int i = 0; i < polys.Length; i++)
                {
                    var p = polys[i];
                    int x0 = Math.Clamp((int)MathF.Floor((p.MinX - minX) * invCellSize), 0, gw - 1);
                    int x1 = Math.Clamp((int)MathF.Floor((p.MaxX - minX) * invCellSize), 0, gw - 1);
                    int z0 = Math.Clamp((int)MathF.Floor((p.MinZ - minZ) * invCellSize), 0, gh - 1);
                    int z1 = Math.Clamp((int)MathF.Floor((p.MaxZ - minZ) * invCellSize), 0, gh - 1);
                    for (int gz = z0; gz <= z1; gz++)
                    {
                        int rowBase = gz * gw;
                        for (int gx = x0; gx <= x1; gx++) cellPolys[counts[rowBase + gx]++] = i;
                    }
                }

                _gridMinX = minX;
                _gridMinZ = minZ;
                _cellSize = cellSize;
                _invCellSize = invCellSize;
                _gridW = gw;
                _gridH = gh;
                _cellStarts = starts;
                _cellPolys = cellPolys;
            }
        }

        Polys = Array.AsReadOnly(polys);
        PortalCount = portalCount;
    }

    /// <summary>Walkable axis-aligned polygon rectangles in deterministic bake order.</summary>
    public IReadOnlyList<NavPoly> Polys { get; }

    /// <summary>Total number of undirected portals connecting adjacent polygons.</summary>
    public int PortalCount { get; }

    /// <summary>Projects a world-space point onto the nearest walkable polygon (exact lowest-index tie-break).</summary>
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

        if (_cellStarts is null || _cellPolys is null)
        {
            for (int idx = 0; idx < _polys.Length; idx++)
            {
                TestPoly(idx, x, y, z, ref hasBest, ref bestIdx, ref bestX, ref bestY, ref bestZ, ref bestD2);
            }
            return new NavNearestResult(bestX, bestY, bestZ, bestIdx);
        }

        int cx0 = Math.Clamp((int)MathF.Floor((x - _gridMinX) * _invCellSize), 0, _gridW - 1);
        int cz0 = Math.Clamp((int)MathF.Floor((z - _gridMinZ) * _invCellSize), 0, _gridH - 1);
        int maxRing = Math.Max(Math.Max(cx0, _gridW - 1 - cx0), Math.Max(cz0, _gridH - 1 - cz0));

        for (int ring = 0; ring <= maxRing; ring++)
        {
            if (hasBest && ring > 0)
            {
                float minD2 = float.PositiveInfinity;
                int leftCell = cx0 - ring;
                if (leftCell >= 0)
                {
                    float d = MathF.Max(0f, x - (_gridMinX + (leftCell + 1) * _cellSize));
                    float d2 = d * d;
                    if (d2 < minD2) minD2 = d2;
                }
                int rightCell = cx0 + ring;
                if (rightCell < _gridW)
                {
                    float d = MathF.Max(0f, (_gridMinX + rightCell * _cellSize) - x);
                    float d2 = d * d;
                    if (d2 < minD2) minD2 = d2;
                }
                int botCell = cz0 - ring;
                if (botCell >= 0)
                {
                    float d = MathF.Max(0f, z - (_gridMinZ + (botCell + 1) * _cellSize));
                    float d2 = d * d;
                    if (d2 < minD2) minD2 = d2;
                }
                int topCell = cz0 + ring;
                if (topCell < _gridH)
                {
                    float d = MathF.Max(0f, (_gridMinZ + topCell * _cellSize) - z);
                    float d2 = d * d;
                    if (d2 < minD2) minD2 = d2;
                }
                // Strict '>' preserves exact lowest-index tie-breaking when distances match.
                if (minD2 > bestD2) break;
            }

            int xMin = Math.Max(0, cx0 - ring);
            int xMax = Math.Min(_gridW - 1, cx0 + ring);
            int zMin = Math.Max(0, cz0 - ring);
            int zMax = Math.Min(_gridH - 1, cz0 + ring);

            for (int gz = zMin; gz <= zMax; gz++)
            {
                bool onZEdge = gz == cz0 - ring || gz == cz0 + ring;
                int rowBase = gz * _gridW;
                if (onZEdge || ring == 0)
                {
                    for (int gx = xMin; gx <= xMax; gx++)
                    {
                        ScanCell(rowBase + gx, x, y, z, ref hasBest, ref bestIdx, ref bestX, ref bestY, ref bestZ, ref bestD2);
                    }
                }
                else
                {
                    if (cx0 - ring >= 0)
                        ScanCell(rowBase + (cx0 - ring), x, y, z, ref hasBest, ref bestIdx, ref bestX, ref bestY, ref bestZ, ref bestD2);
                    if (cx0 + ring < _gridW)
                        ScanCell(rowBase + (cx0 + ring), x, y, z, ref hasBest, ref bestIdx, ref bestX, ref bestY, ref bestZ, ref bestD2);
                }
            }
        }

        return new NavNearestResult(bestX, bestY, bestZ, bestIdx);
    }

    private void ScanCell(
        int cell,
        float x,
        float y,
        float z,
        ref bool hasBest,
        ref int bestIdx,
        ref float bestX,
        ref float bestY,
        ref float bestZ,
        ref float bestD2)
    {
        int start = _cellStarts![cell];
        int end = _cellStarts[cell + 1];
        var cellPolys = _cellPolys!;
        for (int k = start; k < end; k++)
        {
            TestPoly(cellPolys[k], x, y, z, ref hasBest, ref bestIdx, ref bestX, ref bestY, ref bestZ, ref bestD2);
        }
    }

    private void TestPoly(
        int idx,
        float x,
        float y,
        float z,
        ref bool hasBest,
        ref int bestIdx,
        ref float bestX,
        ref float bestY,
        ref float bestZ,
        ref float bestD2)
    {
        NavPoly p = _polys[idx];
        float cx = Math.Clamp(x, p.MinX, p.MaxX);
        float cz = Math.Clamp(z, p.MinZ, p.MaxZ);
        float dx = x - cx;
        float dy = y - p.Y;
        float dz = z - cz;
        float d2 = dx * dx + dz * dz + dy * dy * 2f;
        if (!hasBest || d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
        {
            hasBest = true;
            bestIdx = idx;
            bestX = cx;
            bestY = p.Y;
            bestZ = cz;
            bestD2 = d2;
        }
    }

    /// <summary>Computes a smoothed 3D path from start to goal, capped at <paramref name="maxPoints"/>.</summary>
    public Vector3[] FindPath(
        float sx,
        float sy,
        float sz,
        float gx,
        float gy,
        float gz,
        int maxPoints = 512) =>
        FindPath(sx, sy, sz, gx, gy, gz, maxPoints, t_scratch ??= new NavQueryScratch());

    /// <summary>Computes a smoothed 3D path reusing caller-provided <paramref name="scratch"/> buffers.</summary>
    public Vector3[] FindPath(
        float sx,
        float sy,
        float sz,
        float gx,
        float gy,
        float gz,
        int maxPoints,
        NavQueryScratch? scratch)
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

        var sc = scratch ?? (t_scratch ??= new NavQueryScratch());
        int stamp = sc.BeginSearch(_polys.Length);
        var gScore = sc.GScore;
        var cameFromPoly = sc.CameFromPoly;
        var cameFromPortal = sc.CameFromPortal;
        var scoreStamp = sc.ScoreStamp;
        var closedStamp = sc.ClosedStamp;
        var open = sc.Open;

        float Heuristic(int p)
        {
            float dx = _centerX[p] - goal.X;
            float dy = _polys[p].Y - goal.Y;
            float dz = _centerZ[p] - goal.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        gScore[start.PolyIndex] = 0f;
        scoreStamp[start.PolyIndex] = stamp;
        cameFromPoly[start.PolyIndex] = -1;
        open.Enqueue(start.PolyIndex, new NavAStarKey(Heuristic(start.PolyIndex), start.PolyIndex));

        bool found = false;
        while (open.TryDequeue(out int cur, out _))
        {
            if (cur == goal.PolyIndex)
            {
                found = true;
                break;
            }
            if (closedStamp[cur] == stamp)
                continue;
            closedStamp[cur] = stamp;

            float curCx = _centerX[cur];
            float curY = _polys[cur].Y;
            float curCz = _centerZ[cur];
            float curG = gScore[cur];

            NavPortal[] curPortals = _portals[cur];
            for (int pi = 0; pi < curPortals.Length; pi++)
            {
                NavPortal portal = curPortals[pi];
                int next = portal.To;
                if (closedStamp[next] == stamp)
                    continue;

                float dx = _centerX[next] - curCx;
                float dy = _polys[next].Y - curY;
                float dz = _centerZ[next] - curCz;
                float tentative = curG + MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                float prevG = scoreStamp[next] == stamp ? gScore[next] : float.PositiveInfinity;
                if (tentative < prevG)
                {
                    gScore[next] = tentative;
                    scoreStamp[next] = stamp;
                    cameFromPoly[next] = cur;
                    cameFromPortal[next] = portal;
                    open.Enqueue(next, new NavAStarKey(tentative + Heuristic(next), next));
                }
            }
        }

        if (!found)
            return [];

        var corridor = sc.Corridor;
        for (int cur = goal.PolyIndex; scoreStamp[cur] == stamp && cameFromPoly[cur] >= 0; cur = cameFromPoly[cur])
            corridor.Add(cameFromPortal[cur]);
        corridor.Reverse();

        return PullFunnel(
            new Vector3(start.X, start.Y, start.Z),
            new Vector3(goal.X, goal.Y, goal.Z),
            corridor,
            maxPoints,
            sc);
    }

    private static Vector3[] PullFunnel(Vector3 start, Vector3 goal, List<NavPortal> portals, int maxPoints, NavQueryScratch sc)
    {
        int count = portals.Count + 2;
        sc.EnsureFunnelCapacity(count);
        var leftPts = sc.LeftPts;
        var rightPts = sc.RightPts;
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

        var result = sc.FunnelResult;
        result.Add(start);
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
}
