using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Icicle.Importers;

/// <summary>Descriptor for a single meshlet slice within <see cref="MeshletBuildResult"/>.</summary>
public readonly record struct Meshlet(uint VertexOffset, uint TriangleOffset, uint VertexCount, uint TriangleCount);

/// <summary>Packed meshlet descriptors, mesh-local vertex indices, and per-meshlet byte triangle indices.</summary>
public sealed record MeshletBuildResult(Meshlet[] Meshlets, uint[] Vertices, byte[] Triangles);

/// <summary>Tight bounding sphere and backface-culling normal cone for a meshlet.</summary>
public readonly record struct MeshletBounds(
    Vector3 Center,
    float Radius,
    Vector3 ConeApex,
    Vector3 ConeAxis,
    float ConeCutoff);

/// <summary>
/// Pure managed implementations of the five mesh processing kernels used for cluster DAG baking:
/// position remapping, flexible meshlet building, meshlet bounds, bounding-sphere merging, and
/// Garland-Heckbert QEM half-edge simplification with vertex/border locking.
/// </summary>
public static class MeshOptimizer
{
    private const double RegularizeWeight = 1e-4;
    private const int MaxRetainedSimplifyTriangles = 32768;
    private const int MaxRetainedSimplifyVertices = 16384;
    private const int MaxRetainedAdjCapacity = 256;
    private const int MaxSimplifyAttributes = 32;

    [ThreadStatic]
    private static SimplifyScratch? t_simplifyScratch;

    private static readonly double[] RitterAxes =
    [
        1.0, 0.0, 0.0,
        0.0, 1.0, 0.0,
        0.0, 0.0, 1.0,
        0.57735026918962576, 0.57735026918962576, 0.57735026918962576,
        0.57735026918962576, 0.57735026918962576, -0.57735026918962576,
        0.57735026918962576, -0.57735026918962576, 0.57735026918962576,
        -0.57735026918962576, 0.57735026918962576, 0.57735026918962576,
    ];

    /// <summary>
    /// Maps each vertex index to the earliest vertex index sharing the exact same 3D position
    /// (treating <c>-0.0f</c> as <c>+0.0f</c>).
    /// </summary>
    public static uint[] GeneratePositionRemap(ReadOnlySpan<float> positions, int vertexCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        if (positions.Length < (long)vertexCount * 3L)
            throw new ArgumentException($"positions length ({positions.Length}) is shorter than {vertexCount * 3L}.", nameof(positions));
        if (vertexCount == 0)
            return [];

        int rowLen = checked(vertexCount * 3);
        int[] rows = ArrayPool<int>.Shared.Rent(rowLen);
        uint[] ids = ArrayPool<uint>.Shared.Rent(vertexCount);
        uint[] first = ArrayPool<uint>.Shared.Rent(vertexCount);
        try
        {
            for (int i = 0; i < rowLen; i++)
                rows[i] = RowIds.CanonicalFloatBits(positions[i]);

            RowIds.Compute(rows.AsSpan(0, rowLen), 3, ids.AsSpan(0, vertexCount), first.AsSpan(0, vertexCount));
            uint[] remap = new uint[vertexCount];
            for (int i = 0; i < vertexCount; i++)
                remap[i] = first[ids[i]];
            return remap;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rows);
            ArrayPool<uint>.Shared.Return(ids);
            ArrayPool<uint>.Shared.Return(first);
        }
    }

    /// <summary>
    /// Computes a tight enclosing sphere for <paramref name="count"/> input spheres using multi-axis
    /// Ritter initialization, iterative expansion, and a strict float32 containment pass.
    /// When <paramref name="radii"/> is empty, input points have radius 0.
    /// </summary>
    public static (float Cx, float Cy, float Cz, float Radius) ComputeSphereBounds(
        ReadOnlySpan<float> centers,
        ReadOnlySpan<float> radii,
        int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (centers.Length < (long)count * 3L)
            throw new ArgumentException($"centers length ({centers.Length}) is shorter than {count * 3L}.", nameof(centers));
        if (!radii.IsEmpty && radii.Length < count)
            throw new ArgumentException($"radii length ({radii.Length}) is shorter than {count}.", nameof(radii));
        if (count == 0)
            return (0f, 0f, 0f, 0f);

        bool hasRadii = !radii.IsEmpty;
        for (int i = 0; i < count; i++)
        {
            if (!float.IsFinite(centers[i * 3]) || !float.IsFinite(centers[i * 3 + 1]) || !float.IsFinite(centers[i * 3 + 2]))
                throw new InvalidDataException($"sphere center {i} contains a non-finite coordinate");
            if (hasRadii && !float.IsFinite(radii[i]))
                throw new InvalidDataException($"sphere radius {i} is not finite");
        }

        if (count == 1)
            return (centers[0], centers[1], centers[2], hasRadii ? MathF.Max(0f, radii[0]) : 0f);

        int axisCount = RitterAxes.Length / 3;
        Span<int> minIdx = stackalloc int[axisCount];
        Span<int> maxIdx = stackalloc int[axisCount];
        Span<double> minProj = stackalloc double[axisCount];
        Span<double> maxProj = stackalloc double[axisCount];
        for (int a = 0; a < axisCount; a++)
        {
            minProj[a] = double.PositiveInfinity;
            maxProj[a] = double.NegativeInfinity;
        }

        for (int i = 0; i < count; i++)
        {
            double x = centers[i * 3], y = centers[i * 3 + 1], z = centers[i * 3 + 2];
            double r = hasRadii ? Math.Max(0.0, radii[i]) : 0.0;
            for (int a = 0; a < axisCount; a++)
            {
                double proj = x * RitterAxes[a * 3] + y * RitterAxes[a * 3 + 1] + z * RitterAxes[a * 3 + 2];
                if (proj - r < minProj[a]) { minProj[a] = proj - r; minIdx[a] = i; }
                if (proj + r > maxProj[a]) { maxProj[a] = proj + r; maxIdx[a] = i; }
            }
        }

        int bestA = 0, bestB = 0;
        double bestSpan = -1.0;
        for (int a = 0; a < axisCount; a++)
        {
            int ia = minIdx[a], ib = maxIdx[a];
            double dx = (double)centers[ib * 3] - centers[ia * 3];
            double dy = (double)centers[ib * 3 + 1] - centers[ia * 3 + 1];
            double dz = (double)centers[ib * 3 + 2] - centers[ia * 3 + 2];
            double ra = hasRadii ? Math.Max(0.0, radii[ia]) : 0.0;
            double rb = hasRadii ? Math.Max(0.0, radii[ib]) : 0.0;
            double span = Math.Sqrt(dx * dx + dy * dy + dz * dz) + ra + rb;
            if (span > bestSpan)
            {
                bestSpan = span;
                bestA = ia;
                bestB = ib;
            }
        }

        double ax = centers[bestA * 3], ay = centers[bestA * 3 + 1], az = centers[bestA * 3 + 2];
        double bx = centers[bestB * 3], by = centers[bestB * 3 + 1], bz = centers[bestB * 3 + 2];
        double r0 = hasRadii ? Math.Max(0.0, radii[bestA]) : 0.0;
        double r1 = hasRadii ? Math.Max(0.0, radii[bestB]) : 0.0;
        double abx = bx - ax, aby = by - ay, abz = bz - az;
        double dist = Math.Sqrt(abx * abx + aby * aby + abz * abz);

        double cx, cy, cz, rad;
        if (dist + r1 <= r0)
        {
            cx = ax; cy = ay; cz = az; rad = r0;
        }
        else if (dist + r0 <= r1)
        {
            cx = bx; cy = by; cz = bz; rad = r1;
        }
        else
        {
            rad = (dist + r0 + r1) * 0.5;
            double k = dist > 0.0 ? (rad - r0) / dist : 0.0;
            cx = ax + abx * k;
            cy = ay + aby * k;
            cz = az + abz * k;
        }

        for (int i = 0; i < count; i++)
        {
            double px = centers[i * 3], py = centers[i * 3 + 1], pz = centers[i * 3 + 2];
            double ri = hasRadii ? Math.Max(0.0, radii[i]) : 0.0;
            double dx = px - cx, dy = py - cy, dz = pz - cz;
            double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (d + ri <= rad)
                continue;
            if (d == 0.0 || ri >= d + rad)
            {
                cx = px; cy = py; cz = pz; rad = ri;
            }
            else
            {
                double newRad = (rad + d + ri) * 0.5;
                double k = (newRad - rad) / d;
                cx += dx * k;
                cy += dy * k;
                cz += dz * k;
                rad = newRad;
            }
        }

        float fcx = (float)cx, fcy = (float)cy, fcz = (float)cz;
        float frad = (float)rad;
        for (int i = 0; i < count; i++)
        {
            double dx = (double)centers[i * 3] - fcx;
            double dy = (double)centers[i * 3 + 1] - fcy;
            double dz = (double)centers[i * 3 + 2] - fcz;
            double ri = hasRadii ? Math.Max(0.0, radii[i]) : 0.0;
            double need = Math.Sqrt(dx * dx + dy * dy + dz * dz) + ri;
            if (frad < need)
            {
                frad = (float)need;
                if (frad < need)
                    frad = MathF.BitIncrement(frad);
            }
        }

        return (fcx, fcy, fcz, frad);
    }

    /// <summary>Partitions an indexed triangle mesh into spatially and angularly coherent meshlets.</summary>
    public static MeshletBuildResult BuildMeshletsFlex(
        ReadOnlySpan<uint> indices,
        ReadOnlySpan<float> positions,
        int vertexCount,
        int maxVertices,
        int minTriangles,
        int maxTriangles,
        float coneWeight,
        float splitFactor)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("indices length must be a multiple of 3.", nameof(indices));
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        if (positions.Length < (long)vertexCount * 3L)
            throw new ArgumentException($"positions length ({positions.Length}) is shorter than {vertexCount * 3L}.", nameof(positions));
        if (maxVertices is < 3 or > 256)
            throw new ArgumentOutOfRangeException(nameof(maxVertices), "maxVertices must be in [3, 256].");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTriangles);
        if (minTriangles < 1 || minTriangles > maxTriangles)
            throw new ArgumentOutOfRangeException(nameof(minTriangles), "minTriangles must be in [1, maxTriangles].");
        if (!float.IsFinite(coneWeight) || coneWeight < 0f)
            throw new ArgumentOutOfRangeException(nameof(coneWeight), "coneWeight must be finite and non-negative.");
        if (!float.IsFinite(splitFactor) || splitFactor < 0f)
            throw new ArgumentOutOfRangeException(nameof(splitFactor), "splitFactor must be finite and non-negative.");

        if (indices.Length == 0)
            return new MeshletBuildResult([], [], []);

        ValidateMeshIndicesAndPositions(indices, positions, vertexCount);

        int triCount = indices.Length / 3;
        int[] liveTriangles = ArrayPool<int>.Shared.Rent(vertexCount);
        int[] offsets = ArrayPool<int>.Shared.Rent(vertexCount + 1);
        int[]? adjTris = null;
        int[] cursor = ArrayPool<int>.Shared.Rent(vertexCount);
        double[] triCenter = ArrayPool<double>.Shared.Rent(triCount * 3);
        double[] triNormal = ArrayPool<double>.Shared.Rent(triCount * 3);
        ulong[] mortonKeys = ArrayPool<ulong>.Shared.Rent(triCount);
        int[] seedOrder = ArrayPool<int>.Shared.Rent(triCount);
        int[] seedPos = ArrayPool<int>.Shared.Rent(triCount);
        int[] prevAlive = ArrayPool<int>.Shared.Rent(triCount);
        int[] nextAlive = ArrayPool<int>.Shared.Rent(triCount);
        short[] used = ArrayPool<short>.Shared.Rent(vertexCount);
        bool[] emitted = ArrayPool<bool>.Shared.Rent(triCount);
        int[] candStamp = ArrayPool<int>.Shared.Rent(triCount);
        uint[] localVerts = ArrayPool<uint>.Shared.Rent(maxVertices);
        try
        {
            Array.Clear(liveTriangles, 0, vertexCount);
            for (int t = 0; t < triCount; t++)
            {
                uint a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                liveTriangles[a]++;
                if (b != a) liveTriangles[b]++;
                if (c != a && c != b) liveTriangles[c]++;
            }

            offsets[0] = 0;
            for (int v = 0; v < vertexCount; v++)
                offsets[v + 1] = offsets[v] + liveTriangles[v];

            adjTris = ArrayPool<int>.Shared.Rent(offsets[vertexCount]);
            Array.Clear(cursor, 0, vertexCount);
            for (int t = 0; t < triCount; t++)
            {
                uint a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                adjTris[offsets[a] + cursor[a]++] = t;
                if (b != a) adjTris[offsets[b] + cursor[b]++] = t;
                if (c != a && c != b) adjTris[offsets[c] + cursor[c]++] = t;
            }

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            double totalArea = 0.0;

            for (int t = 0; t < triCount; t++)
            {
                int ia = (int)indices[t * 3] * 3;
                int ib = (int)indices[t * 3 + 1] * 3;
                int ic = (int)indices[t * 3 + 2] * 3;
                double ax = positions[ia], ay = positions[ia + 1], az = positions[ia + 2];
                double bx = positions[ib], by = positions[ib + 1], bz = positions[ib + 2];
                double cx = positions[ic], cy = positions[ic + 1], cz = positions[ic + 2];
                double mx = (ax + bx + cx) * (1.0 / 3.0);
                double my = (ay + by + cy) * (1.0 / 3.0);
                double mz = (az + bz + cz) * (1.0 / 3.0);
                triCenter[t * 3] = mx; triCenter[t * 3 + 1] = my; triCenter[t * 3 + 2] = mz;
                if (mx < minX) minX = mx; if (mx > maxX) maxX = mx;
                if (my < minY) minY = my; if (my > maxY) maxY = my;
                if (mz < minZ) minZ = mz; if (mz > maxZ) maxZ = mz;

                double abx = bx - ax, aby = by - ay, abz = bz - az;
                double acx = cx - ax, acy = cy - ay, acz = cz - az;
                double nx = aby * acz - abz * acy;
                double ny = abz * acx - abx * acz;
                double nz = abx * acy - aby * acx;
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 0.0)
                {
                    totalArea += 0.5 * len;
                    triNormal[t * 3] = nx / len;
                    triNormal[t * 3 + 1] = ny / len;
                    triNormal[t * 3 + 2] = nz / len;
                }
                else
                {
                    triNormal[t * 3] = 0.0;
                    triNormal[t * 3 + 1] = 0.0;
                    triNormal[t * 3 + 2] = 0.0;
                }
            }

            double extX = Math.Max(maxX - minX, 1e-6);
            double extY = Math.Max(maxY - minY, 1e-6);
            double extZ = Math.Max(maxZ - minZ, 1e-6);
            for (int t = 0; t < triCount; t++)
            {
                uint code = Morton30(
                    (triCenter[t * 3] - minX) / extX,
                    (triCenter[t * 3 + 1] - minY) / extY,
                    (triCenter[t * 3 + 2] - minZ) / extZ);
                mortonKeys[t] = ((ulong)code << 32) | (uint)t;
            }
            Array.Sort(mortonKeys, 0, triCount);
            for (int i = 0; i < triCount; i++)
            {
                int t = (int)mortonKeys[i];
                seedOrder[i] = t;
                seedPos[t] = i;
                prevAlive[i] = i - 1;
                nextAlive[i] = i + 1 < triCount ? i + 1 : -1;
            }
            int firstAlive = 0;
            const int FallbackWindow = 64;

            double avgArea = totalArea > 0.0 ? totalArea / triCount : 1e-6;
            double expectedRadius = Math.Max(Math.Sqrt(avgArea * maxTriangles) * 0.5, 1e-6);
            double cw = Math.Min(coneWeight, 1.0);
            double splitDist = splitFactor > 0f ? expectedRadius * splitFactor : double.PositiveInfinity;
            double splitDistSq = double.IsInfinity(splitDist) ? double.PositiveInfinity : splitDist * splitDist;

            Array.Fill(used, (short)-1, 0, vertexCount);
            Array.Clear(emitted, 0, triCount);
            Array.Clear(candStamp, 0, triCount);

            var meshlets = new List<Meshlet>(triCount / Math.Max(1, minTriangles) + 1);
            var outVertices = new List<uint>((int)Math.Min((long)indices.Length, (long)vertexCount * 2L + 16L));
            var outTriangles = new byte[indices.Length];
            int triWritePos = 0;

            var candidates = new List<int>(maxTriangles * 4);
            var boundaryVerts = new List<uint>(maxVertices);
            int meshletStamp = 0;
            int remaining = triCount;
            int lastEmittedPos = -1;
            double lastCx = 0.0, lastCy = 0.0, lastCz = 0.0;

            while (remaining > 0)
            {
                int seed = -1;
                int bestLive = int.MaxValue;
                double bestSeedDist = double.PositiveInfinity;
                for (int i = 0; i < boundaryVerts.Count; i++)
                {
                    uint v = boundaryVerts[i];
                    int live = liveTriangles[v];
                    if (live <= 0)
                        continue;
                    int start = offsets[v], end = offsets[v + 1];
                    for (int j = start; j < end; j++)
                    {
                        int t = adjTris[j];
                        if (emitted[t])
                            continue;
                        double dx = triCenter[t * 3] - lastCx;
                        double dy = triCenter[t * 3 + 1] - lastCy;
                        double dz = triCenter[t * 3 + 2] - lastCz;
                        double d = dx * dx + dy * dy + dz * dz;
                        if (live < bestLive || (live == bestLive && (d < bestSeedDist || (d == bestSeedDist && t < seed))))
                        {
                            bestLive = live;
                            bestSeedDist = d;
                            seed = t;
                        }
                    }
                }

                if (seed < 0)
                    seed = seedOrder[firstAlive];

                meshletStamp++;
                int vCount = 0;
                int tCount = 0;
                uint vOffset = (uint)outVertices.Count;
                uint tOffset = (uint)triWritePos;
                double sumCx = 0.0, sumCy = 0.0, sumCz = 0.0;
                double sumNx = 0.0, sumNy = 0.0, sumNz = 0.0;
                candidates.Clear();

                void EmitTriangle(int t, ReadOnlySpan<uint> idxSpan)
                {
                    emitted[t] = true;
                    remaining--;
                    int sp = seedPos[t];
                    int prev = prevAlive[sp];
                    int next = nextAlive[sp];
                    if (prev >= 0) nextAlive[prev] = next; else firstAlive = next;
                    if (next >= 0) prevAlive[next] = prev;
                    lastEmittedPos = sp;
                    uint i0 = idxSpan[t * 3], i1 = idxSpan[t * 3 + 1], i2 = idxSpan[t * 3 + 2];

                    byte AddVert(uint v)
                    {
                        short slot = used[v];
                        if (slot < 0)
                        {
                            slot = (short)vCount;
                            used[v] = slot;
                            localVerts[vCount++] = v;
                            outVertices.Add(v);
                            int aStart = offsets[v], aEnd = offsets[v + 1];
                            for (int k = aStart; k < aEnd; k++)
                            {
                                int nt = adjTris[k];
                                if (!emitted[nt] && candStamp[nt] != meshletStamp)
                                {
                                    candStamp[nt] = meshletStamp;
                                    candidates.Add(nt);
                                }
                            }
                        }
                        return (byte)slot;
                    }

                    outTriangles[triWritePos++] = AddVert(i0);
                    outTriangles[triWritePos++] = AddVert(i1);
                    outTriangles[triWritePos++] = AddVert(i2);
                    liveTriangles[i0]--;
                    if (i1 != i0) liveTriangles[i1]--;
                    if (i2 != i0 && i2 != i1) liveTriangles[i2]--;

                    sumCx += triCenter[t * 3]; sumCy += triCenter[t * 3 + 1]; sumCz += triCenter[t * 3 + 2];
                    sumNx += triNormal[t * 3]; sumNy += triNormal[t * 3 + 1]; sumNz += triNormal[t * 3 + 2];
                    tCount++;
                }

                EmitTriangle(seed, indices);

                while (tCount < maxTriangles)
                {
                    double invT = 1.0 / tCount;
                    double avgCx = sumCx * invT, avgCy = sumCy * invT, avgCz = sumCz * invT;
                    double nLen = Math.Sqrt(sumNx * sumNx + sumNy * sumNy + sumNz * sumNz);
                    double ax = nLen > 0.0 ? sumNx / nLen : 0.0;
                    double ay = nLen > 0.0 ? sumNy / nLen : 0.0;
                    double az = nLen > 0.0 ? sumNz / nLen : 0.0;
                    bool checkSplit = splitFactor > 0f && tCount >= minTriangles;

                    int bestTri = -1;
                    int bestExtra = int.MaxValue;
                    double bestScore = double.PositiveInfinity;

                    for (int ci = candidates.Count - 1; ci >= 0; ci--)
                    {
                        int t = candidates[ci];
                        if (emitted[t])
                        {
                            candidates[ci] = candidates[^1];
                            candidates.RemoveAt(candidates.Count - 1);
                            continue;
                        }

                        uint a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                        int extra = 0;
                        if (used[a] < 0) extra++;
                        if (b != a && used[b] < 0) extra++;
                        if (c != a && c != b && used[c] < 0) extra++;
                        if (vCount + extra > maxVertices)
                            continue;

                        double dx = triCenter[t * 3] - avgCx;
                        double dy = triCenter[t * 3 + 1] - avgCy;
                        double dz = triCenter[t * 3 + 2] - avgCz;
                        double distSq = dx * dx + dy * dy + dz * dz;
                        if (checkSplit && distSq > splitDistSq)
                            continue;

                        // Prioritize zero-extra triangles (free hole fills), then meshoptimizer cone/distance score.
                        int extraBucket = extra == 0 ? 0 : 1;
                        double spread = triNormal[t * 3] * ax + triNormal[t * 3 + 1] * ay + triNormal[t * 3 + 2] * az;
                        double cone = Math.Max(1.0 - spread * cw, 1e-3);
                        double score = (1.0 + Math.Sqrt(distSq) / expectedRadius * (1.0 - cw)) * cone;
                        if (extra == 1)
                            score *= 0.9;

                        if (extraBucket < bestExtra ||
                            (extraBucket == bestExtra && (score < bestScore || (score == bestScore && t < bestTri))))
                        {
                            bestExtra = extraBucket;
                            bestScore = score;
                            bestTri = t;
                        }
                    }

                    if (bestTri < 0 && remaining > 0 && vCount + 3 <= maxVertices)
                    {
                        double bestFallbackSq = checkSplit ? splitDistSq : double.PositiveInfinity;
                        // Bounded window around the just-unlinked Morton slot keeps disconnected meshes O(T log T).
                        int step = 0;
                        for (int p = prevAlive[lastEmittedPos]; p >= 0 && step < FallbackWindow; p = prevAlive[p], step++)
                        {
                            int t = seedOrder[p];
                            double dx = triCenter[t * 3] - avgCx;
                            double dy = triCenter[t * 3 + 1] - avgCy;
                            double dz = triCenter[t * 3 + 2] - avgCz;
                            double d = dx * dx + dy * dy + dz * dz;
                            if (d < bestFallbackSq || (d == bestFallbackSq && !double.IsInfinity(d) && (bestTri < 0 || t < bestTri)))
                            {
                                bestFallbackSq = d;
                                bestTri = t;
                            }
                        }
                        step = 0;
                        for (int p = nextAlive[lastEmittedPos]; p >= 0 && step < FallbackWindow; p = nextAlive[p], step++)
                        {
                            int t = seedOrder[p];
                            double dx = triCenter[t * 3] - avgCx;
                            double dy = triCenter[t * 3 + 1] - avgCy;
                            double dz = triCenter[t * 3 + 2] - avgCz;
                            double d = dx * dx + dy * dy + dz * dz;
                            if (d < bestFallbackSq || (d == bestFallbackSq && !double.IsInfinity(d) && (bestTri < 0 || t < bestTri)))
                            {
                                bestFallbackSq = d;
                                bestTri = t;
                            }
                        }
                    }

                    if (bestTri < 0)
                        break;
                    EmitTriangle(bestTri, indices);
                }

                meshlets.Add(new Meshlet(vOffset, tOffset, (uint)vCount, (uint)tCount));
                lastCx = sumCx / tCount; lastCy = sumCy / tCount; lastCz = sumCz / tCount;
                boundaryVerts.Clear();
                for (int i = 0; i < vCount; i++)
                {
                    uint v = localVerts[i];
                    used[v] = -1;
                    if (liveTriangles[v] > 0)
                        boundaryVerts.Add(v);
                }
            }

            return new MeshletBuildResult([.. meshlets], [.. outVertices], outTriangles);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(liveTriangles);
            ArrayPool<int>.Shared.Return(offsets);
            if (adjTris is not null) ArrayPool<int>.Shared.Return(adjTris);
            ArrayPool<int>.Shared.Return(cursor);
            ArrayPool<double>.Shared.Return(triCenter);
            ArrayPool<double>.Shared.Return(triNormal);
            ArrayPool<ulong>.Shared.Return(mortonKeys);
            ArrayPool<int>.Shared.Return(seedOrder);
            ArrayPool<int>.Shared.Return(seedPos);
            ArrayPool<int>.Shared.Return(prevAlive);
            ArrayPool<int>.Shared.Return(nextAlive);
            ArrayPool<short>.Shared.Return(used);
            ArrayPool<bool>.Shared.Return(emitted);
            ArrayPool<int>.Shared.Return(candStamp);
            ArrayPool<uint>.Shared.Return(localVerts);
        }
    }

    /// <summary>Computes bounding sphere and backface-culling normal cone for a single meshlet.</summary>
    public static MeshletBounds ComputeMeshletBounds(
        ReadOnlySpan<uint> meshletVertices,
        ReadOnlySpan<byte> meshletTriangles,
        int triangleCount,
        ReadOnlySpan<float> positions)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(triangleCount);
        if (meshletTriangles.Length < (long)triangleCount * 3L)
            throw new ArgumentException("meshletTriangles is shorter than triangleCount * 3.", nameof(meshletTriangles));
        if (triangleCount == 0 || meshletVertices.IsEmpty)
            return new MeshletBounds(Vector3.Zero, 0f, Vector3.Zero, Vector3.Zero, 1f);

        int vCount = meshletVertices.Length;
        Span<float> localPos = vCount <= 256 ? stackalloc float[vCount * 3] : new float[vCount * 3];
        for (int i = 0; i < vCount; i++)
        {
            uint v = meshletVertices[i];
            if ((long)v * 3L + 2L >= positions.Length)
                throw new InvalidDataException($"meshlet vertex index {v} is past the last position");
            int src = (int)v * 3;
            float px = positions[src], py = positions[src + 1], pz = positions[src + 2];
            if (!float.IsFinite(px) || !float.IsFinite(py) || !float.IsFinite(pz))
                throw new InvalidDataException($"position of vertex {v} is not finite");
            localPos[i * 3] = px;
            localPos[i * 3 + 1] = py;
            localPos[i * 3 + 2] = pz;
        }

        (float cx, float cy, float cz, float radius) = ComputeSphereBounds(localPos, [], vCount);
        var center = new Vector3(cx, cy, cz);

        Span<float> normals = triangleCount <= 256 ? stackalloc float[triangleCount * 3] : new float[triangleCount * 3];
        Span<float> origins = triangleCount <= 256 ? stackalloc float[triangleCount * 3] : new float[triangleCount * 3];
        int validNormals = 0;
        for (int t = 0; t < triangleCount; t++)
        {
            int a = meshletTriangles[t * 3];
            int b = meshletTriangles[t * 3 + 1];
            int c = meshletTriangles[t * 3 + 2];
            if (a >= vCount || b >= vCount || c >= vCount)
                throw new InvalidDataException($"meshlet triangle {t} references vertex past meshletVertices length {vCount}");
            double ax = localPos[a * 3], ay = localPos[a * 3 + 1], az = localPos[a * 3 + 2];
            double abx = localPos[b * 3] - ax, aby = localPos[b * 3 + 1] - ay, abz = localPos[b * 3 + 2] - az;
            double acx = localPos[c * 3] - ax, acy = localPos[c * 3 + 1] - ay, acz = localPos[c * 3 + 2] - az;
            double nx = aby * acz - abz * acy;
            double ny = abz * acx - abx * acz;
            double nz = abx * acy - aby * acx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len > 0.0)
            {
                normals[validNormals * 3] = (float)(nx / len);
                normals[validNormals * 3 + 1] = (float)(ny / len);
                normals[validNormals * 3 + 2] = (float)(nz / len);
                origins[validNormals * 3] = (float)ax;
                origins[validNormals * 3 + 1] = (float)ay;
                origins[validNormals * 3 + 2] = (float)az;
                validNormals++;
            }
        }

        if (validNormals == 0)
            return new MeshletBounds(center, radius, center, Vector3.Zero, 1f);

        (float anx, float any, float anz, _) = ComputeSphereBounds(normals[..(validNormals * 3)], [], validNormals);
        double axisLen = Math.Sqrt((double)anx * anx + (double)any * any + (double)anz * anz);
        if (axisLen == 0.0)
            return new MeshletBounds(center, radius, center, Vector3.Zero, 1f);

        double uax = anx / axisLen, uay = any / axisLen, uaz = anz / axisLen;
        double minDp = 1.0;
        for (int i = 0; i < validNormals; i++)
        {
            double dp = normals[i * 3] * uax + normals[i * 3 + 1] * uay + normals[i * 3 + 2] * uaz;
            if (dp < minDp) minDp = dp;
        }

        if (minDp <= 0.1)
            return new MeshletBounds(center, radius, center, Vector3.Zero, 1f);

        double maxt = 0.0;
        for (int i = 0; i < validNormals; i++)
        {
            double nx = normals[i * 3], ny = normals[i * 3 + 1], nz = normals[i * 3 + 2];
            double dc = (cx - origins[i * 3]) * nx + (cy - origins[i * 3 + 1]) * ny + (cz - origins[i * 3 + 2]) * nz;
            double dn = nx * uax + ny * uay + nz * uaz;
            double t = dc / dn;
            if (t > maxt) maxt = t;
        }

        var axis = new Vector3((float)uax, (float)uay, (float)uaz);
        var apex = new Vector3((float)(cx - uax * maxt), (float)(cy - uay * maxt), (float)(cz - uaz * maxt));
        float cutoff = (float)Math.Sqrt(Math.Max(0.0, 1.0 - minDp * minDp));
        return new MeshletBounds(center, radius, apex, axis, cutoff);
    }

    /// <summary>
    /// Deterministic Garland-Heckbert QEM half-edge simplification preserving vertex positions,
    /// all locked vertices, and (when <paramref name="lockBorder"/> is true) all open border edges.
    /// <paramref name="vertexAttributes"/> holds <c>attributeWeights.Length</c> floats per vertex; a change of
    /// <c>1 / weight</c> in an attribute across a distance <c>d</c> costs about as much as moving a vertex by <c>d</c>.
    /// </summary>
    public static (uint[] Indices, float ResultError) SimplifyWithAttributes(
        ReadOnlySpan<uint> indices,
        ReadOnlySpan<float> positions,
        int vertexCount,
        ReadOnlySpan<float> vertexAttributes,
        ReadOnlySpan<float> attributeWeights,
        ReadOnlySpan<byte> vertexLock,
        int targetIndexCount,
        float targetError,
        bool errorAbsolute,
        bool lockBorder,
        bool regularize)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("indices length must be a multiple of 3.", nameof(indices));
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        if (positions.Length < (long)vertexCount * 3L)
            throw new ArgumentException($"positions length ({positions.Length}) is shorter than {vertexCount * 3L}.", nameof(positions));
        if (!vertexLock.IsEmpty && vertexLock.Length < vertexCount)
            throw new ArgumentException($"vertexLock length ({vertexLock.Length}) is shorter than {vertexCount}.", nameof(vertexLock));
        ArgumentOutOfRangeException.ThrowIfNegative(targetIndexCount);
        int attributeCount = attributeWeights.Length;
        if (attributeCount > MaxSimplifyAttributes)
            throw new ArgumentException($"{attributeCount} attributes is more than {MaxSimplifyAttributes}.", nameof(attributeWeights));
        if (vertexAttributes.Length < (long)vertexCount * attributeCount)
            throw new ArgumentException($"vertexAttributes length ({vertexAttributes.Length}) is shorter than {(long)vertexCount * attributeCount}.", nameof(vertexAttributes));
        foreach (float weight in attributeWeights)
        {
            if (!float.IsFinite(weight) || weight < 0f)
                throw new ArgumentException($"attribute weight {weight} is not a finite non-negative number.", nameof(attributeWeights));
        }
        if (indices.Length == 0)
            return ([], 0f);

        ValidateMeshIndicesAndPositions(indices, positions, vertexCount);
        foreach (uint idx in indices)
        {
            foreach (float a in vertexAttributes.Slice((int)idx * attributeCount, attributeCount))
            {
                if (!float.IsFinite(a))
                    throw new InvalidDataException($"attribute of vertex {idx} is not finite");
            }
        }

        if (indices.Length <= targetIndexCount)
            return (indices.ToArray(), 0f);

        // Compact canonical positions to dense 0..canonCount-1 IDs.
        int rowLen = checked(vertexCount * 3);
        int triCount = indices.Length / 3;
        int canonCount = 0;
        int adjUsed = 0;
        int[] posRows = ArrayPool<int>.Shared.Rent(rowLen);
        uint[] vToCanon = ArrayPool<uint>.Shared.Rent(vertexCount);
        uint[] canonFirst = ArrayPool<uint>.Shared.Rent(vertexCount);
        bool[]? locked = null;
        double[]? cPos = null;
        uint[]? triOrig = null;
        uint[]? triCanon = null;
        bool[]? triAlive = null;
        int[]? origLockedUses = null;
        Quadric[]? quadrics = null;
        double[]? attrs = null;
        Quadric[]? attrQuadrics = null;
        double[]? attrGrads = null;
        bool[]? alive = null;
        int[]? version = null;
        SimplifyScratch? scratch = null;
        try
        {
            for (int i = 0; i < rowLen; i++)
                posRows[i] = RowIds.CanonicalFloatBits(positions[i]);
            canonCount = RowIds.Compute(posRows.AsSpan(0, rowLen), 3, vToCanon.AsSpan(0, vertexCount), canonFirst.AsSpan(0, vertexCount));

            // Compute AABB over referenced vertices and normalize coordinates to [0, 1].
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            for (int i = 0; i < indices.Length; i++)
            {
                int p = (int)indices[i] * 3;
                double x = positions[p], y = positions[p + 1], z = positions[p + 2];
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
            }
            double scale = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
            if (scale == 0.0)
                return (indices.ToArray(), 0f);
            double invScale = 1.0 / scale;

            locked = ArrayPool<bool>.Shared.Rent(canonCount);
            Array.Clear(locked, 0, canonCount);
            bool hasLocks = !vertexLock.IsEmpty;
            if (hasLocks)
            {
                for (int v = 0; v < vertexCount; v++)
                {
                    if (vertexLock[v] != 0)
                        locked[vToCanon[v]] = true;
                }
            }

            cPos = ArrayPool<double>.Shared.Rent(canonCount * 3);
            for (int c = 0; c < canonCount; c++)
            {
                int p = (int)canonFirst[c] * 3;
                cPos[c * 3] = (positions[p] - minX) * invScale;
                cPos[c * 3 + 1] = (positions[p + 1] - minY) * invScale;
                cPos[c * 3 + 2] = (positions[p + 2] - minZ) * invScale;
            }

            triOrig = ArrayPool<uint>.Shared.Rent(indices.Length);
            indices.CopyTo(triOrig);
            triCanon = ArrayPool<uint>.Shared.Rent(indices.Length);
            triAlive = ArrayPool<bool>.Shared.Rent(triCount);
            Array.Clear(triAlive, 0, triCount);

            scratch = t_simplifyScratch ??= new SimplifyScratch();
            List<List<int>> adj = scratch.Adj;
            if (adj.Capacity < canonCount)
                adj.Capacity = canonCount;
            while (adj.Count < canonCount)
                adj.Add(new List<int>(8));
            adjUsed = canonCount;

            if (hasLocks)
            {
                origLockedUses = ArrayPool<int>.Shared.Rent(vertexCount);
                Array.Clear(origLockedUses, 0, vertexCount);
            }

            Dictionary<ulong, int> edgeCounts = scratch.EdgeCounts;
            edgeCounts.Clear();
            edgeCounts.EnsureCapacity(triCount * 3 / 2 + 1);
            Dictionary<ulong, int>? borderEdgeTri = lockBorder ? null : scratch.BorderEdgeTri;
            borderEdgeTri?.Clear();
            int liveTriangles = 0;

            for (int t = 0; t < triCount; t++)
            {
                uint o0 = triOrig[t * 3], o1 = triOrig[t * 3 + 1], o2 = triOrig[t * 3 + 2];
                uint c0 = vToCanon[o0], c1 = vToCanon[o1], c2 = vToCanon[o2];
                triCanon[t * 3] = c0; triCanon[t * 3 + 1] = c1; triCanon[t * 3 + 2] = c2;
                if (c0 == c1 || c1 == c2 || c2 == c0)
                    continue;

                triAlive[t] = true;
                liveTriangles++;
                adj[(int)c0].Add(t);
                adj[(int)c1].Add(t);
                adj[(int)c2].Add(t);

                if (hasLocks)
                {
                    if (vertexLock[(int)o0] != 0) origLockedUses![o0]++;
                    if (vertexLock[(int)o1] != 0) origLockedUses![o1]++;
                    if (vertexLock[(int)o2] != 0) origLockedUses![o2]++;
                }

                CountEdge(edgeCounts, borderEdgeTri, c0, c1, t);
                CountEdge(edgeCounts, borderEdgeTri, c1, c2, t);
                CountEdge(edgeCounts, borderEdgeTri, c2, c0, t);
            }

            HashSet<ulong> protectedEdges = scratch.ProtectedEdges;
            protectedEdges.Clear();
            foreach (var (key, count) in edgeCounts)
            {
                uint a = (uint)(key >> 32);
                uint b = (uint)(key & 0xffffffffu);
                bool isBorder = count == 1;
                if (isBorder && lockBorder)
                {
                    locked[a] = true;
                    locked[b] = true;
                    protectedEdges.Add(key);
                }
                else if (locked[a] && locked[b])
                {
                    protectedEdges.Add(key);
                }
            }

            quadrics = ArrayPool<Quadric>.Shared.Rent(canonCount);
            Array.Clear(quadrics, 0, canonCount);
            for (int t = 0; t < triCount; t++)
            {
                if (!triAlive[t])
                    continue;
                uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                ComputeTriangleNormal(cPos, a, b, c, out double nx, out double ny, out double nz, out double len);
                if (len <= 0.0)
                    continue;
                nx /= len; ny /= len; nz /= len;
                double d = -(nx * cPos[a * 3] + ny * cPos[a * 3 + 1] + nz * cPos[a * 3 + 2]);
                double w = Math.Sqrt(0.5 * len);
                var q = Quadric.FromPlane(nx, ny, nz, d, w);
                quadrics[a].Add(in q);
                quadrics[b].Add(in q);
                quadrics[c].Add(in q);
            }

            // Attribute quadrics belong to each original vertex, so the two sides of a seam keep their own.
            if (attributeCount > 0)
            {
                attrs = ArrayPool<double>.Shared.Rent(vertexCount * attributeCount);
                for (int i = 0; i < vertexCount * attributeCount; i++)
                    attrs[i] = (double)vertexAttributes[i] * attributeWeights[i % attributeCount];
                attrQuadrics = ArrayPool<Quadric>.Shared.Rent(vertexCount);
                Array.Clear(attrQuadrics, 0, vertexCount);
                attrGrads = ArrayPool<double>.Shared.Rent(vertexCount * attributeCount * 4);
                Array.Clear(attrGrads, 0, vertexCount * attributeCount * 4);
                for (int t = 0; t < triCount; t++)
                {
                    if (triAlive[t])
                        AddAttributeQuadric(attrQuadrics, attrGrads, attrs, attributeCount, cPos, triCanon, triOrig, t);
                }
            }

            if (borderEdgeTri is not null)
            {
                foreach (var (key, count) in edgeCounts)
                {
                    if (count != 1)
                        continue;
                    uint a = (uint)(key >> 32);
                    uint b = (uint)(key & 0xffffffffu);
                    int t = borderEdgeTri[key];
                    ComputeTriangleNormal(cPos, triCanon[t * 3], triCanon[t * 3 + 1], triCanon[t * 3 + 2], out double tnx, out double tny, out double tnz, out double tLen);
                    if (tLen <= 0.0)
                        continue;
                    double ex = cPos[b * 3] - cPos[a * 3];
                    double ey = cPos[b * 3 + 1] - cPos[a * 3 + 1];
                    double ez = cPos[b * 3 + 2] - cPos[a * 3 + 2];
                    double eLen = Math.Sqrt(ex * ex + ey * ey + ez * ez);
                    double bnx = ey * tnz - ez * tny;
                    double bny = ez * tnx - ex * tnz;
                    double bnz = ex * tny - ey * tnx;
                    double bLen = Math.Sqrt(bnx * bnx + bny * bny + bnz * bnz);
                    if (bLen <= 0.0)
                        continue;
                    bnx /= bLen; bny /= bLen; bnz /= bLen;
                    double d = -(bnx * cPos[a * 3] + bny * cPos[a * 3 + 1] + bnz * cPos[a * 3 + 2]);
                    var q = Quadric.FromPlane(bnx, bny, bnz, d, 10.0 * eLen);
                    quadrics[a].Add(in q);
                    quadrics[b].Add(in q);
                }
            }

            double errorLimit = !float.IsFinite(targetError) || targetError >= 1e30f
                ? double.PositiveInfinity
                : Math.Max(0.0, errorAbsolute ? targetError / scale : targetError);
            double stopPriority = regularize && !double.IsInfinity(errorLimit)
                ? errorLimit + RegularizeWeight * 3.0
                : errorLimit;

            alive = ArrayPool<bool>.Shared.Rent(canonCount);
            Array.Fill(alive, true, 0, canonCount);
            version = ArrayPool<int>.Shared.Rent(canonCount);
            Array.Clear(version, 0, canonCount);
            var heap = scratch.Heap;
            heap.Clear();
            heap.EnsureCapacity(triCount * 4);

            Dictionary<uint, uint> wedge = scratch.Wedge;
            HashSet<uint> wedgesAtU = scratch.WedgesAtU;

            // One position may carry several vertices (a sharp edge or UV seam). Each vertex at u moves to the
            // vertex at v it shares an eliminated triangle with, so triangles never take the other side's attributes.
            // One or two vertices (a seam) move only that way. Where more meet (a flat-shaded or multi-seam corner), as
            // in meshoptimizer's complex vertices, the rest move to the collapse's own vertex at v, costed by their
            // attribute error.
            bool MapWedges(uint u, uint v)
            {
                wedge.Clear();
                wedgesAtU.Clear();
                uint target = uint.MaxValue;
                List<int> listU = adj[(int)u];
                for (int i = 0; i < listU.Count; i++)
                {
                    int tb = listU[i] * 3;
                    if (!triAlive[listU[i]] || (triCanon[tb] != v && triCanon[tb + 1] != v && triCanon[tb + 2] != v))
                        continue;
                    uint ou = 0, ov = 0;
                    for (int k = 0; k < 3; k++)
                    {
                        if (triCanon[tb + k] == u) ou = triOrig[tb + k];
                        else if (triCanon[tb + k] == v) ov = triOrig[tb + k];
                    }
                    if (wedge.TryGetValue(ou, out uint seen) && seen != ov)
                        return false;
                    wedge[ou] = ov;
                    if (target == uint.MaxValue)
                        target = ov;
                }
                bool unpaired = false;
                for (int i = 0; i < listU.Count; i++)
                {
                    int tb = listU[i] * 3;
                    if (!triAlive[listU[i]])
                        continue;
                    for (int k = 0; k < 3; k++)
                    {
                        if (triCanon[tb + k] == u)
                        {
                            wedgesAtU.Add(triOrig[tb + k]);
                            unpaired |= !wedge.ContainsKey(triOrig[tb + k]);
                        }
                    }
                }
                if (!unpaired)
                    return true;
                if (wedgesAtU.Count <= 2 || target == uint.MaxValue)
                    return false;
                foreach (uint ou in wedgesAtU)
                    wedge.TryAdd(ou, target);
                return true;
            }

            // Squared position error plus, per vertex moved, its attribute error at the vertex it lands on; needs MapWedges(from, to).
            double CollapseError(uint from, uint to)
            {
                double e = PositionErrorSq(in quadrics[from], cPos, to);
                if (attributeCount > 0)
                {
                    foreach (var (ou, ov) in wedge)
                        e += AttributeError(in attrQuadrics![ou], attrGrads!, attrs!, attributeCount, cPos, ou, to, ov);
                }
                return Math.Sqrt(e);
            }

            void PushCandidate(uint from, uint to)
            {
                if (locked[from] || from == to || !alive[from] || !alive[to])
                    return;
                if (attributeCount > 0 && !MapWedges(from, to))
                    return;
                double err = CollapseError(from, to);
                if (err > errorLimit)
                    return;
                double priority = err;
                if (regularize)
                {
                    double dx = cPos[to * 3] - cPos[from * 3];
                    double dy = cPos[to * 3 + 1] - cPos[from * 3 + 1];
                    double dz = cPos[to * 3 + 2] - cPos[from * 3 + 2];
                    priority += RegularizeWeight * (dx * dx + dy * dy + dz * dz);
                }
                heap.Enqueue((from, to, version[from], version[to]), new CollapseKey(priority, from, to));
            }

            foreach (ulong key in edgeCounts.Keys)
            {
                uint a = (uint)(key >> 32);
                uint b = (uint)(key & 0xffffffffu);
                PushCandidate(a, b);
                PushCandidate(b, a);
            }

            HashSet<uint> neighborsU = scratch.NeighborsU;
            HashSet<uint> opposite = scratch.Opposite;
            List<int> uTris = scratch.UTris;
            List<int> elimTris = scratch.ElimTris;
            Dictionary<uint, int> lockedDec = scratch.LockedDec;
            HashSet<uint> updatedNeighbors = scratch.UpdatedNeighbors;

            int targetTriangles = targetIndexCount / 3;
            double maxError = 0.0;

            while (liveTriangles > targetTriangles && heap.TryDequeue(out var cand, out var key))
            {
                if (key.Priority > stopPriority)
                    break;

                uint u = cand.From, v = cand.To;
                if (!alive[u] || !alive[v] || locked[u] || cand.VerFrom != version[u] || cand.VerTo != version[v])
                    continue;

                uTris.Clear();
                elimTris.Clear();
                neighborsU.Clear();
                opposite.Clear();

                List<int> listU = adj[(int)u];
                for (int i = 0; i < listU.Count; i++)
                {
                    int t = listU[i];
                    if (!triAlive[t])
                        continue;
                    uTris.Add(t);
                    uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                    bool hasV = a == v || b == v || c == v;
                    if (hasV)
                    {
                        elimTris.Add(t);
                        uint w = a != u && a != v ? a : b != u && b != v ? b : c;
                        opposite.Add(w);
                        neighborsU.Add(w);
                    }
                    else
                    {
                        if (a != u) neighborsU.Add(a);
                        if (b != u) neighborsU.Add(b);
                        if (c != u) neighborsU.Add(c);
                    }
                }

                if (elimTris.Count == 0)
                    continue;

                // Link condition: common 1-ring neighbors of u and v must match opposite vertices of eliminated triangles.
                List<int> listV = adj[(int)v];
                int vAliveCount = 0;
                bool linkOk = true;
                for (int i = 0; i < listV.Count; i++)
                {
                    int t = listV[i];
                    if (!triAlive[t])
                        continue;
                    vAliveCount++;
                    uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                    if (a != u && a != v && neighborsU.Contains(a) && !opposite.Contains(a)) { linkOk = false; break; }
                    if (b != u && b != v && neighborsU.Contains(b) && !opposite.Contains(b)) { linkOk = false; break; }
                    if (c != u && c != v && neighborsU.Contains(c) && !opposite.Contains(c)) { linkOk = false; break; }
                }
                if (!linkOk)
                    continue;

                if (!MapWedges(u, v))
                    continue;
                double edgeError = CollapseError(u, v);
                if (edgeError > errorLimit)
                    continue;

                // Keep every locked canonical vertex referenced.
                int survivingU = uTris.Count - elimTris.Count;
                if (locked[v] && (vAliveCount - elimTris.Count + survivingU) <= 0)
                    continue;

                // Verify protected edges (border + locked-to-locked) and locked opposite vertices survive.
                bool topologySafe = true;
                foreach (uint w in opposite)
                {
                    if (locked[w] && !HasSurvivingTriangleOutside(adj[(int)w], triAlive, triCanon, u, v))
                    {
                        topologySafe = false;
                        break;
                    }
                    ulong eKey = EdgeKey(v, w);
                    if (protectedEdges.Contains(eKey))
                    {
                        bool preserved = false;
                        // Check if another non-eliminated triangle already owns {v, w}.
                        for (int i = 0; i < listV.Count && !preserved; i++)
                        {
                            int t = listV[i];
                            if (!triAlive[t]) continue;
                            uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                            if (a == u || b == u || c == u) continue;
                            if (a == w || b == w || c == w) preserved = true;
                        }
                        // Or a surviving triangle on {u, w} transfers cleanly onto {v, w}.
                        for (int i = 0; i < uTris.Count && !preserved; i++)
                        {
                            int t = uTris[i];
                            uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                            if (a == v || b == v || c == v) continue;
                            if (a == w || b == w || c == w) preserved = true;
                        }
                        if (!preserved)
                        {
                            topologySafe = false;
                            break;
                        }
                    }
                }
                if (!topologySafe)
                    continue;

                // Verify no referenced locked original vertex index drops to zero uses.
                if (hasLocks)
                {
                    lockedDec.Clear();
                    for (int i = 0; i < elimTris.Count; i++)
                    {
                        int t = elimTris[i];
                        for (int k = 0; k < 3; k++)
                        {
                            uint ov = triOrig[t * 3 + k];
                            if (vertexLock[(int)ov] != 0)
                                CollectionsMarshal.GetValueRefOrAddDefault(lockedDec, ov, out _)++;
                        }
                    }
                    foreach (var (ov, dec) in lockedDec)
                    {
                        int gain = 0;
                        for (int i = 0; i < uTris.Count; i++)
                        {
                            int tb = uTris[i] * 3;
                            if (triCanon[tb] == v || triCanon[tb + 1] == v || triCanon[tb + 2] == v)
                                continue;
                            for (int k = 0; k < 3; k++)
                            {
                                if (triCanon[tb + k] == u && wedge.TryGetValue(triOrig[tb + k], out uint to) && to == ov)
                                    gain++;
                            }
                        }
                        if (origLockedUses![ov] - dec + gain <= 0)
                        {
                            topologySafe = false;
                            break;
                        }
                    }
                    if (!topologySafe)
                        continue;
                }

                // Normal-flip and zero-area sliver guard on surviving triangles moved from u to v.
                bool geomSafe = true;
                for (int i = 0; i < uTris.Count; i++)
                {
                    int t = uTris[i];
                    uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                    if (a == v || b == v || c == v)
                        continue;
                    ComputeTriangleNormal(cPos, a, b, c, out double ox, out double oy, out double oz, out double oLen);
                    uint na = a == u ? v : a;
                    uint nb = b == u ? v : b;
                    uint nc = c == u ? v : c;
                    ComputeTriangleNormal(cPos, na, nb, nc, out double nx, out double ny, out double nz, out double nLen);
                    if (nLen <= 1e-12)
                    {
                        geomSafe = false;
                        break;
                    }
                    if (oLen > 1e-12 && ox * nx + oy * ny + oz * nz <= 0.0)
                    {
                        geomSafe = false;
                        break;
                    }
                }
                if (!geomSafe)
                    continue;

                // Execute half-edge collapse u -> v.
                if (edgeError > maxError)
                    maxError = edgeError;
                quadrics[v].Add(in quadrics[u]);
                if (attributeCount > 0)
                {
                    foreach (var (ou, ov) in wedge)
                    {
                        attrQuadrics![ov].Add(in attrQuadrics[ou]);
                        int go = (int)ou * attributeCount * 4, gv = (int)ov * attributeCount * 4;
                        for (int k = 0; k < attributeCount * 4; k++)
                            attrGrads![gv + k] += attrGrads[go + k];
                    }
                }
                alive[u] = false;
                version[u]++;
                version[v]++;

                for (int i = 0; i < uTris.Count; i++)
                {
                    int t = uTris[i];
                    int tb = t * 3;
                    uint a = triCanon[tb], b = triCanon[tb + 1], c = triCanon[tb + 2];
                    if (a == v || b == v || c == v)
                    {
                        triAlive[t] = false;
                        liveTriangles--;
                        if (hasLocks)
                        {
                            for (int k = 0; k < 3; k++)
                            {
                                uint ov = triOrig[tb + k];
                                if (vertexLock[(int)ov] != 0) origLockedUses![ov]--;
                            }
                        }
                    }
                    else
                    {
                        for (int k = 0; k < 3; k++)
                        {
                            if (triCanon[tb + k] == u)
                            {
                                uint to = wedge[triOrig[tb + k]];
                                triCanon[tb + k] = v;
                                triOrig[tb + k] = to;
                                if (hasLocks && vertexLock[(int)to] != 0)
                                    origLockedUses![to]++;
                            }
                        }
                        listV.Add(t);
                    }
                }
                listU.Clear();

                // Compact v's adjacency list periodically and re-enqueue updated edges around v.
                updatedNeighbors.Clear();
                int write = 0;
                for (int i = 0; i < listV.Count; i++)
                {
                    int t = listV[i];
                    if (!triAlive[t])
                        continue;
                    listV[write++] = t;
                    uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
                    if (a != v) updatedNeighbors.Add(a);
                    if (b != v) updatedNeighbors.Add(b);
                    if (c != v) updatedNeighbors.Add(c);
                }
                if (write < listV.Count)
                    listV.RemoveRange(write, listV.Count - write);

                foreach (uint nb in updatedNeighbors)
                {
                    PushCandidate(v, nb);
                    PushCandidate(nb, v);
                }
            }

            uint[] result = new uint[liveTriangles * 3];
            int outPos = 0;
            for (int t = 0; t < triCount; t++)
            {
                if (!triAlive[t])
                    continue;
                result[outPos++] = triOrig[t * 3];
                result[outPos++] = triOrig[t * 3 + 1];
                result[outPos++] = triOrig[t * 3 + 2];
            }

            float reportedError = (float)(errorAbsolute ? maxError * scale : maxError);
            return (result, reportedError);
        }
        finally
        {
            if (scratch is not null)
            {
                if (triCount > MaxRetainedSimplifyTriangles || canonCount > MaxRetainedSimplifyVertices)
                    t_simplifyScratch = null;
                else
                    scratch.Reset(adjUsed);
            }
            ArrayPool<int>.Shared.Return(posRows);
            ArrayPool<uint>.Shared.Return(vToCanon);
            ArrayPool<uint>.Shared.Return(canonFirst);
            if (locked is not null) ArrayPool<bool>.Shared.Return(locked);
            if (cPos is not null) ArrayPool<double>.Shared.Return(cPos);
            if (triOrig is not null) ArrayPool<uint>.Shared.Return(triOrig);
            if (triCanon is not null) ArrayPool<uint>.Shared.Return(triCanon);
            if (triAlive is not null) ArrayPool<bool>.Shared.Return(triAlive);
            if (origLockedUses is not null) ArrayPool<int>.Shared.Return(origLockedUses);
            if (quadrics is not null) ArrayPool<Quadric>.Shared.Return(quadrics);
            if (attrs is not null) ArrayPool<double>.Shared.Return(attrs);
            if (attrQuadrics is not null) ArrayPool<Quadric>.Shared.Return(attrQuadrics);
            if (attrGrads is not null) ArrayPool<double>.Shared.Return(attrGrads);
            if (alive is not null) ArrayPool<bool>.Shared.Return(alive);
            if (version is not null) ArrayPool<int>.Shared.Return(version);
        }
    }

    private static void ValidateMeshIndicesAndPositions(ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int vertexCount)
    {
        uint vCount = (uint)vertexCount;
        for (int i = 0; i < indices.Length; i++)
        {
            uint idx = indices[i];
            if (idx >= vCount)
                throw new InvalidDataException($"index {idx} is past vertexCount {vertexCount}");
            int p = (int)idx * 3;
            if (!float.IsFinite(positions[p]) || !float.IsFinite(positions[p + 1]) || !float.IsFinite(positions[p + 2]))
                throw new InvalidDataException($"position of vertex {idx} is not finite");
        }
    }

    private static ulong EdgeKey(uint a, uint b) =>
        a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;

    private static void CountEdge(Dictionary<ulong, int> counts, Dictionary<ulong, int>? firstTri, uint a, uint b, int tri)
    {
        ulong key = EdgeKey(a, b);
        ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out bool exists);
        count++;
        if (!exists && firstTri is not null)
            firstTri[key] = tri;
    }

    private static bool HasSurvivingTriangleOutside(List<int> listW, bool[] triAlive, uint[] triCanon, uint u, uint v)
    {
        for (int i = 0; i < listW.Count; i++)
        {
            int t = listW[i];
            if (!triAlive[t])
                continue;
            uint a = triCanon[t * 3], b = triCanon[t * 3 + 1], c = triCanon[t * 3 + 2];
            bool containsBoth = (a == u || b == u || c == u) && (a == v || b == v || c == v);
            if (!containsBoth)
                return true;
        }
        return false;
    }

    private static void ComputeTriangleNormal(
        double[] cPos, uint a, uint b, uint c,
        out double nx, out double ny, out double nz, out double len)
    {
        int ia = (int)a * 3, ib = (int)b * 3, ic = (int)c * 3;
        double abx = cPos[ib] - cPos[ia], aby = cPos[ib + 1] - cPos[ia + 1], abz = cPos[ib + 2] - cPos[ia + 2];
        double acx = cPos[ic] - cPos[ia], acy = cPos[ic + 1] - cPos[ia + 1], acz = cPos[ic + 2] - cPos[ia + 2];
        nx = aby * acz - abz * acy;
        ny = abz * acx - abx * acz;
        nz = abx * acy - aby * acx;
        len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
    }

    private static double EvalQuadric(in Quadric q, double x, double y, double z) =>
        q.A00 * x * x + 2.0 * q.A01 * x * y + 2.0 * q.A02 * x * z
        + q.A11 * y * y + 2.0 * q.A12 * y * z + q.A22 * z * z
        + 2.0 * (q.B0 * x + q.B1 * y + q.B2 * z)
        + q.C;

    // Only the source quadric is evaluated: the target stays where it is, and its own error was paid when it was formed.
    private static double PositionErrorSq(in Quadric q, double[] cPos, uint target)
    {
        if (q.W <= 0.0)
            return 0.0;
        double r = EvalQuadric(in q, cPos[target * 3], cPos[target * 3 + 1], cPos[target * 3 + 2]);
        return r > 0.0 ? r / q.W : 0.0;
    }

    // Area-weighted squared difference between the attributes interpolated over the source's triangles at the
    // target position and the target vertex's own attributes. Not divided by the weight, so it adds to squared distance.
    private static double AttributeError(in Quadric q, double[] grads, double[] attrs, int count, double[] cPos, uint source, uint target, uint targetVertex)
    {
        double x = cPos[target * 3], y = cPos[target * 3 + 1], z = cPos[target * 3 + 2];
        double r = EvalQuadric(in q, x, y, z);
        int g = (int)source * count * 4, a0 = (int)targetVertex * count;
        for (int k = 0; k < count; k++, g += 4)
        {
            double a = attrs[a0 + k];
            r += a * (a * q.W - 2.0 * (x * grads[g] + y * grads[g + 1] + z * grads[g + 2] + grads[g + 3]));
        }
        return Math.Abs(r);
    }

    // Encodes (interpolated attribute at a position - attribute)^2 for one triangle, weighted by its area.
    private static void AddAttributeQuadric(Quadric[] quadrics, double[] grads, double[] attrs, int count, double[] cPos, uint[] triCanon, uint[] triOrig, int t)
    {
        int i0 = (int)triCanon[t * 3] * 3, i1 = (int)triCanon[t * 3 + 1] * 3, i2 = (int)triCanon[t * 3 + 2] * 3;
        double p0x = cPos[i0], p0y = cPos[i0 + 1], p0z = cPos[i0 + 2];
        double v0x = cPos[i1] - p0x, v0y = cPos[i1 + 1] - p0y, v0z = cPos[i1 + 2] - p0z;
        double v1x = cPos[i2] - p0x, v1y = cPos[i2 + 1] - p0y, v1z = cPos[i2 + 2] - p0z;
        double nx = v0y * v1z - v0z * v1y, ny = v0z * v1x - v0x * v1z, nz = v0x * v1y - v0y * v1x;
        double w = Math.Sqrt(nx * nx + ny * ny + nz * nz) * 0.5;

        double d00 = v0x * v0x + v0y * v0y + v0z * v0z;
        double d01 = v0x * v1x + v0y * v1y + v0z * v1z;
        double d11 = v1x * v1x + v1y * v1y + v1z * v1z;
        double denom = d00 * d11 - d01 * d01;
        double denomr = denom == 0.0 ? 0.0 : 1.0 / denom;
        double gx1 = (d11 * v0x - d01 * v1x) * denomr, gx2 = (d00 * v1x - d01 * v0x) * denomr;
        double gy1 = (d11 * v0y - d01 * v1y) * denomr, gy2 = (d00 * v1y - d01 * v0y) * denomr;
        double gz1 = (d11 * v0z - d01 * v1z) * denomr, gz2 = (d00 * v1z - d01 * v0z) * denomr;

        uint o0 = triOrig[t * 3], o1 = triOrig[t * 3 + 1], o2 = triOrig[t * 3 + 2];
        var q = new Quadric { W = w };
        for (int k = 0; k < count; k++)
        {
            double a0 = attrs[o0 * count + k], a1 = attrs[o1 * count + k], a2 = attrs[o2 * count + k];
            double gx = gx1 * (a1 - a0) + gx2 * (a2 - a0);
            double gy = gy1 * (a1 - a0) + gy2 * (a2 - a0);
            double gz = gz1 * (a1 - a0) + gz2 * (a2 - a0);
            double gw = a0 - p0x * gx - p0y * gy - p0z * gz;
            q.A00 += w * gx * gx; q.A11 += w * gy * gy; q.A22 += w * gz * gz;
            q.A01 += w * gx * gy; q.A02 += w * gx * gz; q.A12 += w * gy * gz;
            q.B0 += w * gx * gw; q.B1 += w * gy * gw; q.B2 += w * gz * gw;
            q.C += w * gw * gw;
            foreach (uint o in (ReadOnlySpan<uint>)[o0, o1, o2])
            {
                int g = ((int)o * count + k) * 4;
                grads[g] += w * gx; grads[g + 1] += w * gy; grads[g + 2] += w * gz; grads[g + 3] += w * gw;
            }
        }
        quadrics[o0].Add(in q);
        quadrics[o1].Add(in q);
        quadrics[o2].Add(in q);
    }

    private static uint ExpandBits10(uint v)
    {
        uint x = v & 0x3ffu;
        x = (x | (x << 16)) & 0x030000ffu;
        x = (x | (x << 8)) & 0x0300f00fu;
        x = (x | (x << 4)) & 0x030c30c3u;
        x = (x | (x << 2)) & 0x09249249u;
        return x;
    }

    private static uint Morton30(double nx, double ny, double nz)
    {
        uint qx = (uint)Math.Clamp((int)Math.Floor(nx * 1023.0), 0, 1023);
        uint qy = (uint)Math.Clamp((int)Math.Floor(ny * 1023.0), 0, 1023);
        uint qz = (uint)Math.Clamp((int)Math.Floor(nz * 1023.0), 0, 1023);
        return (ExpandBits10(qx) << 2) | (ExpandBits10(qy) << 1) | ExpandBits10(qz);
    }

    private struct Quadric
    {
        public double A00, A01, A02, A11, A12, A22;
        public double B0, B1, B2, C, W;

        public static Quadric FromPlane(double a, double b, double c, double d, double w) => new()
        {
            A00 = a * a * w,
            A01 = a * b * w,
            A02 = a * c * w,
            A11 = b * b * w,
            A12 = b * c * w,
            A22 = c * c * w,
            B0 = a * d * w,
            B1 = b * d * w,
            B2 = c * d * w,
            C = d * d * w,
            W = w,
        };

        public void Add(in Quadric other)
        {
            A00 += other.A00; A01 += other.A01; A02 += other.A02;
            A11 += other.A11; A12 += other.A12; A22 += other.A22;
            B0 += other.B0; B1 += other.B1; B2 += other.B2;
            C += other.C; W += other.W;
        }
    }

    private readonly record struct CollapseKey(double Priority, uint From, uint To);

    private sealed class SimplifyScratch
    {
        public readonly Dictionary<ulong, int> EdgeCounts = [];
        public readonly Dictionary<ulong, int> BorderEdgeTri = [];
        public readonly HashSet<ulong> ProtectedEdges = [];
        public readonly PriorityQueue<(uint From, uint To, int VerFrom, int VerTo), CollapseKey> Heap = new(CollapseKeyComparer.Instance);
        public readonly HashSet<uint> NeighborsU = [];
        public readonly HashSet<uint> Opposite = [];
        public readonly List<int> UTris = [];
        public readonly List<int> ElimTris = [];
        public readonly Dictionary<uint, int> LockedDec = [];
        public readonly Dictionary<uint, uint> Wedge = [];
        public readonly HashSet<uint> WedgesAtU = [];
        public readonly HashSet<uint> UpdatedNeighbors = [];
        public readonly List<List<int>> Adj = [];

        public void Reset(int adjUsed)
        {
            EdgeCounts.Clear();
            BorderEdgeTri.Clear();
            ProtectedEdges.Clear();
            Heap.Clear();
            NeighborsU.Clear();
            Opposite.Clear();
            UTris.Clear();
            ElimTris.Clear();
            LockedDec.Clear();
            Wedge.Clear();
            WedgesAtU.Clear();
            UpdatedNeighbors.Clear();
            for (int i = 0; i < adjUsed; i++)
            {
                List<int> list = Adj[i];
                if (list.Capacity > MaxRetainedAdjCapacity)
                    Adj[i] = new List<int>(8);
                else
                    list.Clear();
            }
        }
    }

    private sealed class CollapseKeyComparer : IComparer<CollapseKey>
    {
        public static readonly CollapseKeyComparer Instance = new();

        public int Compare(CollapseKey x, CollapseKey y)
        {
            int c = x.Priority.CompareTo(y.Priority);
            if (c != 0) return c;
            c = x.From.CompareTo(y.From);
            return c != 0 ? c : x.To.CompareTo(y.To);
        }
    }
}
