using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Importers;

/// <summary>Baked local-space 3D signed distance field for a triangle list.</summary>
public sealed record MeshSdfResult(
    double MinX,
    double MinY,
    double MinZ,
    double MaxX,
    double MaxY,
    double MaxZ,
    int SizeX,
    int SizeY,
    int SizeZ,
    double MaxDistance,
    uint Flags,
    uint[] Voxels);

/// <summary>Deterministic double-precision BVH Mesh SDF baker with winding-number sign disambiguation.</summary>
public static class MeshSdfBaker
{
    private const double AutoVoxel = 0.1;
    private const double OpenEdgeThreshold = 0.2;
    private const double FlatRatio = 1e-3;
    private const double MaxShell = 0.05;
    private const uint MaxWound = 512;
    private const uint None = 0xffffffffu;
    private const int NoChild = int.MinValue;
    private const double ManyLooks = 32.0;
    private const int SampleStep = 6;

    /// <summary>
    /// Bakes a local-space 3D signed distance field. <paramref name="resolution"/> 0 selects auto
    /// resolution (10 cm per voxel clamped to 16..48); positive values are clamped to 4..64.
    /// Returns <see langword="null"/> when no triangle has non-degenerate area.
    /// </summary>
    public static MeshSdfResult? Bake(
        ReadOnlySpan<float> positions,
        ReadOnlySpan<uint> indices,
        ReadOnlySpan<float> uvs = default,
        int resolution = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(resolution);

        uint positionCount = (uint)(positions.Length / 3);
        uint uvCount = (uint)(uvs.Length / 2);

        double low0 = double.PositiveInfinity, low1 = double.PositiveInfinity, low2 = double.PositiveInfinity;
        double high0 = double.NegativeInfinity, high1 = double.NegativeInfinity, high2 = double.NegativeInfinity;
        for (int i = 0; i < indices.Length; i++)
        {
            uint idx = indices[i];
            if (idx >= positionCount)
                throw new InvalidDataException($"its index {idx} is past the last vertex");
            int pAt = (int)idx * 3;
            float px = positions[pAt], py = positions[pAt + 1], pz = positions[pAt + 2];
            if (!float.IsFinite(px) || !float.IsFinite(py) || !float.IsFinite(pz))
                throw new InvalidDataException($"the position of its vertex {idx} is not a finite number");
            if (px < low0) low0 = px;
            if (px > high0) high0 = px;
            if (py < low1) low1 = py;
            if (py > high1) high1 = py;
            if (pz < low2) low2 = pz;
            if (pz > high2) high2 = pz;
        }

        if (indices.Length < 3)
            return null;

        double e0 = high0 - low0, e1 = high1 - low1, e2 = high2 - low2;
        double longest = Larger(Larger(e0, e1), Larger(e2, 1e-4));
        double shortest = Smaller(e0, Smaller(e1, e2));
        double target = resolution != 0
            ? Clamp(resolution, 4.0, 64.0)
            : Clamp(JsRound(longest / AutoVoxel), 16.0, 48.0);

        int triInputCount = indices.Length / 3;
        uint count = 0;
        for (int t = 0; t < triInputCount; t++)
        {
            int c0 = (int)indices[t * 3] * 3;
            int c1 = (int)indices[t * 3 + 1] * 3;
            int c2 = (int)indices[t * 3 + 2] * 3;
            if (FaceNormal(positions, c0, c1, c2, out _, out _, out _))
                count++;
        }
        if (count == 0)
            return null;

        ulong vertFloats = (ulong)count * 9ul;
        if (vertFloats > (ulong)Array.MaxLength)
            throw new InvalidDataException("it needs more memory than there is");

        float[] vertices = new float[(int)vertFloats];
        uint[] source = new uint[count];
        int next = 0;
        for (int t = 0; t < triInputCount; t++)
        {
            int c0 = (int)indices[t * 3] * 3;
            int c1 = (int)indices[t * 3 + 1] * 3;
            int c2 = (int)indices[t * 3 + 2] * 3;
            if (!FaceNormal(positions, c0, c1, c2, out _, out _, out _))
                continue;
            int dst = next * 9;
            vertices[dst] = positions[c0];
            vertices[dst + 1] = positions[c0 + 1];
            vertices[dst + 2] = positions[c0 + 2];
            vertices[dst + 3] = positions[c1];
            vertices[dst + 4] = positions[c1 + 1];
            vertices[dst + 5] = positions[c1 + 2];
            vertices[dst + 6] = positions[c2];
            vertices[dst + 7] = positions[c2 + 1];
            vertices[dst + 8] = positions[c2 + 2];
            source[next] = (uint)t;
            next++;
        }

        double weldScale = 1e5 / longest;
        uint[] weld = new uint[count * 3];
        uint[] edge = new uint[count * 3];

        double Place(uint corner, int k) => JsRound(vertices[(int)corner * 3 + k] * weldScale) + 0.0;

        uint vertexCount = Number(
            weld,
            (ulong)count * 3ul / 4ul,
            corner =>
            {
                ulong h = 0;
                h = Mix(h, BitConverter.DoubleToUInt64Bits(Place(corner, 0)));
                h = Mix(h, BitConverter.DoubleToUInt64Bits(Place(corner, 1)));
                h = Mix(h, BitConverter.DoubleToUInt64Bits(Place(corner, 2)));
                return h;
            },
            (a, b) =>
            {
                int k = 0;
                while (k < 2 && Place(a, k) == Place(b, k))
                    k++;
                double pa = Place(a, k), pb = Place(b, k);
                return (pa > pb ? 1 : 0) - (pa < pb ? 1 : 0);
            });

        ulong Ends(uint side)
        {
            uint a = weld[side];
            uint b = weld[side % 3 == 2 ? side - 2 : side + 1];
            return a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;
        }

        uint edgeCount = Number(
            edge,
            (ulong)count * 3ul / 2ul,
            side => Mix(0, Ends(side)),
            (a, b) =>
            {
                ulong ea = Ends(a), eb = Ends(b);
                return (ea > eb ? 1 : 0) - (ea < eb ? 1 : 0);
            });

        uint open = 0;
        {
            uint[] uses = new uint[edgeCount];
            for (int i = 0; i < edge.Length; i++)
                uses[edge[i]]++;
            for (int i = 0; i < (int)edgeCount; i++)
            {
                if (uses[i] == 1)
                    open++;
            }
        }
        double openRatio = (double)open / edgeCount;
        bool single = shortest < FlatRatio * longest || openRatio > OpenEdgeThreshold;

        double[] vertexNormals = single ? [] : new double[vertexCount * 3];
        double[] edgeNormals = single ? [] : new double[edgeCount * 3];
        if (single)
        {
            weld = [];
            edge = [];
        }
        else
        {
            for (int t = 0; t < (int)count; t++)
            {
                int vAt = t * 9;
                FaceNormal(vertices, vAt, vAt + 3, vAt + 6, out double nx, out double ny, out double nz);
                double ab0 = (double)vertices[vAt + 3] - vertices[vAt];
                double ab1 = (double)vertices[vAt + 4] - vertices[vAt + 1];
                double ab2 = (double)vertices[vAt + 5] - vertices[vAt + 2];
                double ac0 = (double)vertices[vAt + 6] - vertices[vAt];
                double ac1 = (double)vertices[vAt + 7] - vertices[vAt + 1];
                double ac2 = (double)vertices[vAt + 8] - vertices[vAt + 2];
                double bc0 = (double)vertices[vAt + 6] - vertices[vAt + 3];
                double bc1 = (double)vertices[vAt + 7] - vertices[vAt + 4];
                double bc2 = (double)vertices[vAt + 8] - vertices[vAt + 5];

                double lab = JsHypot(ab0, ab1, ab2);
                double lac = JsHypot(ac0, ac1, ac2);
                double lbc = JsHypot(bc0, bc1, bc2);
                double a0 = Math.Acos(Clamp((ab0 * ac0 + ab1 * ac1 + ab2 * ac2) / (lab * lac), -1.0, 1.0));
                double a1 = Math.Acos(Clamp((-ab0 * bc0 - ab1 * bc1 - ab2 * bc2) / (lab * lbc), -1.0, 1.0));
                double a2 = Larger(0.0, Math.PI - a0 - a1);

                AddNormal(vertexNormals, (int)weld[t * 3] * 3, nx * a0, ny * a0, nz * a0);
                AddNormal(vertexNormals, (int)weld[t * 3 + 1] * 3, nx * a1, ny * a1, nz * a1);
                AddNormal(vertexNormals, (int)weld[t * 3 + 2] * 3, nx * a2, ny * a2, nz * a2);
                AddNormal(edgeNormals, (int)edge[t * 3] * 3, nx, ny, nz);
                AddNormal(edgeNormals, (int)edge[t * 3 + 1] * 3, nx, ny, nz);
                AddNormal(edgeNormals, (int)edge[t * 3 + 2] * 3, nx, ny, nz);
            }
        }

        double fewest = Smaller(8.0, target);
        double shell = Smaller(0.5 * (longest / target), MaxShell);

        int sizeX = (int)(uint)Clamp(JsRound(e0 / longest * target), fewest, target);
        int sizeY = (int)(uint)Clamp(JsRound(e1 / longest * target), fewest, target);
        int sizeZ = (int)(uint)Clamp(JsRound(e2 / longest * target), fewest, target);

        double marginX = Larger(Larger(2.0 * e0 / Larger(sizeX - 4.0, 1.0), single ? 2.0 * shell : 0.0), 1e-3);
        double marginY = Larger(Larger(2.0 * e1 / Larger(sizeY - 4.0, 1.0), single ? 2.0 * shell : 0.0), 1e-3);
        double marginZ = Larger(Larger(2.0 * e2 / Larger(sizeZ - 4.0, 1.0), single ? 2.0 * shell : 0.0), 1e-3);

        double minX = low0 - marginX, maxX = high0 + marginX;
        double minY = low1 - marginY, maxY = high1 + marginY;
        double minZ = low2 - marginZ, maxZ = high2 + marginZ;
        double spanX = maxX - minX, spanY = maxY - minY, spanZ = maxZ - minZ;

        double farthest = 0.0;
        farthest = Larger(farthest, Larger(Math.Abs(minX), Math.Abs(maxX)));
        farthest = Larger(farthest, Larger(Math.Abs(minY), Math.Abs(maxY)));
        farthest = Larger(farthest, Larger(Math.Abs(minZ), Math.Abs(maxZ)));
        double maxDistance = JsHypot(spanX, spanY, spanZ);

        double slack = farthest * Math.ScaleB(1.0, -46);
        var wholeTree = new BvhTree(vertices, slack);
        wholeTree.Grow(double.PositiveInfinity);
        BvhTree tree = wholeTree;

        double pieceLen = longest / target;
        if (wholeTree.Cuts(pieceLen))
        {
            double looks = LooksOf(wholeTree, sizeX, sizeY, sizeZ, minX, minY, minZ, spanX, spanY, spanZ);
            if (looks > ManyLooks)
            {
                var cutTree = new BvhTree(vertices, slack);
                cutTree.Grow(pieceLen);
                if (LooksOf(cutTree, sizeX, sizeY, sizeZ, minX, minY, minZ, spanX, spanY, spanZ) < looks)
                    tree = cutTree;
            }
        }

        uint[] voxels = new uint[sizeX * sizeY * sizeZ];
        uint near = 0;
        bool hasUvs = !uvs.IsEmpty;
        for (int iz = 0; iz < sizeZ; iz++)
        {
            double pz = minZ + ((iz + 0.5) / sizeZ) * spanZ;
            for (int iy = 0; iy < sizeY; iy++)
            {
                double py = minY + ((iy + 0.5) / sizeY) * spanY;
                int rowBase = (iz * sizeY + iy) * sizeX;
                for (int ix = 0; ix < sizeX; ix++)
                {
                    double px = minX + ((ix + 0.5) / sizeX) * spanX;
                    Hit hit = tree.Nearest(px, py, pz, near);
                    if (hit.Triangle == None)
                    {
                        voxels[rowBase + ix] = PackVoxel(maxDistance, maxDistance, 0.0, 0.0);
                        continue;
                    }

                    uint t = near = hit.Triangle;
                    double distance = Math.Sqrt(hit.Squared);
                    double value = distance - shell;
                    if (!single)
                    {
                        double nx, ny, nz;
                        if (hit.Feature == 0)
                        {
                            int vAt = (int)t * 9;
                            FaceNormal(vertices, vAt, vAt + 3, vAt + 6, out nx, out ny, out nz);
                            nx = (float)nx;
                            ny = (float)ny;
                            nz = (float)nz;
                        }
                        else if (hit.Feature <= 3)
                        {
                            int eAt = (int)edge[t * 3 + hit.Feature - 1] * 3;
                            nx = edgeNormals[eAt];
                            ny = edgeNormals[eAt + 1];
                            nz = edgeNormals[eAt + 2];
                        }
                        else
                        {
                            int wAt = (int)weld[t * 3 + hit.Feature - 4] * 3;
                            nx = vertexNormals[wAt];
                            ny = vertexNormals[wAt + 1];
                            nz = vertexNormals[wAt + 2];
                        }
                        double side = (px - hit.Qx) * nx + (py - hit.Qy) * ny + (pz - hit.Qz) * nz;
                        bool doubtful = openRatio > 0.0 || Math.Abs(side) <= 1e-6 * distance * JsHypot(nx, ny, nz);
                        bool inside = count <= MaxWound && doubtful ? IsWound(px, py, pz, vertices) : side < 0.0;
                        value = inside ? -distance : distance;
                    }

                    double u = 0.0, v = 0.0;
                    if (hasUvs)
                    {
                        int srcBase = (int)source[t] * 3;
                        uint i0 = indices[srcBase], i1 = indices[srcBase + 1], i2 = indices[srcBase + 2];
                        if (i0 < uvCount && i1 < uvCount && i2 < uvCount)
                        {
                            int u0 = (int)i0 * 2, u1 = (int)i1 * 2, u2 = (int)i2 * 2;
                            u = hit.W0 * uvs[u0] + hit.W1 * uvs[u1] + hit.W2 * uvs[u2];
                            v = hit.W0 * uvs[u0 + 1] + hit.W1 * uvs[u1 + 1] + hit.W2 * uvs[u2 + 1];
                        }
                    }

                    voxels[rowBase + ix] = PackVoxel(value, maxDistance, u, v);
                }
            }
        }

        return new MeshSdfResult(minX, minY, minZ, maxX, maxY, maxZ, sizeX, sizeY, sizeZ, maxDistance, single ? 1u : 0u, voxels);
    }

    /// <summary>Unpacks a baked voxel word into signed distance and closest-surface UV0.</summary>
    public static (double Distance, double U, double V) UnpackVoxel(uint voxel, double maxDistance)
    {
        int raw = unchecked((short)(voxel & 0xffffu));
        double dist = (Math.Max(-32767, raw) / 32767.0) * maxDistance;
        double u = ((voxel >> 16) & 0xffu) / 255.0;
        double v = ((voxel >> 24) & 0xffu) / 255.0;
        return (dist, u, v);
    }

    private static double LooksOf(
        BvhTree tree,
        int nx, int ny, int nz,
        double minX, double minY, double minZ,
        double spanX, double spanY, double spanZ)
    {
        ulong looks = 0;
        uint near = 0;
        uint points = 0;
        for (int iz = 0; iz < nz; iz += SampleStep)
        {
            double pz = minZ + ((iz + 0.5) / nz) * spanZ;
            for (int iy = 0; iy < ny; iy += SampleStep)
            {
                double py = minY + ((iy + 0.5) / ny) * spanY;
                for (int ix = 0; ix < nx; ix += SampleStep, points++)
                {
                    double px = minX + ((ix + 0.5) / nx) * spanX;
                    uint t = tree.Nearest(px, py, pz, near).Triangle;
                    if (t == None)
                        continue;
                    near = t;
                    ulong before = tree.Looked;
                    tree.Nearest(px, py, pz, near);
                    looks += tree.Looked - before;
                }
            }
        }
        return (double)looks / points;
    }

    private static void AddNormal(double[] target, int at, double x, double y, double z)
    {
        target[at] += x;
        target[at + 1] += y;
        target[at + 2] += z;
    }

    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
    private static double Larger(double a, double b) => a > b ? a : b;
    private static double Smaller(double a, double b) => a < b ? a : b;
    // Matches pmax / pmin semantics on NaN (keeps `a` when `b` is NaN).
    private static double Largest(double a, double b) => a < b ? b : a;
    private static double Smallest(double a, double b) => b < a ? b : a;
    private static double JsRound(double v) => MipmapGenerator.JsRound(v);

    private static double JsHypot(double a, double b, double c)
    {
        double v0 = Math.Abs(a), v1 = Math.Abs(b), v2 = Math.Abs(c);
        double most = Larger(v0, Larger(v1, v2));
        if (most == 0.0)
            return 0.0;
        double sum = 0.0, lost = 0.0;
        KahanSquare(v0 / most, ref sum, ref lost);
        KahanSquare(v1 / most, ref sum, ref lost);
        KahanSquare(v2 / most, ref sum, ref lost);
        return Math.Sqrt(sum) * most;
    }

    private static void KahanSquare(double n, ref double sum, ref double lost)
    {
        double add = n * n - lost;
        double next = sum + add;
        lost = (next - sum) - add;
        sum = next;
    }

    private static uint UvByte(double v)
    {
        if (!double.IsFinite(v))
            return 0u;
        double positive = v - Math.Truncate(v) + 1.0;
        double wrapped = v >= 0.0 && v <= 1.0 ? v : positive - Math.Truncate(positive);
        return (uint)(int)JsRound(Clamp(wrapped, 0.0, 1.0) * 255.0) & 255u;
    }

    private static uint PackVoxel(double distance, double maxDistance, double u, double v)
    {
        int d = (int)JsRound(Clamp(distance / maxDistance, -1.0, 1.0) * 32767.0);
        return (unchecked((uint)d) & 0xffffu) | (UvByte(u) << 16) | (UvByte(v) << 24);
    }

    private static ulong Mix(ulong h, ulong v)
    {
        h = unchecked((h ^ v) * 0x9e3779b97f4a7c15ul);
        return h ^ (h >> 32);
    }

    private static void HeapSort<T>(int start, int count, T[] items, Func<int, int, bool> before)
    {
        void Sift(int at, int end)
        {
            for (; ; )
            {
                int child = 2 * at + 1;
                if (child >= end)
                    return;
                if (child + 1 < end && before(start + child, start + child + 1))
                    child++;
                if (!before(start + at, start + child))
                    return;
                (items[start + at], items[start + child]) = (items[start + child], items[start + at]);
                at = child;
            }
        }

        for (int i = count / 2; i-- > 0;)
            Sift(i, count);
        for (int i = count; i-- > 1;)
        {
            (items[start], items[start + i]) = (items[start + i], items[start]);
            Sift(0, i);
        }
    }

    private static uint NumberBySorting(uint[] ids, Func<uint, uint, int> compare)
    {
        int n = ids.Length;
        uint[] sorted = new uint[n];
        for (int i = 0; i < n; i++)
            sorted[i] = (uint)i;

        HeapSort(0, n, sorted, (a, b) =>
        {
            int way = compare(sorted[a], sorted[b]);
            return way != 0 ? way < 0 : sorted[a] < sorted[b];
        });

        for (int i = 0; i < n; i++)
        {
            bool same = i > 0 && compare(sorted[i - 1], sorted[i]) == 0;
            ids[sorted[i]] = same ? ids[sorted[i - 1]] : sorted[i];
        }
        uint count = 0;
        for (uint item = 0; item < (uint)n; item++)
            ids[item] = ids[item] == item ? count++ : ids[ids[item]];
        return count;
    }

    private static uint Number(uint[] ids, ulong expected, Func<uint, ulong> hash, Func<uint, uint, int> compare)
    {
        ulong capacity = 16;
        ulong target = expected * 2ul;
        while (capacity < target)
            capacity *= 2ul;
        if (capacity > (ulong)Array.MaxLength)
            throw new InvalidDataException("it needs more memory than there is");
        uint[] slots = new uint[capacity];
        Array.Fill(slots, None);
        ulong collisions = 0;
        ulong maxCollisions = (ulong)ids.Length * 8ul;
        uint count = 0;

        for (uint item = 0; item < (uint)ids.Length; item++)
        {
            if ((ulong)count * 2ul >= (ulong)slots.Length)
            {
                uint[] old = slots;
                slots = new uint[old.Length * 2];
                Array.Fill(slots, None);
                ulong mask = (ulong)(slots.Length - 1);
                for (int i = 0; i < old.Length; i++)
                {
                    uint existing = old[i];
                    if (existing == None)
                        continue;
                    int s = (int)(hash(existing) & mask);
                    while (slots[s] != None)
                    {
                        collisions++;
                        s = (s + 1) & (slots.Length - 1);
                    }
                    slots[s] = existing;
                }
            }

            int slot = (int)(hash(item) & (ulong)(slots.Length - 1));
            while (slots[slot] != None && compare(slots[slot], item) != 0)
            {
                collisions++;
                slot = (slot + 1) & (slots.Length - 1);
            }
            if (collisions > maxCollisions)
                return NumberBySorting(ids, compare);

            if (slots[slot] == None)
            {
                slots[slot] = item;
                ids[item] = count++;
            }
            else
            {
                ids[item] = ids[slots[slot]];
            }
        }
        return count;
    }

    private static bool FaceNormal(
        ReadOnlySpan<float> coords, int a, int b, int c,
        out double nx, out double ny, out double nz)
    {
        double e0 = (double)coords[b] - coords[a];
        double e1 = (double)coords[b + 1] - coords[a + 1];
        double e2 = (double)coords[b + 2] - coords[a + 2];
        double f0 = (double)coords[c] - coords[a];
        double f1 = (double)coords[c + 1] - coords[a + 1];
        double f2 = (double)coords[c + 2] - coords[a + 2];
        nx = e1 * f2 - e2 * f1;
        ny = e2 * f0 - e0 * f2;
        nz = e0 * f1 - e1 * f0;
        double length = JsHypot(nx, ny, nz);
        if (length < 1e-12)
            return false;
        nx /= length;
        ny /= length;
        nz /= length;
        return true;
    }

    private struct Hit
    {
        public double Squared;
        public double Qx, Qy, Qz;
        public double W0, W1, W2;
        public uint Triangle;
        public uint Feature;

        public static Hit Empty => new() { Squared = double.PositiveInfinity, Triangle = None };
    }

    private static void Closest(double px, double py, double pz, float[] vertices, int o, uint t, ref Hit hit)
    {
        double ax = vertices[o], ay = vertices[o + 1], az = vertices[o + 2];
        double bx = vertices[o + 3], by = vertices[o + 4], bz = vertices[o + 5];
        double cx = vertices[o + 6], cy = vertices[o + 7], cz = vertices[o + 8];
        double abx = bx - ax, aby = by - ay, abz = bz - az;
        double acx = cx - ax, acy = cy - ay, acz = cz - az;
        double apx = px - ax, apy = py - ay, apz = pz - az;
        double bpx = px - bx, bpy = py - by, bpz = pz - bz;
        double cpx = px - cx, cpy = py - cy, cpz = pz - cz;
        double d1 = abx * apx + aby * apy + abz * apz;
        double d2 = acx * apx + acy * apy + acz * apz;
        double d3 = abx * bpx + aby * bpy + abz * bpz;
        double d4 = acx * bpx + acy * bpy + acz * bpz;
        double d5 = abx * cpx + aby * cpy + abz * cpz;
        double d6 = acx * cpx + acy * cpy + acz * cpz;
        double va = d3 * d6 - d5 * d4;
        double vb = d5 * d2 - d1 * d6;
        double vc = d1 * d4 - d3 * d2;

        double qx, qy, qz, w0, w1, w2;
        uint feature;
        if (d1 <= 0.0 && d2 <= 0.0)
        {
            qx = ax; qy = ay; qz = az; w0 = 1.0; w1 = 0.0; w2 = 0.0; feature = 4;
        }
        else if (d3 >= 0.0 && d4 <= d3)
        {
            qx = bx; qy = by; qz = bz; w0 = 0.0; w1 = 1.0; w2 = 0.0; feature = 5;
        }
        else if (vc <= 0.0 && d1 >= 0.0 && d3 <= 0.0)
        {
            double v = d1 / (d1 - d3);
            qx = ax + v * abx; qy = ay + v * aby; qz = az + v * abz;
            w0 = 1.0 - v; w1 = v; w2 = 0.0; feature = 1;
        }
        else if (d6 >= 0.0 && d5 <= d6)
        {
            qx = cx; qy = cy; qz = cz; w0 = 0.0; w1 = 0.0; w2 = 1.0; feature = 6;
        }
        else if (vb <= 0.0 && d2 >= 0.0 && d6 <= 0.0)
        {
            double w = d2 / (d2 - d6);
            qx = ax + w * acx; qy = ay + w * acy; qz = az + w * acz;
            w0 = 1.0 - w; w1 = 0.0; w2 = w; feature = 3;
        }
        else if (va <= 0.0 && d4 - d3 >= 0.0 && d5 - d6 >= 0.0)
        {
            double w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            qx = bx + w * (cx - bx); qy = by + w * (cy - by); qz = bz + w * (cz - bz);
            w0 = 0.0; w1 = 1.0 - w; w2 = w; feature = 2;
        }
        else
        {
            double denom = 1.0 / (va + vb + vc);
            double v = vb * denom;
            double w = vc * denom;
            qx = ax + abx * v + acx * w;
            qy = ay + aby * v + acy * w;
            qz = az + abz * v + acz * w;
            w0 = 1.0 - v - w; w1 = v; w2 = w; feature = 0;
        }

        double dx = px - qx, dy = py - qy, dz = pz - qz;
        double squared = dx * dx + dy * dy + dz * dz;
        if (squared < hit.Squared || (squared == hit.Squared && t < hit.Triangle))
        {
            hit.Squared = squared;
            hit.Qx = qx; hit.Qy = qy; hit.Qz = qz;
            hit.W0 = w0; hit.W1 = w1; hit.W2 = w2;
            hit.Triangle = t;
            hit.Feature = feature;
        }
    }

    private static double WindingSum(double px, double py, double pz, float[] vertices)
    {
        double sum = 0.0;
        for (int at = 0; at < vertices.Length; at += 9)
        {
            double ax = vertices[at] - px, ay = vertices[at + 1] - py, az = vertices[at + 2] - pz;
            double bx = vertices[at + 3] - px, by = vertices[at + 4] - py, bz = vertices[at + 5] - pz;
            double cx = vertices[at + 6] - px, cy = vertices[at + 7] - py, cz = vertices[at + 8] - pz;
            double la = JsHypot(ax, ay, az), lb = JsHypot(bx, by, bz), lc = JsHypot(cx, cy, cz);
            if (la < 1e-12 || lb < 1e-12 || lc < 1e-12)
                continue;
            double num = ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx);
            double den = la * lb * lc
                + (ax * bx + ay * by + az * bz) * lc
                + (bx * cx + by * cy + bz * cz) * la
                + (cx * ax + cy * ay + cz * az) * lb;
            sum += 2.0 * Math.Atan2(num, den);
        }
        return sum / (4.0 * Math.PI);
    }

    private static void AccumulateWindingLane(
        double px, double py, double pz, float[] vertices, int at, bool active,
        ref double re, ref double im, ref long turns)
    {
        double x = 1.0, y = 0.0;
        if (active)
        {
            double ax = vertices[at] - px, ay = vertices[at + 1] - py, az = vertices[at + 2] - pz;
            double bx = vertices[at + 3] - px, by = vertices[at + 4] - py, bz = vertices[at + 5] - pz;
            double cx = vertices[at + 6] - px, cy = vertices[at + 7] - py, cz = vertices[at + 8] - pz;
            double la = Math.Sqrt(ax * ax + ay * ay + az * az);
            double lb = Math.Sqrt(bx * bx + by * by + bz * bz);
            double lc = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            double num = ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx);
            double den = la * lb * lc
                + (ax * bx + ay * by + az * bz) * lc
                + (bx * cx + by * cy + bz * cz) * la
                + (cx * ax + cy * ay + cz * az) * lb;
            double len = Math.Sqrt(den * den + num * num);
            if (la >= 1e-12 && lb >= 1e-12 && lc >= 1e-12 && len > 0.0 && len < double.PositiveInfinity)
            {
                x = den / len;
                y = num / len;
            }
        }
        double nextRe = re * x - im * y;
        double nextIm = re * y + im * x;
        bool was = im >= 0.0;
        bool isNow = nextIm >= 0.0;
        if (isNow && !was && y < 0.0)
            turns--;
        if (was && !isNow && y > 0.0)
            turns++;
        re = nextRe;
        im = nextIm;
    }

    private static double WindingProduct(double px, double py, double pz, float[] vertices)
    {
        double re0 = 1.0, im0 = 0.0, re1 = 1.0, im1 = 0.0;
        long turns0 = 0, turns1 = 0;
        int count = vertices.Length / 9;
        for (int t = 0; t < count; t += 2)
        {
            AccumulateWindingLane(px, py, pz, vertices, t * 9, true, ref re0, ref im0, ref turns0);
            if (t + 1 < count)
                AccumulateWindingLane(px, py, pz, vertices, (t + 1) * 9, true, ref re1, ref im1, ref turns1);
            else
                AccumulateWindingLane(px, py, pz, vertices, t * 9, false, ref re1, ref im1, ref turns1);
        }
        double angle = (Math.Atan2(im0, re0) + 2.0 * Math.PI * turns0)
                     + (Math.Atan2(im1, re1) + 2.0 * Math.PI * turns1);
        return 2.0 * angle / (4.0 * Math.PI);
    }

    private static bool IsWound(double px, double py, double pz, float[] vertices)
    {
        double winding = WindingProduct(px, py, pz, vertices);
        if (Math.Abs(winding - 0.5) < 1e-6)
            winding = WindingSum(px, py, pz, vertices);
        return winding > 0.5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public float Min0, Min1, Min2;
        public float Max0, Max1, Max2;

        public static Box Empty => new()
        {
            Min0 = float.PositiveInfinity, Min1 = float.PositiveInfinity, Min2 = float.PositiveInfinity,
            Max0 = float.NegativeInfinity, Max1 = float.NegativeInfinity, Max2 = float.NegativeInfinity,
        };

        public readonly float GetMin(int k) => k == 0 ? Min0 : k == 1 ? Min1 : Min2;
        public readonly float GetMax(int k) => k == 0 ? Max0 : k == 1 ? Max1 : Max2;

        public void Add(int k, float low, float high)
        {
            if (k == 0)
            {
                if (low < Min0) Min0 = low;
                if (high > Max0) Max0 = high;
            }
            else if (k == 1)
            {
                if (low < Min1) Min1 = low;
                if (high > Max1) Max1 = high;
            }
            else
            {
                if (low < Min2) Min2 = low;
                if (high > Max2) Max2 = high;
            }
        }

        public void AddOutwards(int k, double low, double high)
        {
            float down = (float)low;
            float up = (float)high;
            Add(k, down > low ? MathF.BitDecrement(down) : down, up < high ? MathF.BitIncrement(up) : up);
        }

        public readonly double Side(int k) => (double)GetMax(k) - GetMin(k);
        public readonly double Volume() => Side(0) * Side(1) * Side(2);
        public readonly double Surface() => Side(0) * Side(1) + Side(1) * Side(2) + Side(2) * Side(0);
    }

    private struct Frame
    {
        public double Side0, Side1, Side2;
        public double Normal0, Normal1, Normal2;
        public float From0, From1, From2;
        public bool Used;

        public readonly double Height(float[] vertices, int at) =>
            (vertices[at] - (double)From0) * Normal0
            + (vertices[at + 1] - (double)From1) * Normal1
            + (vertices[at + 2] - (double)From2) * Normal2;

        public readonly void To(double px, double py, double pz, out double o0, out double o1, out double o2)
        {
            double d0 = px - From0;
            double d1 = py - From1;
            double d2 = pz - From2;
            o0 = d0 * Side0 + d1 * Side1 + d2 * Side2;
            o1 = d0 * Normal0 + d1 * Normal1 + d2 * Normal2;
            o2 = d0 * (Normal1 * Side2 - Normal2 * Side1)
               + d1 * (Normal2 * Side0 - Normal0 * Side2)
               + d2 * (Normal0 * Side1 - Normal1 * Side0);
        }
    }

    [InlineArray(4)]
    private struct Float4
    {
        private float _element0;
    }

    [InlineArray(4)]
    private struct Int4
    {
        private int _element0;
    }

    private struct Node
    {
        public Float4 Min0, Min1, Min2;
        public Float4 Max0, Max1, Max2;
        public Frame Frame;
        public Int4 Child;
    }

    private struct Entry
    {
        public Box Box;
        public uint Triangle;
    }

    private struct Part
    {
        public int Start, Count;
        public readonly int End => Start + Count;
    }

    private sealed class BvhTree(float[] vertices, double slack)
    {
        private const int FewTriangles = 16;
        private const int MaxHalvings = 48;
        private const int MaxStack = (MaxHalvings + 32) * 3 + 4;
        private const double Crowded = 4.0;
        private const double Coincident = 16.0;
        private const int PiecesPerTriangle = 3;
        private const double MostPieces = 4_000_000.0;

        private readonly float[] _vertices = vertices;
        private readonly double _slack = slack;
        private uint[] _order = [];
        private readonly float[][] _corners = new float[9][];
        private Node[] _nodes = [];
        private int _nodeCount;
        private int _root = NoChild;
        private Entry[] _entries = [];
        public ulong Looked;

        private static int LeafOf(int start, int count) => ~((start << 2) | (count - 1));
        private static int CornerOffset(uint triangle, int c) => ((int)triangle * 3 + c) * 3;

        public bool Cuts(double piece)
        {
            int triCount = _vertices.Length / 9;
            for (int t = 0; t < triCount; t++)
            {
                if (PiecesOf(_vertices, t * 9, piece) > 1)
                    return true;
            }
            return false;
        }

        public void Grow(double piece)
        {
            int triangles = _vertices.Length / 9;
            ulong most = (ulong)triangles + (ulong)Smaller((double)triangles * PiecesPerTriangle + 1000.0, MostPieces);
            ulong all = 0;
            for (; ; piece *= 1.5, all = 0)
            {
                for (int t = 0; t < triangles; t++)
                    all += PiecesOf(_vertices, t * 9, piece);
                if (all <= most)
                    break;
            }

            if (all + 3ul > (ulong)Array.MaxLength)
                throw new InvalidDataException("it needs more memory than there is");
            int count = (int)all;
            _entries = new Entry[count];
            int at = 0;
            for (int t = 0; t < triangles; t++)
            {
                int pieces = (int)PiecesOf(_vertices, t * 9, piece);
                for (int i = 0; i < pieces; i++)
                    _entries[at++] = new Entry { Box = BoxOf(_vertices, t * 9, i, pieces), Triangle = (uint)t };
            }

            _nodes = new Node[count / 7 + 4];
            Box box = Box.Empty;
            double surface = 0.0;
            _root = Build(new Part { Start = 0, Count = count }, 0, ref box, ref surface);

            _order = new uint[count];
            for (int i = 0; i < count; i++)
                _order[i] = _entries[i].Triangle;
            _entries = [];

            for (int c = 0; c < 9; c++)
                _corners[c] = new float[count + 3];
            for (int i = 0; i < count; i++)
            {
                int src = (int)_order[i] * 9;
                for (int c = 0; c < 9; c++)
                    _corners[c][i] = _vertices[src + c];
            }
        }

        private static uint PiecesOf(float[] v, int o, double piece)
        {
            Box box = Box.Empty;
            for (int c = 0; c < 9; c++)
                box.Add(c % 3, v[o + c], v[o + c]);
            double x = box.Side(0), y = box.Side(1), z = box.Side(2);
            double longest = Larger(x, Larger(y, z));
            if (longest < 2.0 * piece || x + y + z - longest - Smaller(x, Smaller(y, z)) < piece)
                return 1u;
            double normal = 0.0;
            for (int k = 0; k < 3; k++)
            {
                int i = (k + 1) % 3, j = (k + 2) % 3;
                double n = ((double)v[o + 3 + i] - v[o + i]) * ((double)v[o + 6 + j] - v[o + j])
                         - ((double)v[o + 3 + j] - v[o + j]) * ((double)v[o + 6 + i] - v[o + i]);
                normal += n * n;
            }
            return Math.Sqrt(normal) > piece * longest ? 1u : (uint)Smaller(longest / piece, 64.0);
        }

        private static Box BoxOf(float[] v, int o, int i, int pieces)
        {
            Box whole = Box.Empty;
            for (int c = 0; c < 9; c++)
                whole.Add(c % 3, v[o + c], v[o + c]);
            if (pieces == 1)
                return whole;
            Box box = Box.Empty;
            int axis = whole.Side(0) >= whole.Side(1) ? 0 : 1;
            if (whole.Side(2) > whole.Side(axis))
                axis = 2;
            double step = whole.Side(axis) / pieces;
            double from = whole.GetMin(axis) + i * step;
            double to = i + 1 == pieces ? whole.GetMax(axis) : whole.GetMin(axis) + (i + 1) * step;
            for (int c = 0; c < 3; c++)
            {
                int a = o + c * 3;
                int b = o + ((c + 1) % 3) * 3;
                float aa = v[a + axis], ba = v[b + axis];
                if (aa >= from && aa <= to)
                {
                    for (int k = 0; k < 3; k++)
                        box.Add(k, v[a + k], v[a + k]);
                }
                for (int e = 0; e < 2; e++)
                {
                    double end = e == 0 ? from : to;
                    if ((aa < end) == (ba < end))
                        continue;
                    double w = (end - aa) / ((double)ba - aa);
                    for (int k = 0; k < 3; k++)
                    {
                        double val = v[a + k] + w * ((double)v[b + k] - v[a + k]);
                        box.AddOutwards(k, val, val);
                    }
                }
            }
            return box;
        }

        private double Middle(int i, int k) =>
            (double)_entries[i].Box.GetMin(k) + _entries[i].Box.GetMax(k);

        private int CompareEntries(int a, int b)
        {
            ReadOnlySpan<byte> va = MemoryMarshal.AsBytes(_vertices.AsSpan((int)_entries[a].Triangle * 9, 9));
            ReadOnlySpan<byte> vb = MemoryMarshal.AsBytes(_vertices.AsSpan((int)_entries[b].Triangle * 9, 9));
            int way = va.SequenceCompareTo(vb);
            if (way != 0)
                return way;
            ReadOnlySpan<byte> ba = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref _entries[a].Box, 1));
            ReadOnlySpan<byte> bb = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref _entries[b].Box, 1));
            return ba.SequenceCompareTo(bb);
        }

        private void Distinct(ref Part part)
        {
            HeapSort(part.Start, part.Count, _entries, (a, b) =>
            {
                int way = CompareEntries(a, b);
                return way != 0 ? way < 0 : _entries[a].Triangle < _entries[b].Triangle;
            });
            int last = part.Start;
            int end = part.End;
            for (int i = part.Start + 1; i < end; i++)
            {
                if (CompareEntries(last, i) != 0)
                {
                    last++;
                    (_entries[last], _entries[i]) = (_entries[i], _entries[last]);
                }
            }
            part.Count = last + 1 - part.Start;
        }

        private int Halve(in Part part, double half, Func<int, double> value)
        {
            int left = part.Start, right = part.End;
            while (left < right)
            {
                if (value(left) < half)
                    left++;
                else
                {
                    right--;
                    (_entries[left], _entries[right]) = (_entries[right], _entries[left]);
                }
            }
            return left < part.End ? left - part.Start : 0;
        }

        private int Split(ref Part part, int depth)
        {
            double least0 = 0, least1 = 0, least2 = 0;
            double e0 = 0, e1 = 0, e2 = 0;
            double widest = 0.0;
            int end = part.End;
            for (int k = 0; k < 3; k++)
            {
                double low = double.PositiveInfinity, high = double.NegativeInfinity;
                Box all = Box.Empty;
                for (int i = part.Start; i < end; i++)
                {
                    double m = Middle(i, k);
                    low = Smaller(low, m);
                    high = Larger(high, m);
                    all.Add(k, _entries[i].Box.GetMin(k), _entries[i].Box.GetMax(k));
                }
                if (k == 0) { least0 = low; e0 = high - low; }
                else if (k == 1) { least1 = low; e1 = high - low; }
                else { least2 = low; e2 = high - low; }
                widest = Larger(widest, all.Side(k));
            }

            int axis = e0 >= e1 && e0 >= e2 ? 0 : e1 >= e2 ? 1 : 2;
            double eAxis = axis == 0 ? e0 : axis == 1 ? e1 : e2;
            double leastAxis = axis == 0 ? least0 : axis == 1 ? least1 : least2;

            if (eAxis == 0.0)
            {
                Distinct(ref part);
                if (part.Count <= 4)
                    return part.Count;
            }
            else if (depth < MaxHalvings && part.Count > FewTriangles)
            {
                if (eAxis * Coincident < widest && Tilt(part.Start + part.Count / 2, out Frame frame))
                {
                    double half = 0.0, most = 0.0;
                    int by = 0;
                    for (int c = 0; c < 3; c++)
                    {
                        double low = double.PositiveInfinity, high = double.NegativeInfinity;
                        for (int i = part.Start; i < end; i++)
                        {
                            double h = frame.Height(_vertices, CornerOffset(_entries[i].Triangle, c));
                            low = Smaller(low, h);
                            high = Larger(high, h);
                        }
                        if (high - low <= most)
                            continue;
                        most = high - low;
                        half = 0.5 * (low + high);
                        by = c;
                    }
                    int tiltedFirst = Halve(in part, half, i => frame.Height(_vertices, CornerOffset(_entries[i].Triangle, by)));
                    if (tiltedFirst != 0)
                        return tiltedFirst;
                }
                int axisFirst = Halve(in part, leastAxis + 0.5 * eAxis, i => Middle(i, axis));
                if (axisFirst != 0)
                    return axisFirst;
            }

            HeapSort(part.Start, part.Count, _entries, (a, b) =>
            {
                double x = Middle(a, axis), y = Middle(b, axis);
                return x != y ? x < y : _entries[a].Triangle < _entries[b].Triangle;
            });
            return part.Count > FewTriangles ? part.Count / 2 : (part.Count / 2 + 3) / 4 * 4;
        }

        private void Divide(Part part, int depth, int halvings, Span<Part> parts, ref int count)
        {
            int first = halvings != 0 && part.Count > 4 ? Split(ref part, depth) : part.Count;
            if (first == part.Count)
            {
                parts[count++] = part;
                return;
            }
            Divide(new Part { Start = part.Start, Count = first }, depth + 1, halvings - 1, parts, ref count);
            Divide(new Part { Start = part.Start + first, Count = part.Count - first }, depth + 1, halvings - 1, parts, ref count);
        }

        private bool Tilt(int entry, out Frame frame)
        {
            frame = default;
            int o = (int)_entries[entry].Triangle * 9;
            Span<double> sides = stackalloc double[9];
            Span<double> squared = stackalloc double[3];
            for (int c = 0; c < 3; c++)
            {
                int a = o + c * 3;
                int b = o + ((c + 1) % 3) * 3;
                double sq = 0.0;
                for (int k = 0; k < 3; k++)
                {
                    double s = (double)_vertices[b + k] - _vertices[a + k];
                    sides[c * 3 + k] = s;
                    sq += s * s;
                }
                squared[c] = sq;
            }
            int longest = squared[0] >= squared[1] ? 0 : 1;
            if (squared[2] > squared[longest])
                longest = 2;

            double len = Math.Sqrt(squared[longest]);
            double s0 = sides[longest * 3] / len;
            double s1 = sides[longest * 3 + 1] / len;
            double s2 = sides[longest * 3 + 2] / len;
            double n0 = sides[1] * sides[5] - sides[2] * sides[4];
            double n1 = sides[2] * sides[3] - sides[0] * sides[5];
            double n2 = sides[0] * sides[4] - sides[1] * sides[3];
            double unit = n0 * n0 + n1 * n1 + n2 * n2;
            double nLen = Math.Sqrt(unit);
            n0 /= nLen;
            n1 /= nLen;
            n2 /= nLen;
            double off = s0 * n0 + s1 * n1 + s2 * n2;
            if (!(Math.Abs(off) < 0.5))
                return false;

            n0 -= off * s0;
            n1 -= off * s1;
            n2 -= off * s2;
            double renorm = Math.Sqrt(n0 * n0 + n1 * n1 + n2 * n2);
            frame.Side0 = s0; frame.Side1 = s1; frame.Side2 = s2;
            frame.Normal0 = n0 / renorm; frame.Normal1 = n1 / renorm; frame.Normal2 = n2 / renorm;
            frame.From0 = _vertices[o + longest * 3];
            frame.From1 = _vertices[o + longest * 3 + 1];
            frame.From2 = _vertices[o + longest * 3 + 2];
            frame.Used = true;
            return true;
        }

        private Box BoxIn(in Frame frame, Part part)
        {
            double l0 = double.PositiveInfinity, l1 = double.PositiveInfinity, l2 = double.PositiveInfinity;
            double h0 = double.NegativeInfinity, h1 = double.NegativeInfinity, h2 = double.NegativeInfinity;
            int end = part.End;
            for (int i = part.Start; i < end; i++)
            {
                int o = (int)_entries[i].Triangle * 9;
                for (int c = 0; c < 3; c++)
                {
                    int p = o + c * 3;
                    frame.To(_vertices[p], _vertices[p + 1], _vertices[p + 2], out double a0, out double a1, out double a2);
                    l0 = Smaller(l0, a0); h0 = Larger(h0, a0);
                    l1 = Smaller(l1, a1); h1 = Larger(h1, a1);
                    l2 = Smaller(l2, a2); h2 = Larger(h2, a2);
                }
            }
            Box box = Box.Empty;
            box.AddOutwards(0, l0, h0);
            box.AddOutwards(1, l1, h1);
            box.AddOutwards(2, l2, h2);
            return box;
        }

        private int Build(Part whole, int depth, ref Box box, ref double surface)
        {
            if (whole.Count <= 4)
            {
                int end = whole.End;
                for (int i = whole.Start; i < end; i++)
                {
                    ref readonly Box eb = ref _entries[i].Box;
                    box.Add(0, eb.Min0, eb.Max0);
                    box.Add(1, eb.Min1, eb.Max1);
                    box.Add(2, eb.Min2, eb.Max2);
                    surface += eb.Surface();
                }
                return LeafOf(whole.Start, whole.Count);
            }

            Span<Part> parts = stackalloc Part[4];
            int count = 0;
            Divide(whole, depth, 2, parts, ref count);
            if (_nodeCount == _nodes.Length)
                Array.Resize(ref _nodes, _nodes.Length + _nodes.Length / 2);
            int me = _nodeCount++;

            Span<Box> boxes = stackalloc Box[4];
            Span<Box> tilted = stackalloc Box[4];
            Span<int> child = stackalloc int[4];
            for (int i = 0; i < 4; i++)
            {
                boxes[i] = Box.Empty;
                tilted[i] = Box.Empty;
                child[i] = NoChild;
            }

            double own = 0.0, volume = 0.0;
            for (int i = 0; i < count; i++)
            {
                child[i] = Build(parts[i], depth + 2, ref boxes[i], ref own);
                box.Add(0, boxes[i].Min0, boxes[i].Max0);
                box.Add(1, boxes[i].Min1, boxes[i].Max1);
                box.Add(2, boxes[i].Min2, boxes[i].Max2);
                volume += boxes[i].Volume();
            }
            surface += own;

            Frame frame = default;
            if ((whole.Count <= FewTriangles || own > Crowded * box.Surface()) && Tilt(parts[count / 2].Start, out frame))
            {
                double tiltedVolume = 0.0;
                for (int i = 0; i < count; i++)
                {
                    tilted[i] = BoxIn(in frame, parts[i]);
                    tiltedVolume += tilted[i].Volume();
                }
                frame.Used = tiltedVolume < volume;
            }

            ref Node node = ref _nodes[me];
            node.Frame = frame;
            for (int i = 0; i < 4; i++)
            {
                ref readonly Box best = ref (frame.Used ? ref tilted[i] : ref boxes[i]);
                node.Min0[i] = best.Min0; node.Max0[i] = best.Max0;
                node.Min1[i] = best.Min1; node.Max1[i] = best.Max1;
                node.Min2[i] = best.Min2; node.Max2[i] = best.Max2;
                node.Child[i] = child[i];
            }
            return me;
        }

        private uint OpenMask(int start, int count, double px, double py, double pz,
            double most, double behindMinusSq, double toX, double toY, double toZ)
        {
            uint result = 0;
            float[] c0 = _corners[0], c1 = _corners[1], c2 = _corners[2];
            float[] c3 = _corners[3], c4 = _corners[4], c5 = _corners[5];
            float[] c6 = _corners[6], c7 = _corners[7], c8 = _corners[8];

            for (int i = 0; i < count; i++)
            {
                int idx = start + i;
                double r00 = c0[idx] - px, r10 = c3[idx] - px, r20 = c6[idx] - px;
                double r01 = c1[idx] - py, r11 = c4[idx] - py, r21 = c7[idx] - py;
                double r02 = c2[idx] - pz, r12 = c5[idx] - pz, r22 = c8[idx] - pz;

                double dx = Largest(Largest(Smallest(Smallest(r00, r10), r20), -Largest(Largest(r00, r10), r20)), 0.0);
                double dy = Largest(Largest(Smallest(Smallest(r01, r11), r21), -Largest(Largest(r01, r11), r21)), 0.0);
                double dz = Largest(Largest(Smallest(Smallest(r02, r12), r22), -Largest(Largest(r02, r12), r22)), 0.0);
                double sq = dx * dx + dy * dy + dz * dz;
                if (sq > most)
                    continue;

                double f0 = r00 * toX + r01 * toY + r02 * toZ;
                double f1 = r10 * toX + r11 * toY + r12 * toZ;
                double f2 = r20 * toX + r21 * toY + r22 * toZ;
                if (Largest(Largest(f0, f1), f2) < behindMinusSq)
                    continue;

                double ab0 = r10 - r00, ab1 = r11 - r01, ab2 = r12 - r02;
                double ac0 = r20 - r00, ac1 = r21 - r01, ac2 = r22 - r02;
                double sides = (ab0 * ab0 + ac0 * ac0) + (ab1 * ab1 + ac1 * ac1) + (ab2 * ab2 + ac2 * ac2);
                double n0 = ab1 * ac2 - ab2 * ac1;
                double n1 = ab2 * ac0 - ab0 * ac2;
                double n2 = ab0 * ac1 - ab1 * ac0;
                double normal = n0 * n0 + n1 * n1 + n2 * n2;
                double height = n0 * r00 + n1 * r01 + n2 * r02;
                height = Largest(Largest(height, -height) - _slack * sides, 0.0);
                if (height * height > normal * most)
                    continue;

                result |= 1u << i;
            }
            return result;
        }

        public Hit Nearest(double px, double py, double pz, uint near)
        {
            Hit hit = Hit.Empty;
            Closest(px, py, pz, _vertices, (int)near * 9, near, ref hit);
            Narrow(px, py, pz, in hit, _slack, out double most, out double behindMinusSq, out double toX, out double toY, out double toZ);

            Span<int> stack = stackalloc int[MaxStack];
            Span<double> bound = stackalloc double[MaxStack];
            int top = 0;
            stack[top] = _root;
            bound[top++] = 0.0;
            ulong looks = 0;

            Span<double> sq = stackalloc double[4];
            while (top > 0)
            {
                top--;
                if (bound[top] > most)
                    continue;
                looks++;
                int at = stack[top];
                if (at >= 0)
                {
                    ref readonly Node node = ref _nodes[at];
                    double fx = px, fy = py, fz = pz;
                    if (node.Frame.Used)
                        node.Frame.To(px, py, pz, out fx, out fy, out fz);

                    uint open = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        double dx = Largest(Largest(node.Min0[i] - fx, fx - node.Max0[i]), 0.0);
                        double dy = Largest(Largest(node.Min1[i] - fy, fy - node.Max1[i]), 0.0);
                        double dz = Largest(Largest(node.Min2[i] - fz, fz - node.Max2[i]), 0.0);
                        double d = dx * dx + dy * dy + dz * dz;
                        sq[i] = d;
                        if (!(d > most))
                            open |= 1u << i;
                    }

                    int from = top;
                    if (top + 4 > MaxStack)
                        throw new InvalidDataException("its triangles nest too deeply");
                    while (open != 0)
                    {
                        int i = BitOperations.TrailingZeroCount(open);
                        open &= open - 1u;
                        int child = node.Child[i];
                        if (child == NoChild)
                            continue;
                        double d = sq[i];
                        int k = top++;
                        for (; k > from && bound[k - 1] < d; k--)
                        {
                            bound[k] = bound[k - 1];
                            stack[k] = stack[k - 1];
                        }
                        bound[k] = d;
                        stack[k] = child;
                    }
                    continue;
                }

                uint enc = (uint)~at;
                int start = (int)(enc >> 2);
                int count = (int)((enc & 3u) + 1u);
                uint some = OpenMask(start, count, px, py, pz, most, behindMinusSq, toX, toY, toZ);
                while (some != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(some);
                    some &= some - 1u;
                    uint t = _order[start + bit];
                    if (t == hit.Triangle)
                        continue;
                    Closest(px, py, pz, _vertices, (int)t * 9, t, ref hit);
                    if (hit.Triangle == t)
                        Narrow(px, py, pz, in hit, _slack, out most, out behindMinusSq, out toX, out toY, out toZ);
                }
            }

            Looked += looks;
            return hit;
        }

        private static void Narrow(
            double px, double py, double pz, in Hit hit, double slack,
            out double most, out double behindMinusSq, out double toX, out double toY, out double toZ)
        {
            double dist = Math.Sqrt(hit.Squared);
            double reach = dist + slack;
            most = reach * reach * (1.0 + 1e-12);
            behindMinusSq = -slack * dist - hit.Squared;
            toX = px - hit.Qx;
            toY = py - hit.Qy;
            toZ = pz - hit.Qz;
        }
    }
}
