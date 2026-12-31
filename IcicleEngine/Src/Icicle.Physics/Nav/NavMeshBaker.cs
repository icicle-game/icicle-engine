using System.Globalization;
using Icicle.Core;

namespace Icicle.Physics.Nav;

/// <summary>Pure managed 2.5D heightfield NavMesh baker.</summary>
public static class NavMeshBaker
{
    private const int MaxCells = 2048;

    private struct Span
    {
        public float YMin;
        public float YMax;
        public bool Walkable;

        public Span(float yMin, float yMax, bool walkable)
        {
            YMin = yMin;
            YMax = yMax;
            Walkable = walkable;
        }
    }

    private struct OpenCell
    {
        public int Gx;
        public int Gz;
        public float Y;
        public bool Eroded;
        public bool Visited;

        public OpenCell(int gx, int gz, float y)
        {
            Gx = gx;
            Gz = gz;
            Y = y;
        }
    }

    /// <summary>
    /// Bakes a 2.5D NavMesh from world-space triangles (<c>triCount * 9</c> floats).
    /// Returns <see cref="NavMesh.Empty"/> for empty or invalid geometry or parameters, and throws when the ground has too many
    /// cells to a side.
    /// </summary>
    public static NavMesh Bake(ReadOnlySpan<float> triangles, NavBakeParams parameters)
    {
        float cellSize = parameters.CellSize;
        float agentRadius = parameters.AgentRadius;
        float agentHeight = parameters.AgentHeight;
        float maxClimb = parameters.MaxClimb;
        float maxSlopeRad = parameters.MaxSlopeRad;

        if (triangles.Length == 0 ||
            triangles.Length % 9 != 0 ||
            !float.IsFinite(cellSize) ||
            cellSize <= 1e-4f ||
            !float.IsFinite(agentRadius) ||
            !float.IsFinite(agentHeight) ||
            !float.IsFinite(maxClimb) ||
            !float.IsFinite(maxSlopeRad))
        {
            return NavMesh.Empty;
        }

        int triCount = triangles.Length / 9;
        float minX = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float minZ = float.PositiveInfinity;
        float maxZ = float.NegativeInfinity;

        for (int t = 0; t < triCount; t++)
        {
            int b = t * 9;
            for (int k = 0; k < 3; k++)
            {
                float x = triangles[b + k * 3];
                float y = triangles[b + k * 3 + 1];
                float z = triangles[b + k * 3 + 2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    return NavMesh.Empty;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
            }
        }

        float width = maxX - minX;
        float depth = maxZ - minZ;
        if (!float.IsFinite(width) || !float.IsFinite(depth))
            return NavMesh.Empty;

        if (MathF.Max(width, depth) / cellSize > MaxCells)
        {
            float least = MathF.Ceiling(MathF.Max(width, depth) / MaxCells * 100f) / 100f;
            throw new IcicleError(
                IcicleErrorCodes.InvalidParams,
                string.Create(CultureInfo.InvariantCulture, $"The ground is {width:0.#} x {depth:0.#} m, and a NavMesh has at most {MaxCells} cells to a side, so its cells have to be at least {least:0.##} m. A NavBoundsVolume around the part that agents walk in allows smaller ones."),
                path: "cellSize");
        }

        // One cell around it that nobody walks on.
        minX -= cellSize;
        minZ -= cellSize;
        int nx = (int)MathF.Ceiling(width / cellSize) + 2;
        int nz = (int)MathF.Ceiling(depth / cellSize) + 2;
        int totalCells = nx * nz;
        var columns = new List<Span>?[totalCells];

        float cosMaxSlope = SimMath.Cos(maxSlopeRad);
        float mergeEps = maxClimb * 0.25f;

        // 1. Rasterize triangles into 2.5D vertical spans per XZ column.
        for (int t = 0; t < triCount; t++)
        {
            int b = t * 9;
            float ax = triangles[b], ay = triangles[b + 1], az = triangles[b + 2];
            float bx = triangles[b + 3], by = triangles[b + 4], bz = triangles[b + 5];
            float cx = triangles[b + 6], cy = triangles[b + 7], cz = triangles[b + 8];

            float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            float e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
            float nX = e1y * e2z - e1z * e2y;
            float nY = e1z * e2x - e1x * e2z;
            float nZ = e1x * e2y - e1y * e2x;
            float nLen = MathF.Sqrt(nX * nX + nY * nY + nZ * nZ);
            if (nLen < 1e-6f)
                continue;

            float ny = nY / nLen;
            bool walkable = MathF.Abs(ny) >= cosMaxSlope && ny > 0f;

            float tminX = MathF.Min(MathF.Min(ax, bx), cx);
            float tmaxX = MathF.Max(MathF.Max(ax, bx), cx);
            float tminZ = MathF.Min(MathF.Min(az, bz), cz);
            float tmaxZ = MathF.Max(MathF.Max(az, bz), cz);
            float tminY = MathF.Min(MathF.Min(ay, by), cy);
            float tmaxY = MathF.Max(MathF.Max(ay, by), cy);

            int gx0 = ClampGridIndex((tminX - minX) / cellSize, nx - 1);
            int gx1 = ClampGridIndex((tmaxX - minX) / cellSize, nx - 1);
            int gz0 = ClampGridIndex((tminZ - minZ) / cellSize, nz - 1);
            int gz1 = ClampGridIndex((tmaxZ - minZ) / cellSize, nz - 1);

            float area2 = EdgeCross(ax, az, bx, bz, cx, cz);
            if (MathF.Abs(area2) < 1e-6f)
            {
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float pz = minZ + (gz + 0.5f) * cellSize;
                    int row = gz * nx;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float px = minX + (gx + 0.5f) * cellSize;
                        float d = PointToTriXzDist(px, pz, ax, az, bx, bz, cx, cz);
                        if (d <= cellSize * 0.75f)
                        {
                            ref List<Span>? col = ref columns[row + gx];
                            col ??= new List<Span>(2);
                            InsertSpan(col, new Span(tminY, tmaxY, false), mergeEps);
                        }
                    }
                }
                continue;
            }

            float invArea = 1f / area2;
            const float baryEps = -1e-4f;
            for (int gz = gz0; gz <= gz1; gz++)
            {
                float pz = minZ + (gz + 0.5f) * cellSize;
                int row = gz * nx;
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    float px = minX + (gx + 0.5f) * cellSize;
                    float w0 = EdgeCross(bx, bz, cx, cz, px, pz) * invArea;
                    float w1 = EdgeCross(cx, cz, ax, az, px, pz) * invArea;
                    float w2 = 1f - w0 - w1;
                    if (w0 >= baryEps && w1 >= baryEps && w2 >= baryEps)
                    {
                        float y = w0 * ay + w1 * by + w2 * cy;
                        ref List<Span>? col = ref columns[row + gx];
                        col ??= new List<Span>(2);
                        InsertSpan(col, new Span(y - 0.02f, y, walkable), mergeEps);
                    }
                }
            }
        }

        // 2. Filter open walkable spans by vertical clearance (agentHeight).
        var openList = new List<OpenCell>();
        var colOpenStart = new int[totalCells];
        var colOpenEnd = new int[totalCells];

        for (int idx = 0; idx < totalCells; idx++)
        {
            List<Span>? col = columns[idx];
            int start = openList.Count;
            if (col is not null)
            {
                StableSortSpansByYMax(col);
                int gx = idx % nx;
                int gz = idx / nx;
                for (int i = 0; i < col.Count; i++)
                {
                    Span s = col[i];
                    if (!s.Walkable)
                        continue;

                    float ceiling = i + 1 < col.Count ? col[i + 1].YMin : float.PositiveInfinity;
                    if (ceiling - s.YMax >= agentHeight)
                        openList.Add(new OpenCell(gx, gz, s.YMax));
                }
            }
            colOpenStart[idx] = start;
            colOpenEnd[idx] = openList.Count;
        }

        if (openList.Count == 0)
            return NavMesh.Empty;

        OpenCell[] openCells = openList.ToArray();
        int nOpen = openCells.Length;

        int FindOpen(int gx, int gz, float y)
        {
            if ((uint)gx >= (uint)nx || (uint)gz >= (uint)nz)
                return -1;
            int cellIdx = gz * nx + gx;
            int s = colOpenStart[cellIdx];
            int e = colOpenEnd[cellIdx];
            int best = -1;
            float bestDy = maxClimb + 1e-4f;
            for (int i = s; i < e; i++)
            {
                float dy = MathF.Abs(openCells[i].Y - y);
                if (dy < bestDy)
                {
                    bestDy = dy;
                    best = i;
                }
            }
            return best;
        }

        // 3. Erode walkable cells within agentRadius of any boundary, drop-off, or obstacle.
        float rawErode = MathF.Floor(agentRadius / cellSize);
        int erodeCells = rawErode <= 0f
            ? 0
            : rawErode >= int.MaxValue / 4
                ? int.MaxValue / 4
                : (int)rawErode;

        if (erodeCells > 0)
        {
            const int infDist = int.MaxValue / 4;
            var dist = new int[nOpen];
            var prev = new int[nOpen];
            Array.Fill(dist, infDist);

            for (int i = 0; i < nOpen; i++)
            {
                int gx = openCells[i].Gx;
                int gz = openCells[i].Gz;
                float y = openCells[i].Y;
                if (FindOpen(gx - 1, gz, y) < 0 ||
                    FindOpen(gx + 1, gz, y) < 0 ||
                    FindOpen(gx, gz - 1, y) < 0 ||
                    FindOpen(gx, gz + 1, y) < 0)
                {
                    dist[i] = 0;
                }
            }

            for (int pass = 0; pass < erodeCells; pass++)
            {
                (prev, dist) = (dist, prev);
                bool changed = false;
                for (int i = 0; i < nOpen; i++)
                {
                    int cur = prev[i];
                    if (cur == 0)
                    {
                        dist[i] = 0;
                        continue;
                    }

                    int gx = openCells[i].Gx;
                    int gz = openCells[i].Gz;
                    float y = openCells[i].Y;
                    int best = cur;

                    int ni = FindOpen(gx - 1, gz, y);
                    if (ni >= 0 && prev[ni] + 1 < best) best = prev[ni] + 1;
                    ni = FindOpen(gx + 1, gz, y);
                    if (ni >= 0 && prev[ni] + 1 < best) best = prev[ni] + 1;
                    ni = FindOpen(gx, gz - 1, y);
                    if (ni >= 0 && prev[ni] + 1 < best) best = prev[ni] + 1;
                    ni = FindOpen(gx, gz + 1, y);
                    if (ni >= 0 && prev[ni] + 1 < best) best = prev[ni] + 1;

                    dist[i] = best;
                    if (best != cur)
                        changed = true;
                }

                if (!changed)
                    break;
            }

            for (int i = 0; i < nOpen; i++)
            {
                if (dist[i] < erodeCells)
                    openCells[i].Eroded = true;
            }
        }

        // 4. Greedy maximal convex quad merging over non-eroded open cells.
        var polyList = new List<NavPoly>();
        // Which polygons begin and which end at each line of the grid.
        List<int>?[] beginsX = new List<int>?[nx + 1], endsX = new List<int>?[nx + 1], beginsZ = new List<int>?[nz + 1], endsZ = new List<int>?[nz + 1];
        var bounds = new List<(int X0, int X1, int Z0, int Z1)>();
        float halfClimb = maxClimb * 0.5f;

        for (int i = 0; i < nOpen; i++)
        {
            if (openCells[i].Eroded || openCells[i].Visited)
                continue;

            int x0 = openCells[i].Gx;
            int z0 = openCells[i].Gz;
            float baseY = openCells[i].Y;

            int x1 = x0;
            while (x1 + 1 < nx)
            {
                int ni = FindOpen(x1 + 1, z0, baseY);
                if (ni >= 0 &&
                    !openCells[ni].Eroded &&
                    !openCells[ni].Visited &&
                    MathF.Abs(openCells[ni].Y - baseY) <= halfClimb)
                {
                    x1++;
                    continue;
                }
                break;
            }

            int z1 = z0;
            while (z1 + 1 < nz)
            {
                bool rowOk = true;
                for (int gx = x0; gx <= x1; gx++)
                {
                    int ni = FindOpen(gx, z1 + 1, baseY);
                    if (ni < 0 ||
                        openCells[ni].Eroded ||
                        openCells[ni].Visited ||
                        MathF.Abs(openCells[ni].Y - baseY) > halfClimb)
                    {
                        rowOk = false;
                        break;
                    }
                }
                if (!rowOk)
                    break;
                z1++;
            }

            float ySum = 0f;
            int count = 0;
            for (int gz = z0; gz <= z1; gz++)
            {
                for (int gx = x0; gx <= x1; gx++)
                {
                    int ni = FindOpen(gx, gz, baseY);
                    if (ni >= 0)
                    {
                        openCells[ni].Visited = true;
                        ySum += openCells[ni].Y;
                        count++;
                    }
                }
            }

            float pMinX = minX + x0 * cellSize;
            float pMaxX = minX + (x1 + 1) * cellSize;
            float pMinZ = minZ + z0 * cellSize;
            float pMaxZ = minZ + (z1 + 1) * cellSize;
            float avgY = count > 0 ? ySum / count : baseY;
            (beginsX[x0] ??= []).Add(polyList.Count);
            (endsX[x1 + 1] ??= []).Add(polyList.Count);
            (beginsZ[z0] ??= []).Add(polyList.Count);
            (endsZ[z1 + 1] ??= []).Add(polyList.Count);
            bounds.Add((x0, x1 + 1, z0, z1 + 1));
            polyList.Add(new NavPoly(pMinX, pMaxX, pMinZ, pMaxZ, avgY));
        }

        if (polyList.Count == 0)
            return NavMesh.Empty;

        NavPoly[] polys = polyList.ToArray();
        var portalLists = new List<NavPortal>[polys.Length];
        for (int i = 0; i < polys.Length; i++)
            portalLists[i] = [];

        // 5. Build portal adjacency graph between touching convex quads.
        float eps = cellSize * 0.05f;
        int portalCount = 0;
        var beside = new List<int>();
        for (int i = 0; i < polys.Length; i++)
        {
            NavPoly a = polys[i];
            beside.Clear();
            foreach (var line in new[] { beginsX[bounds[i].X1], endsX[bounds[i].X0], beginsZ[bounds[i].Z1], endsZ[bounds[i].Z0] })
            {
                foreach (int other in line ?? [])
                {
                    if (other > i) beside.Add(other);
                }
            }
            beside.Sort();
            foreach (int j in beside)
            {
                NavPoly b = polys[j];
                if (MathF.Abs(a.Y - b.Y) > maxClimb + 1e-4f)
                    continue;

                float portalY = 0.5f * (a.Y + b.Y);
                bool aPosX = MathF.Abs(a.MaxX - b.MinX) <= eps;
                bool bPosX = MathF.Abs(b.MaxX - a.MinX) <= eps;
                if (aPosX || bPosX)
                {
                    float zLo = MathF.Max(a.MinZ, b.MinZ);
                    float zHi = MathF.Min(a.MaxZ, b.MaxZ);
                    if (zHi - zLo > eps)
                    {
                        float x = aPosX ? a.MaxX : a.MinX;
                        float ax = x, bx = x;
                        float az = aPosX ? zLo : zHi;
                        float bz = aPosX ? zHi : zLo;
                        portalLists[i].Add(new NavPortal(j, ax, az, bx, bz, portalY));
                        portalLists[j].Add(new NavPortal(i, bx, bz, ax, az, portalY));
                        portalCount++;
                        continue;
                    }
                }

                bool aPosZ = MathF.Abs(a.MaxZ - b.MinZ) <= eps;
                bool bPosZ = MathF.Abs(b.MaxZ - a.MinZ) <= eps;
                if (aPosZ || bPosZ)
                {
                    float xLo = MathF.Max(a.MinX, b.MinX);
                    float xHi = MathF.Min(a.MaxX, b.MaxX);
                    if (xHi - xLo > eps)
                    {
                        float z = aPosZ ? a.MaxZ : a.MinZ;
                        float az = z, bz = z;
                        float ax = aPosZ ? xHi : xLo;
                        float bx = aPosZ ? xLo : xHi;
                        portalLists[i].Add(new NavPortal(j, ax, az, bx, bz, portalY));
                        portalLists[j].Add(new NavPortal(i, bx, bz, ax, az, portalY));
                        portalCount++;
                    }
                }
            }
        }

        var portals = new NavPortal[polys.Length][];
        for (int i = 0; i < polys.Length; i++)
            portals[i] = portalLists[i].Count == 0 ? [] : portalLists[i].ToArray();

        return new NavMesh(polys, portals, portalCount);
    }

    private static float EdgeCross(float ax, float az, float bx, float bz, float px, float pz) =>
        (bx - ax) * (pz - az) - (bz - az) * (px - ax);

    private static int ClampGridIndex(float value, int maxIndex)
    {
        float floored = MathF.Floor(value);
        if (floored <= 0f)
            return 0;
        if (floored >= maxIndex)
            return maxIndex;
        return (int)floored;
    }

    private static float PointToSegDist(float px, float pz, float ax, float az, float bx, float bz)
    {
        float dx = bx - ax;
        float dz = bz - az;
        float l2 = dx * dx + dz * dz;
        float t = l2 < 1e-8f ? 0f : Math.Clamp(((px - ax) * dx + (pz - az) * dz) / l2, 0f, 1f);
        float cx = ax + t * dx;
        float cz = az + t * dz;
        float ex = px - cx;
        float ez = pz - cz;
        return MathF.Sqrt(ex * ex + ez * ez);
    }

    private static float PointToTriXzDist(
        float px,
        float pz,
        float ax,
        float az,
        float bx,
        float bz,
        float cx,
        float cz) =>
        MathF.Min(
            MathF.Min(
                PointToSegDist(px, pz, ax, az, bx, bz),
                PointToSegDist(px, pz, bx, bz, cx, cz)),
            PointToSegDist(px, pz, cx, cz, ax, az));

    private static void InsertSpan(List<Span> col, Span s, float mergeEps)
    {
        for (int i = 0; i < col.Count; i++)
        {
            Span existing = col[i];
            if (s.YMin <= existing.YMax + mergeEps && s.YMax >= existing.YMin - mergeEps)
            {
                existing.YMin = MathF.Min(existing.YMin, s.YMin);
                if (s.YMax > existing.YMax)
                {
                    existing.YMax = s.YMax;
                    existing.Walkable = s.Walkable;
                }
                else if (MathF.Abs(s.YMax - existing.YMax) <= 1e-3f)
                {
                    existing.Walkable = existing.Walkable && s.Walkable;
                }
                col[i] = existing;
                return;
            }
        }
        col.Add(s);
    }

    private static void StableSortSpansByYMax(List<Span> col)
    {
        // Insertion sort preserves relative order of equal YMax spans deterministically.
        for (int i = 1; i < col.Count; i++)
        {
            Span key = col[i];
            int j = i - 1;
            while (j >= 0 && FloatTotalOrder.Compare(col[j].YMax, key.YMax) > 0)
            {
                col[j + 1] = col[j];
                j--;
            }
            col[j + 1] = key;
        }
    }
}
