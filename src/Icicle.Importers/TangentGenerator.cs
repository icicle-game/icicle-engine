namespace Icicle.Importers;

/// <summary>
/// Pure managed MikkTSpace corner tangent generator with glTF v-down bitangent sign,
/// huge-coordinate scaling, degenerate fallback, and O(n) high-valence protection.
/// </summary>
public static class TangentGenerator
{
    private static readonly float Farthest = MathF.ScaleB(1.0f, 126);
    private const double SquaresBudget = 16_777_216.0; // 2^24
    private const double SquaresPerCorner = 32.0;
    private const double ComparisonWeight = 1.0 / 8.0;
    private const double LookWeight = 1.0 / 20.0;

    /// <summary>
    /// Computes per-corner RGBA-like tangent vectors <c>(tx, ty, tz, w)</c> for an unindexed triangle list,
    /// where <c>bitangent = cross(normal, tangent.xyz) * tangent.w</c> points along glTF <c>-v</c>.
    /// </summary>
    public static float[] GenerateCornerTangents(
        ReadOnlySpan<float> positions,
        ReadOnlySpan<float> normals,
        ReadOnlySpan<float> uvs)
    {
        if (positions.Length % 9 != 0)
            throw new ArgumentException("positions length must be a multiple of 9 (3 corners per triangle).", nameof(positions));
        if (normals.Length != positions.Length)
            throw new ArgumentException($"normals length ({normals.Length}) must match positions length ({positions.Length}).", nameof(normals));
        int corners = positions.Length / 3;
        if (uvs.Length != corners * 2)
            throw new ArgumentException($"uvs length ({uvs.Length}) must be {corners * 2}.", nameof(uvs));
        if (corners == 0)
            return [];

        bool isFar = false;
        for (int i = 0; i < positions.Length; i++)
        {
            float v = positions[i];
            if (float.IsFinite(v) && MathF.Abs(v) > Farthest)
            {
                isFar = true;
                break;
            }
        }

        float[] near = new float[positions.Length];
        if (isFar)
        {
            for (int i = 0; i < positions.Length; i++)
                near[i] = positions[i] * 0.25f;
        }
        else
        {
            positions.CopyTo(near);
        }

        float[] normArr = normals.ToArray();
        float[] uvArr = uvs.ToArray();

        bool SamePos(int a, int b) =>
            near[a * 3] == near[b * 3] &&
            near[a * 3 + 1] == near[b * 3 + 1] &&
            near[a * 3 + 2] == near[b * 3 + 2];

        var starts = new List<int>(corners / 3);
        var triangles = new List<int>(corners / 3);
        var collapsed = new List<int>();

        for (int t = 0; t < corners; t += 3)
        {
            if (!AllFinite(near, t * 3, 9) || !AllFinite(normArr, t * 3, 9) || !AllFinite(uvArr, t * 2, 6))
                continue;
            starts.Add(t);
            if (SamePos(t, t + 1) || SamePos(t + 1, t + 2) || SamePos(t + 2, t))
                collapsed.Add(t);
            else
                triangles.Add(t);
        }

        float[] output = new float[corners * 4];
        if (triangles.Count > 0)
        {
            List<int> used = starts;
            bool isAll = starts.Count * 3 == corners;
            float[] sPos = isAll ? near : Pick(near, starts, 3);
            float[] sNorm = isAll ? normArr : Pick(normArr, starts, 3);
            float[] sUv = isAll ? uvArr : Pick(uvArr, starts, 2);

            bool quick = IsQuick(sPos, sNorm, sUv, collapsed.Count * 3);
            if (!quick && collapsed.Count > 0)
            {
                used = triangles;
                isAll = false;
                sPos = Pick(near, triangles, 3);
                sNorm = Pick(normArr, triangles, 3);
                sUv = Pick(uvArr, triangles, 2);
                quick = IsQuick(sPos, sNorm, sUv, 0);
            }

            float[] generated = quick
                ? RunMikkTSpace(sPos, sNorm, sUv)
                : SummedTangents(sPos, sNorm, sUv);

            if (isAll)
            {
                generated.CopyTo(output, 0);
            }
            else
            {
                for (int i = 0; i < used.Count; i++)
                    Array.Copy(generated, i * 12, output, used[i] * 4, 12);
            }

            if (ReferenceEquals(used, triangles))
            {
                var combined = new List<int>(triangles.Count + collapsed.Count);
                combined.AddRange(triangles);
                combined.AddRange(collapsed);
                float[] cPos = Pick(near, combined, 3);
                float[] cNorm = Pick(normArr, combined, 3);
                float[] cUv = Pick(uvArr, combined, 2);
                (uint[] ids, uint[] first) = VertexIds(cPos, cNorm, cUv, 8);
                int triCorners = triangles.Count * 3;
                for (int c = triCorners; c < ids.Length; c++)
                {
                    int from = (int)first[ids[c]];
                    if (from < triCorners)
                    {
                        int t = collapsed[c / 3 - triangles.Count];
                        Array.Copy(generated, from * 4, output, (t + c % 3) * 4, 4);
                    }
                }
            }
        }

        for (int c = 0, at = 0; c < corners; c++, at += 4)
        {
            float x = output[at], y = output[at + 1], z = output[at + 2];
            double lenSq = (double)x * x + (double)y * y + (double)z * z;
            bool unit = Math.Abs(lenSq - 1.0) < 1e-3;
            bool leftDefault = x == 1f && y == 0f && z == 0f && MathF.Abs(normArr[c * 3]) > 1e-6f;
            if (!unit || leftDefault)
            {
                WriteAnyTangent(normArr, c * 3, output, at);
            }
            else
            {
                // MikkTSpace's v axis points up; glTF's points down.
                output[at + 3] = -output[at + 3];
            }
        }

        return output;
    }

    private static bool AllFinite(float[] array, int start, int length)
    {
        int end = start + length;
        for (int i = start; i < end; i++)
        {
            if (!float.IsFinite(array[i]))
                return false;
        }
        return true;
    }

    private static void WriteAnyTangent(float[] normals, int at, float[] output, int to)
    {
        double x = normals[at], y = normals[at + 1], z = normals[at + 2];
        double squared = x * x + y * y + z * z;
        double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
        int axis = ax <= ay && ax <= az ? 0 : ay <= az ? 1 : 2;
        double tx = 0.0, ty = 0.0, tz = 0.0;
        if (squared > 0.0 && double.IsFinite(squared))
        {
            double na = axis == 0 ? x : axis == 1 ? y : z;
            double along = na / squared;
            tx = (axis == 0 ? 1.0 : 0.0) - x * along;
            ty = (axis == 1 ? 1.0 : 0.0) - y * along;
            tz = (axis == 2 ? 1.0 : 0.0) - z * along;
            double len = Math.Sqrt(tx * tx + ty * ty + tz * tz);
            if (len > 0.0)
            {
                tx /= len;
                ty /= len;
                tz /= len;
            }
            else
            {
                tx = 1.0;
            }
        }
        else
        {
            tx = 1.0;
        }
        output[to] = (float)tx;
        output[to + 1] = (float)ty;
        output[to + 2] = (float)tz;
        output[to + 3] = 1f;
    }

    private static float[] Pick(float[] array, List<int> starts, int componentsPerCorner)
    {
        int triFloats = 3 * componentsPerCorner;
        float[] picked = new float[starts.Count * triFloats];
        for (int i = 0; i < starts.Count; i++)
            Array.Copy(array, starts[i] * componentsPerCorner, picked, i * triFloats, triFloats);
        return picked;
    }

    private static (uint[] Ids, uint[] First) VertexIds(float[] positions, float[] normals, float[] uvs, int width)
    {
        int corners = positions.Length / 3;
        int[] rows = new int[corners * width];
        for (int c = 0, at = 0; c < corners; c++, at += width)
        {
            rows[at] = RowIds.CanonicalFloatBits(positions[c * 3]);
            rows[at + 1] = RowIds.CanonicalFloatBits(positions[c * 3 + 1]);
            rows[at + 2] = RowIds.CanonicalFloatBits(positions[c * 3 + 2]);
            if (width == 3)
                continue;
            rows[at + 3] = RowIds.CanonicalFloatBits(normals[c * 3]);
            rows[at + 4] = RowIds.CanonicalFloatBits(normals[c * 3 + 1]);
            rows[at + 5] = RowIds.CanonicalFloatBits(normals[c * 3 + 2]);
            rows[at + 6] = RowIds.CanonicalFloatBits(uvs[c * 2]);
            rows[at + 7] = RowIds.CanonicalFloatBits(uvs[c * 2 + 1]);
        }
        return RowIds.Compute(rows, width);
    }

    private static double MostSquares(float[] positions)
    {
        int corners = positions.Length / 3;
        int size = 16;
        while (size < corners && size < (1 << 29))
            size <<= 1;
        uint[] counts = new uint[size];
        int mask = size - 1;
        double sum = 0.0;
        for (int at = 0; at < positions.Length; at += 3)
        {
            uint hash = 0;
            for (int k = 0; k < 3; k++)
            {
                int bits = RowIds.CanonicalFloatBits(positions[at + k]);
                hash = unchecked((hash ^ (uint)bits) * 0x9e3779b1u);
                hash ^= hash >> 15;
            }
            uint prev = counts[hash & (uint)mask]++;
            sum += 2.0 * prev + 1.0;
        }
        return sum;
    }

    private static bool IsQuick(float[] positions, float[] normals, float[] uvs, int collapsedCorners)
    {
        int count = positions.Length / 3;
        double most = SquaresBudget + SquaresPerCorner * count;
        if (collapsedCorners * (double)count * LookWeight > most)
            return false;
        if (MostSquares(positions) <= most)
            return true;

        (uint[] ids, uint[] first) = VertexIds(positions, normals, uvs, 8);
        (uint[] placeIds, uint[] placeFirst) = VertexIds(positions, normals, uvs, 3);
        uint[] cornersOf = new uint[first.Length];
        for (int i = 0; i < ids.Length; i++)
            cornersOf[ids[i]]++;
        uint[] verticesAt = new uint[placeFirst.Length];
        for (int i = 0; i < first.Length; i++)
            verticesAt[placeIds[first[i]]]++;
        double sum = 0.0;
        for (int c = 0; c < ids.Length; c++)
            sum += cornersOf[ids[c]] + verticesAt[placeIds[c]] * ComparisonWeight;
        return sum <= most;
    }

    private static bool Flatten(ref double vx, ref double vy, ref double vz, double nx, double ny, double nz)
    {
        double squared = nx * nx + ny * ny + nz * nz;
        double along = squared > 0.0 ? (vx * nx + vy * ny + vz * nz) / squared : 0.0;
        vx -= nx * along;
        vy -= ny * along;
        vz -= nz * along;
        double len = Math.Sqrt(vx * vx + vy * vy + vz * vz);
        if (!(len > 0.0))
            return false;
        vx /= len;
        vy /= len;
        vz /= len;
        return true;
    }

    /// <summary>Linear-time fallback matching MikkTSpace on connected vertex fans, split by UV handedness.</summary>
    private static float[] SummedTangents(float[] positions, float[] normals, float[] uvs)
    {
        (uint[] ids, uint[] first) = VertexIds(positions, normals, uvs, 8);
        double[] sums = new double[first.Length * 6];
        int count = positions.Length / 3;
        byte[] sides = new byte[count / 3];

        for (int t = 0; t < count; t += 3)
        {
            double u = uvs[t * 2], v = uvs[t * 2 + 1];
            double u1 = uvs[t * 2 + 2] - u, v1 = uvs[t * 2 + 3] - v;
            double u2 = uvs[t * 2 + 4] - u, v2 = uvs[t * 2 + 5] - v;
            double area = u1 * v2 - v1 * u2;
            byte side = area < 0.0 ? (byte)0 : area > 0.0 ? (byte)1 : (byte)2;
            sides[t / 3] = side;
            if (side == 2)
                continue;

            double sign = area < 0.0 ? -1.0 : 1.0;
            double abx = (double)positions[(t + 1) * 3] - positions[t * 3];
            double aby = (double)positions[(t + 1) * 3 + 1] - positions[t * 3 + 1];
            double abz = (double)positions[(t + 1) * 3 + 2] - positions[t * 3 + 2];
            double acx = (double)positions[(t + 2) * 3] - positions[t * 3];
            double acy = (double)positions[(t + 2) * 3 + 1] - positions[t * 3 + 1];
            double acz = (double)positions[(t + 2) * 3 + 2] - positions[t * 3 + 2];
            double fx = sign * (abx * v2 - acx * v1);
            double fy = sign * (aby * v2 - acy * v1);
            double fz = sign * (abz * v2 - acz * v1);

            for (int i = 0; i < 3; i++)
            {
                int c = t + i;
                int c1 = t + (i + 1) % 3;
                int c2 = t + (i + 2) % 3;
                double nx = normals[c * 3], ny = normals[c * 3 + 1], nz = normals[c * 3 + 2];
                double tx = fx, ty = fy, tz = fz;
                double e1x = (double)positions[c1 * 3] - positions[c * 3];
                double e1y = (double)positions[c1 * 3 + 1] - positions[c * 3 + 1];
                double e1z = (double)positions[c1 * 3 + 2] - positions[c * 3 + 2];
                double e2x = (double)positions[c2 * 3] - positions[c * 3];
                double e2y = (double)positions[c2 * 3 + 1] - positions[c * 3 + 1];
                double e2z = (double)positions[c2 * 3 + 2] - positions[c * 3 + 2];

                if (!(Flatten(ref tx, ref ty, ref tz, nx, ny, nz) &&
                      Flatten(ref e1x, ref e1y, ref e1z, nx, ny, nz) &&
                      Flatten(ref e2x, ref e2y, ref e2z, nx, ny, nz)))
                {
                    continue;
                }
                double cos = Math.Clamp(e1x * e2x + e1y * e2y + e1z * e2z, -1.0, 1.0);
                double angle = Math.Acos(cos);
                int dst = (int)ids[c] * 6 + side * 3;
                sums[dst] += angle * tx;
                sums[dst + 1] += angle * ty;
                sums[dst + 2] += angle * tz;
            }
        }

        float[] output = new float[count * 4];
        for (int c = 0; c < count; c++)
        {
            double nx = normals[c * 3], ny = normals[c * 3 + 1], nz = normals[c * 3 + 2];
            byte own = sides[c / 3];
            int firstSide = own == 2 ? 1 : own;
            int tries = own == 2 ? 2 : 1;
            for (int k = 0; k < tries; k++)
            {
                int side = k == 0 ? firstSide : 0;
                int src = (int)ids[c] * 6 + side * 3;
                double tx = sums[src], ty = sums[src + 1], tz = sums[src + 2];
                if (!Flatten(ref tx, ref ty, ref tz, nx, ny, nz))
                    continue;
                int o = c * 4;
                output[o] = (float)tx;
                output[o + 1] = (float)ty;
                output[o + 2] = (float)tz;
                output[o + 3] = side != 0 ? 1f : -1f;
                break;
            }
        }
        return output;
    }

    private readonly record struct HalfEdge(uint Lo, uint Hi, uint StartPos, uint EndPos, int Face, byte Edge);

    /// <summary>Classic Morten Mikkelsen MikkTSpace (180-degree threshold) outputting raw MikkTSpace handedness.</summary>
    private static float[] RunMikkTSpace(float[] positions, float[] normals, float[] uvs)
    {
        int corners = positions.Length / 3;
        int faceCount = corners / 3;
        (uint[] posIds, _) = VertexIds(positions, normals, uvs, 3);
        (uint[] vertIds, uint[] vertFirst) = VertexIds(positions, normals, uvs, 8);

        bool[] degenerate = new bool[faceCount];
        bool[] groupWithAny = new bool[faceCount];
        bool[] orient = new bool[faceCount];
        double[] faceOs = new double[faceCount * 3];

        var halfEdges = new List<HalfEdge>(faceCount * 3);
        for (int f = 0; f < faceCount; f++)
        {
            int c0 = f * 3, c1 = c0 + 1, c2 = c0 + 2;
            uint p0 = posIds[c0], p1 = posIds[c1], p2 = posIds[c2];
            if (p0 == p1 || p1 == p2 || p2 == p0)
            {
                degenerate[f] = true;
                continue;
            }

            halfEdges.Add(new HalfEdge(Math.Min(p0, p1), Math.Max(p0, p1), p0, p1, f, 0));
            halfEdges.Add(new HalfEdge(Math.Min(p1, p2), Math.Max(p1, p2), p1, p2, f, 1));
            halfEdges.Add(new HalfEdge(Math.Min(p2, p0), Math.Max(p2, p0), p2, p0, f, 2));

            double u0 = uvs[c0 * 2], v0 = uvs[c0 * 2 + 1];
            double u1 = uvs[c1 * 2] - u0, v1 = uvs[c1 * 2 + 1] - v0;
            double u2 = uvs[c2 * 2] - u0, v2 = uvs[c2 * 2 + 1] - v0;
            double det = u1 * v2 - v1 * u2;
            if (det == 0.0)
            {
                groupWithAny[f] = true;
                continue;
            }

            double sign = det < 0.0 ? -1.0 : 1.0;
            double abx = (double)positions[c1 * 3] - positions[c0 * 3];
            double aby = (double)positions[c1 * 3 + 1] - positions[c0 * 3 + 1];
            double abz = (double)positions[c1 * 3 + 2] - positions[c0 * 3 + 2];
            double acx = (double)positions[c2 * 3] - positions[c0 * 3];
            double acy = (double)positions[c2 * 3 + 1] - positions[c0 * 3 + 1];
            double acz = (double)positions[c2 * 3 + 2] - positions[c0 * 3 + 2];
            double ox = sign * (v2 * abx - v1 * acx);
            double oy = sign * (v2 * aby - v1 * acy);
            double oz = sign * (v2 * abz - v1 * acz);
            double len = Math.Sqrt(ox * ox + oy * oy + oz * oz);
            if (!(len > 0.0))
            {
                groupWithAny[f] = true;
                continue;
            }

            orient[f] = det > 0.0;
            faceOs[f * 3] = ox / len;
            faceOs[f * 3 + 1] = oy / len;
            faceOs[f * 3 + 2] = oz / len;
        }

        // Build per-edge face adjacency (matching mikktspace BuildNeighborsFast + slow tie-break).
        int[] neighbors = new int[faceCount * 3];
        Array.Fill(neighbors, -1);
        halfEdges.Sort(static (a, b) =>
        {
            int c = a.Lo.CompareTo(b.Lo);
            if (c != 0) return c;
            c = a.Hi.CompareTo(b.Hi);
            if (c != 0) return c;
            c = a.Face.CompareTo(b.Face);
            return c != 0 ? c : a.Edge.CompareTo(b.Edge);
        });

        for (int i = 0; i < halfEdges.Count;)
        {
            int j = i + 1;
            uint lo = halfEdges[i].Lo, hi = halfEdges[i].Hi;
            while (j < halfEdges.Count && halfEdges[j].Lo == lo && halfEdges[j].Hi == hi)
                j++;

            int run = j - i;
            if (run == 2)
            {
                HalfEdge a = halfEdges[i], b = halfEdges[i + 1];
                if (a.Face != b.Face)
                {
                    neighbors[a.Face * 3 + a.Edge] = b.Face;
                    neighbors[b.Face * 3 + b.Edge] = a.Face;
                }
            }
            else if (run > 2)
            {
                for (int aIdx = i; aIdx < j; aIdx++)
                {
                    HalfEdge a = halfEdges[aIdx];
                    if (neighbors[a.Face * 3 + a.Edge] != -1)
                        continue;
                    int best = -1;
                    int bestScore = -1;
                    uint av0 = vertIds[a.Face * 3 + a.Edge];
                    uint av1 = vertIds[a.Face * 3 + (a.Edge + 1) % 3];
                    for (int bIdx = aIdx + 1; bIdx < j; bIdx++)
                    {
                        HalfEdge b = halfEdges[bIdx];
                        if (b.Face == a.Face || neighbors[b.Face * 3 + b.Edge] != -1)
                            continue;
                        bool opp = a.StartPos == b.EndPos && a.EndPos == b.StartPos;
                        uint bv0 = vertIds[b.Face * 3 + b.Edge];
                        uint bv1 = vertIds[b.Face * 3 + (b.Edge + 1) % 3];
                        bool sameVerts = opp ? (av0 == bv1 && av1 == bv0) : (av0 == bv0 && av1 == bv1);
                        int score = (sameVerts ? 2 : 0) + (opp ? 1 : 0);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = bIdx;
                        }
                    }
                    if (best != -1)
                    {
                        HalfEdge b = halfEdges[best];
                        neighbors[a.Face * 3 + a.Edge] = b.Face;
                        neighbors[b.Face * 3 + b.Edge] = a.Face;
                    }
                }
            }
            i = j;
        }

        // Topological grouping around shared edges per (pos, normal, uv) and orientation.
        int[] groupOf = new int[corners];
        Array.Fill(groupOf, -1);
        var groupCorners = new List<int>();
        var stack = new Stack<int>();
        float[] output = new float[corners * 4];
        int[] firstAssignedCorner = new int[vertFirst.Length];
        Array.Fill(firstAssignedCorner, -1);
        int groupId = 0;

        for (int f = 0; f < faceCount; f++)
        {
            if (degenerate[f] || groupWithAny[f])
                continue;
            bool targetOrient = orient[f];
            for (int i = 0; i < 3; i++)
            {
                int seed = f * 3 + i;
                if (groupOf[seed] != -1)
                    continue;

                uint targetPos = posIds[seed];
                uint targetVert = vertIds[seed];
                groupCorners.Clear();
                groupOf[seed] = groupId;
                stack.Push(seed);

                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    groupCorners.Add(cur);
                    int curF = cur / 3;
                    int curI = cur % 3;

                    for (int eSlot = 0; eSlot < 2; eSlot++)
                    {
                        int e = eSlot == 0 ? curI : (curI + 2) % 3;
                        int nbF = neighbors[curF * 3 + e];
                        if (nbF < 0 || degenerate[nbF])
                            continue;
                        if (!groupWithAny[nbF] && orient[nbF] != targetOrient)
                            continue;

                        int nbBase = nbF * 3;
                        int nbCorner = posIds[nbBase] == targetPos ? nbBase
                            : posIds[nbBase + 1] == targetPos ? nbBase + 1
                            : posIds[nbBase + 2] == targetPos ? nbBase + 2
                            : -1;
                        if (nbCorner < 0 || groupOf[nbCorner] != -1 || vertIds[nbCorner] != targetVert)
                            continue;

                        groupOf[nbCorner] = groupId;
                        stack.Push(nbCorner);
                    }
                }

                // Evaluate angle-weighted projected face tangent over this group.
                double nx = normals[seed * 3], ny = normals[seed * 3 + 1], nz = normals[seed * 3 + 2];
                double sumX = 0.0, sumY = 0.0, sumZ = 0.0;
                for (int k = 0; k < groupCorners.Count; k++)
                {
                    int c = groupCorners[k];
                    int cf = c / 3;
                    if (groupWithAny[cf])
                        continue;
                    int ci = c % 3;
                    int c1 = cf * 3 + (ci + 1) % 3;
                    int c2 = cf * 3 + (ci + 2) % 3;

                    double tx = faceOs[cf * 3], ty = faceOs[cf * 3 + 1], tz = faceOs[cf * 3 + 2];
                    double e1x = (double)positions[c1 * 3] - positions[c * 3];
                    double e1y = (double)positions[c1 * 3 + 1] - positions[c * 3 + 1];
                    double e1z = (double)positions[c1 * 3 + 2] - positions[c * 3 + 2];
                    double e2x = (double)positions[c2 * 3] - positions[c * 3];
                    double e2y = (double)positions[c2 * 3 + 1] - positions[c * 3 + 1];
                    double e2z = (double)positions[c2 * 3 + 2] - positions[c * 3 + 2];

                    if (!(Flatten(ref tx, ref ty, ref tz, nx, ny, nz) &&
                          Flatten(ref e1x, ref e1y, ref e1z, nx, ny, nz) &&
                          Flatten(ref e2x, ref e2y, ref e2z, nx, ny, nz)))
                    {
                        continue;
                    }
                    double angle = Math.Acos(Math.Clamp(e1x * e2x + e1y * e2y + e1z * e2z, -1.0, 1.0));
                    sumX += angle * tx;
                    sumY += angle * ty;
                    sumZ += angle * tz;
                }

                if (Flatten(ref sumX, ref sumY, ref sumZ, nx, ny, nz))
                {
                    float fx = (float)sumX, fy = (float)sumY, fz = (float)sumZ;
                    float fw = targetOrient ? 1f : -1f;
                    for (int k = 0; k < groupCorners.Count; k++)
                    {
                        int c = groupCorners[k];
                        int o = c * 4;
                        output[o] = fx;
                        output[o + 1] = fy;
                        output[o + 2] = fz;
                        output[o + 3] = fw;
                        if (firstAssignedCorner[targetVert] < 0 || c < firstAssignedCorner[targetVert])
                            firstAssignedCorner[targetVert] = c;
                    }
                }
                groupId++;
            }
        }

        // Propagate tangents to degenerate and ungrouped zero-UV-area corners sharing (pos, normal, uv).
        for (int c = 0; c < corners; c++)
        {
            if (groupOf[c] != -1)
                continue;
            int donor = firstAssignedCorner[vertIds[c]];
            if (donor >= 0)
                Array.Copy(output, donor * 4, output, c * 4, 4);
        }

        return output;
    }
}
