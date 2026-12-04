using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Icicle.Types;

namespace Icicle.Core;

/// <summary>Local TRS transform value (rotation is a unit quaternion [x, y, z, w]).</summary>
public readonly record struct TransformData(Vector3 Translation, Vector4 Rotation, Vector3 Scale)
{
    public static TransformData Identity => new(Vector3.Zero, new Vector4(0f, 0f, 0f, 1f), Vector3.One);
}

/// <summary>
/// Double-precision affine transform math, SIMD 4-wide root propagation, Shepperd quaternion
/// decomposition, and local subtree recomputation.
/// </summary>
public static unsafe class TransformMath
{
    private static readonly uint RotationWMask = CoreComponents.Transform.Schema.GetField("rotation").Field.Mask![3];
    private static readonly uint ScaleXMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![0];
    private static readonly uint ScaleYMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![1];
    private static readonly uint ScaleZMask = CoreComponents.Transform.Schema.GetField("scale").Field.Mask![2];

    /// <summary>Composes unit quaternions [x, y, z, w], applying <paramref name="b"/> followed by <paramref name="a"/>.</summary>
    public static Vector4 MultiplyRotations(in Vector4 a, in Vector4 b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    /// <summary>Creates a Transform in the XY plane rotated by <paramref name="angle"/> radians about Z.</summary>
    public static TransformData Transform2D(float x, float y, float angle = 0f, float sx = 1f, float sy = 1f)
    {
        var half = angle * 0.5;
        return new TransformData(
            new Vector3(x, y, 0f),
            new Vector4(0f, 0f, (float)Math.Sin(half), (float)Math.Cos(half)),
            new Vector3(sx, sy, 1f));
    }

    /// <summary>Extracts rotation about Z in [-pi, pi] from a unit quaternion [x, y, z, w].</summary>
    public static float Angle2D(in Vector4 rotation)
    {
        var z = (double)rotation.Z;
        var w = (double)rotation.W;
        return (float)(w < 0.0 ? 2.0 * Math.Atan2(-z, -w) : 2.0 * Math.Atan2(z, w));
    }

    /// <summary>Computes a row-major 3x4 affine global matrix in double precision, narrowed to float.</summary>
    public static float[] GlobalMatrix(in TransformData transform, ReadOnlySpan<float> parent = default)
    {
        double x = transform.Rotation.X;
        double y = transform.Rotation.Y;
        double z = transform.Rotation.Z;
        double w = transform.Rotation.W;
        double sx = transform.Scale.X;
        double sy = transform.Scale.Y;
        double sz = transform.Scale.Z;
        double tx = transform.Translation.X;
        double ty = transform.Translation.Y;
        double tz = transform.Translation.Z;

        var b0 = (1.0 - 2.0 * (y * y + z * z)) * sx;
        var b1 = 2.0 * (x * y - w * z) * sy;
        var b2 = 2.0 * (x * z + w * y) * sz;
        var b4 = 2.0 * (x * y + w * z) * sx;
        var b5 = (1.0 - 2.0 * (x * x + z * z)) * sy;
        var b6 = 2.0 * (y * z - w * x) * sz;
        var b8 = 2.0 * (x * z - w * y) * sx;
        var b9 = 2.0 * (y * z + w * x) * sy;
        var b10 = (1.0 - 2.0 * (x * x + y * y)) * sz;

        if (parent.IsEmpty)
        {
            return
            [
                (float)b0, (float)b1, (float)b2, (float)tx,
                (float)b4, (float)b5, (float)b6, (float)ty,
                (float)b8, (float)b9, (float)b10, (float)tz,
            ];
        }

        double p0 = parent[0], p1 = parent[1], p2 = parent[2], p3 = parent[3];
        double p4 = parent[4], p5 = parent[5], p6 = parent[6], p7 = parent[7];
        double p8 = parent[8], p9 = parent[9], p10 = parent[10], p11 = parent[11];

        return
        [
            (float)(p0 * b0 + p1 * b4 + p2 * b8),
            (float)(p0 * b1 + p1 * b5 + p2 * b9),
            (float)(p0 * b2 + p1 * b6 + p2 * b10),
            (float)(p0 * tx + p1 * ty + p2 * tz + p3),
            (float)(p4 * b0 + p5 * b4 + p6 * b8),
            (float)(p4 * b1 + p5 * b5 + p6 * b9),
            (float)(p4 * b2 + p5 * b6 + p6 * b10),
            (float)(p4 * tx + p5 * ty + p6 * tz + p7),
            (float)(p8 * b0 + p9 * b4 + p10 * b8),
            (float)(p8 * b1 + p9 * b5 + p10 * b9),
            (float)(p8 * b2 + p9 * b6 + p10 * b10),
            (float)(p8 * tx + p9 * ty + p10 * tz + p11),
        ];
    }

    private static double Det3(ReadOnlySpan<double> m) =>
        m[0] * (m[5] * m[10] - m[6] * m[9]) -
        m[1] * (m[4] * m[10] - m[6] * m[8]) +
        m[2] * (m[4] * m[9] - m[5] * m[8]);

    /// <summary>
    /// Decomposes a row-major 3x4 world matrix under an optional parent via Shepperd's method.
    /// Drops shear, encodes reflection as negative <c>Scale.X</c>, and returns <see cref="Optional{T}.None"/>
    /// when either matrix has <c>|det| &lt; 1e-12</c>.
    /// </summary>
    public static Optional<TransformData> TransformUnder(
        ReadOnlySpan<float> world,
        ReadOnlySpan<float> parent = default)
    {
        Span<double> m = stackalloc double[12];
        for (var k = 0; k < 12; k++) m[k] = world[k];

        if (!parent.IsEmpty)
        {
            Span<double> p = stackalloc double[12];
            for (var k = 0; k < 12; k++) p[k] = parent[k];
            var dp = Det3(p);
            if (!(Math.Abs(dp) >= 1e-12)) return Optional<TransformData>.None;

            double a = p[0], b = p[1], c = p[2], tx = p[3];
            double e = p[4], f = p[5], g = p[6], ty = p[7];
            double h = p[8], i = p[9], j = p[10], tz = p[11];

            Span<double> inv = stackalloc double[12];
            inv[0] = (f * j - g * i) / dp;
            inv[1] = (c * i - b * j) / dp;
            inv[2] = (b * g - c * f) / dp;
            inv[3] = -(inv[0] * tx + inv[1] * ty + inv[2] * tz);
            inv[4] = (g * h - e * j) / dp;
            inv[5] = (a * j - c * h) / dp;
            inv[6] = (c * e - a * g) / dp;
            inv[7] = -(inv[4] * tx + inv[5] * ty + inv[6] * tz);
            inv[8] = (e * i - f * h) / dp;
            inv[9] = (b * h - a * i) / dp;
            inv[10] = (a * f - b * e) / dp;
            inv[11] = -(inv[8] * tx + inv[9] * ty + inv[10] * tz);

            Span<double> composed = stackalloc double[12];
            for (var r = 0; r < 12; r += 4)
            {
                double a0 = inv[r], a1 = inv[r + 1], a2 = inv[r + 2], a3 = inv[r + 3];
                for (var col = 0; col < 4; col++)
                {
                    var sum = a0 * m[col] + a1 * m[col + 4] + a2 * m[col + 8];
                    composed[r + col] = col == 3 ? sum + a3 : sum;
                }
            }
            composed.CopyTo(m);
        }

        var d = Det3(m);
        if (!(Math.Abs(d) >= 1e-12)) return Optional<TransformData>.None;

        var sx = Math.Sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]);
        var sy = Math.Sqrt(m[1] * m[1] + m[5] * m[5] + m[9] * m[9]);
        var sz = Math.Sqrt(m[2] * m[2] + m[6] * m[6] + m[10] * m[10]);
        if (d < 0.0) sx = -sx;

        double r00 = m[0] / sx, r10 = m[4] / sx, r20 = m[8] / sx;
        double r01 = m[1] / sy, r11 = m[5] / sy, r21 = m[9] / sy;
        double r02 = m[2] / sz, r12 = m[6] / sz, r22 = m[10] / sz;

        double qx, qy, qz, qw;
        var trace = r00 + r11 + r22;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            qx = (r21 - r12) / s;
            qy = (r02 - r20) / s;
            qz = (r10 - r01) / s;
            qw = s * 0.25;
        }
        else if (r00 > r11 && r00 > r22)
        {
            var s = Math.Sqrt(1.0 + r00 - r11 - r22) * 2.0;
            qx = s * 0.25;
            qy = (r01 + r10) / s;
            qz = (r02 + r20) / s;
            qw = (r21 - r12) / s;
        }
        else if (r11 > r22)
        {
            var s = Math.Sqrt(1.0 + r11 - r00 - r22) * 2.0;
            qx = (r01 + r10) / s;
            qy = s * 0.25;
            qz = (r12 + r21) / s;
            qw = (r02 - r20) / s;
        }
        else
        {
            var s = Math.Sqrt(1.0 + r22 - r00 - r11) * 2.0;
            qx = (r02 + r20) / s;
            qy = (r12 + r21) / s;
            qz = s * 0.25;
            qw = (r10 - r01) / s;
        }

        var norm = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw) * (qw < 0.0 ? -1.0 : 1.0);
        return new TransformData(
            new Vector3((float)m[3], (float)m[7], (float)m[11]),
            new Vector4((float)(qx / norm), (float)(qy / norm), (float)(qz / norm), (float)(qw / norm)),
            new Vector3((float)sx, (float)sy, (float)sz));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4(
        ref Vector128<float> r0,
        ref Vector128<float> r1,
        ref Vector128<float> r2,
        ref Vector128<float> r3)
    {
        if (Sse.IsSupported)
        {
            var t0 = Sse.UnpackLow(r0, r1);
            var t1 = Sse.UnpackHigh(r0, r1);
            var t2 = Sse.UnpackLow(r2, r3);
            var t3 = Sse.UnpackHigh(r2, r3);
            r0 = Sse.MoveLowToHigh(t0, t2);
            r1 = Sse.MoveHighToLow(t2, t0);
            r2 = Sse.MoveLowToHigh(t1, t3);
            r3 = Sse.MoveHighToLow(t3, t1);
            return;
        }
        var a0 = Vector128.Create(r0.GetElement(0), r1.GetElement(0), r2.GetElement(0), r3.GetElement(0));
        var a1 = Vector128.Create(r0.GetElement(1), r1.GetElement(1), r2.GetElement(1), r3.GetElement(1));
        var a2 = Vector128.Create(r0.GetElement(2), r1.GetElement(2), r2.GetElement(2), r3.GetElement(2));
        var a3 = Vector128.Create(r0.GetElement(3), r1.GetElement(3), r2.GetElement(3), r3.GetElement(3));
        r0 = a0;
        r1 = a1;
        r2 = a2;
        r3 = a3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> WidenToDouble(Vector128<float> v)
    {
        var (lo, hi) = Vector128.Widen(v);
        return Vector256.Create(lo, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> NarrowToFloat(Vector256<double> v) =>
        Vector128.Narrow(v.GetLower(), v.GetUpper());

    /// <summary>
    /// Computes <paramref name="count"/> root GlobalTransform 3x4 matrices directly from XOR-masked
    /// Transform columns (12 floats/row), processing 4 roots per iteration via Vector128/Vector256 SIMD
    /// in double precision before narrowing to float.
    /// </summary>
    public static void PlaceRootsSimd(float* transforms, float* globals, int count)
    {
        var rotWMask = Vector128.Create(RotationWMask);
        var sxMask = Vector128.Create(ScaleXMask);
        var syMask = Vector128.Create(ScaleYMask);
        var szMask = Vector128.Create(ScaleZMask);
        var one = Vector256.Create(1.0);
        var two = Vector256.Create(2.0);

        var i = 0;
        for (; i + 4 <= count; i += 4)
        {
            var t = transforms + i * 12;
            var g = globals + i * 12;

            var tx = Vector128.Load(t + 0);
            var ty = Vector128.Load(t + 12);
            var tz = Vector128.Load(t + 24);
            var tp = Vector128.Load(t + 36);
            Transpose4x4(ref tx, ref ty, ref tz, ref tp);

            var rx = Vector128.Load(t + 4);
            var ry = Vector128.Load(t + 16);
            var rz = Vector128.Load(t + 28);
            var rw = Vector128.Load(t + 40);
            Transpose4x4(ref rx, ref ry, ref rz, ref rw);
            rw = (rw.AsUInt32() ^ rotWMask).AsSingle();

            var sxv = Vector128.Load(t + 8);
            var syv = Vector128.Load(t + 20);
            var szv = Vector128.Load(t + 32);
            var spv = Vector128.Load(t + 44);
            Transpose4x4(ref sxv, ref syv, ref szv, ref spv);
            sxv = (sxv.AsUInt32() ^ sxMask).AsSingle();
            syv = (syv.AsUInt32() ^ syMask).AsSingle();
            szv = (szv.AsUInt32() ^ szMask).AsSingle();

            var x = WidenToDouble(rx);
            var y = WidenToDouble(ry);
            var z = WidenToDouble(rz);
            var w = WidenToDouble(rw);
            var sx = WidenToDouble(sxv);
            var sy = WidenToDouble(syv);
            var sz = WidenToDouble(szv);

            var xx = x * x;
            var yy = y * y;
            var zz = z * z;
            var xy = x * y;
            var xz = x * z;
            var yz = y * z;
            var wx = w * x;
            var wy = w * y;
            var wz = w * z;

            var o0 = NarrowToFloat((one - two * (yy + zz)) * sx);
            var o1 = NarrowToFloat(two * (xy - wz) * sy);
            var o2 = NarrowToFloat(two * (xz + wy) * sz);
            var o3 = tx;
            Transpose4x4(ref o0, ref o1, ref o2, ref o3);

            var o4 = NarrowToFloat(two * (xy + wz) * sx);
            var o5 = NarrowToFloat((one - two * (xx + zz)) * sy);
            var o6 = NarrowToFloat(two * (yz - wx) * sz);
            var o7 = ty;
            Transpose4x4(ref o4, ref o5, ref o6, ref o7);

            var o8 = NarrowToFloat(two * (xz - wy) * sx);
            var o9 = NarrowToFloat(two * (yz + wx) * sy);
            var o10 = NarrowToFloat((one - two * (xx + yy)) * sz);
            var o11 = tz;
            Transpose4x4(ref o8, ref o9, ref o10, ref o11);

            o0.Store(g + 0); o4.Store(g + 4); o8.Store(g + 8);
            o1.Store(g + 12); o5.Store(g + 16); o9.Store(g + 20);
            o2.Store(g + 24); o6.Store(g + 28); o10.Store(g + 32);
            o3.Store(g + 36); o7.Store(g + 40); o11.Store(g + 44);
        }

        for (; i < count; i++)
        {
            PlaceRootScalar(transforms + i * 12, globals + i * 12);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PlaceRootScalar(float* t, float* g)
    {
        var u = (uint*)t;
        double x = t[4];
        double y = t[5];
        double z = t[6];
        double w = BitConverter.UInt32BitsToSingle(u[7] ^ RotationWMask);
        double sx = BitConverter.UInt32BitsToSingle(u[8] ^ ScaleXMask);
        double sy = BitConverter.UInt32BitsToSingle(u[9] ^ ScaleYMask);
        double sz = BitConverter.UInt32BitsToSingle(u[10] ^ ScaleZMask);

        g[0] = (float)((1.0 - 2.0 * (y * y + z * z)) * sx);
        g[1] = (float)(2.0 * (x * y - w * z) * sy);
        g[2] = (float)(2.0 * (x * z + w * y) * sz);
        g[3] = t[0];
        g[4] = (float)(2.0 * (x * y + w * z) * sx);
        g[5] = (float)((1.0 - 2.0 * (x * x + z * z)) * sy);
        g[6] = (float)(2.0 * (y * z - w * x) * sz);
        g[7] = t[1];
        g[8] = (float)(2.0 * (x * z - w * y) * sx);
        g[9] = (float)(2.0 * (y * z + w * x) * sy);
        g[10] = (float)((1.0 - 2.0 * (x * x + y * y)) * sz);
        g[11] = t[2];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PlaceChildScalar(float* parent, float* t, float* g)
    {
        var u = (uint*)t;
        double x = t[4];
        double y = t[5];
        double z = t[6];
        double w = BitConverter.UInt32BitsToSingle(u[7] ^ RotationWMask);
        double sx = BitConverter.UInt32BitsToSingle(u[8] ^ ScaleXMask);
        double sy = BitConverter.UInt32BitsToSingle(u[9] ^ ScaleYMask);
        double sz = BitConverter.UInt32BitsToSingle(u[10] ^ ScaleZMask);

        var b0 = (1.0 - 2.0 * (y * y + z * z)) * sx;
        var b1 = 2.0 * (x * y - w * z) * sy;
        var b2 = 2.0 * (x * z + w * y) * sz;
        double b3 = t[0];
        var b4 = 2.0 * (x * y + w * z) * sx;
        var b5 = (1.0 - 2.0 * (x * x + z * z)) * sy;
        var b6 = 2.0 * (y * z - w * x) * sz;
        double b7 = t[1];
        var b8 = 2.0 * (x * z - w * y) * sx;
        var b9 = 2.0 * (y * z + w * x) * sy;
        var b10 = (1.0 - 2.0 * (x * x + y * y)) * sz;
        double b11 = t[2];

        for (var r = 0; r < 12; r += 4)
        {
            double a0 = parent[r], a1 = parent[r + 1], a2 = parent[r + 2], a3 = parent[r + 3];
            g[r] = (float)(a0 * b0 + a1 * b4 + a2 * b8);
            g[r + 1] = (float)(a0 * b1 + a1 * b5 + a2 * b9);
            g[r + 2] = (float)(a0 * b2 + a1 * b6 + a2 * b10);
            g[r + 3] = (float)(a0 * b3 + a1 * b7 + a2 * b11 + a3);
        }
    }

    private sealed class SubtreeScratch
    {
        public Entity[] Entities = new Entity[64];
        public int[] ParentSlots = new int[64];
        public float[] ParentMatrices = new float[12 * 64];
    }

    [ThreadStatic]
    private static SubtreeScratch? t_scratch;

    /// <summary>
    /// Recomputes GlobalTransforms of <paramref name="root"/> and all descendants without per-node heap allocations.
    /// Thread-safe via thread-static scratch buffers.
    /// </summary>
    public static void PlaceSubtree(
        Entity root,
        Query nodes,
        IHierarchy hierarchy,
        ReadOnlySpan<float> parent = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(hierarchy);

        var s = t_scratch ??= new SubtreeScratch();
        var top = 0;
        var parentCount = 0;

        void Push(Entity e, int parentSlot)
        {
            if (top == s.Entities.Length)
            {
                Array.Resize(ref s.Entities, top * 2);
                Array.Resize(ref s.ParentSlots, top * 2);
            }
            s.Entities[top] = e;
            s.ParentSlots[top] = parentSlot;
            top++;
        }

        if (!parent.IsEmpty)
        {
            parent[..12].CopyTo(s.ParentMatrices);
            parentCount = 1;
            Push(root, 0);
        }
        else
        {
            Push(root, -1);
        }

        var loc = new RowLocation();
        while (top > 0)
        {
            top--;
            var entity = s.Entities[top];
            var parentSlot = s.ParentSlots[top];
            parentCount = parentSlot + 1;

            if (!nodes.Locate(entity, ref loc) || loc.Chunk is null) continue;
            var chunk = loc.Chunk;
            var tSlot = chunk.Archetype.TransformSlot;
            var gSlot = chunk.Archetype.GlobalTransformSlot;
            if (tSlot < 0 || gSlot < 0) continue;

            var tPtr = chunk.ColumnFloatPtr(tSlot) + loc.Row * 12;
            var gPtr = chunk.ColumnFloatPtr(gSlot) + loc.Row * 12;
            if (parentSlot < 0)
            {
                PlaceRootScalar(tPtr, gPtr);
            }
            else
            {
                fixed (float* pm = s.ParentMatrices)
                {
                    PlaceChildScalar(pm + parentSlot * 12, tPtr, gPtr);
                }
            }

            if (!hierarchy.HasChildren(entity)) continue;
            var dst = parentCount * 12;
            if (s.ParentMatrices.Length < dst + 12)
            {
                Array.Resize(ref s.ParentMatrices, dst * 2 + 12);
            }
            new ReadOnlySpan<float>(gPtr, 12).CopyTo(s.ParentMatrices.AsSpan(dst, 12));
            var mySlot = parentCount++;
            hierarchy.ForEachChild(entity, child => Push(child, mySlot));
        }
    }
}

/// <summary>Registers Transform, GlobalTransform, the <c>icicle.transform</c> and <c>icicle.pose</c> sets, and sliced propagation.</summary>
public static unsafe class TransformPlugin
{
    public const string TransformSetId = "icicle.transform";
    public const string PoseSetId = "icicle.pose";
    public const string PropagateSystemId = "icicle.transform.propagate";

    public static SystemSetDefinition TransformSet { get; } = new(TransformSetId);
    public static SystemSetDefinition PoseSet { get; } = new(PoseSetId);

    private readonly struct VisitFrame(uint link, float* parent, bool dirty)
    {
        public readonly uint Link = link;
        public readonly float* Parent = parent;
        public readonly bool Dirty = dirty;
    }

    [ThreadStatic]
    private static VisitFrame[]? t_visitStack;

    public static SystemDefinition PropagateSystem { get; } = SystemDefinition.Define(
        PropagateSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [TransformSetId],
        before: [PoseSetId],
        paramsMap: new()
        {
            ["candidates"] = SystemParam.ParallelQuery(
                [QueryTerm.Opt(CoreComponents.ChildOf)],
                new QueryFilter(With: [CoreComponents.Transform, CoreComponents.GlobalTransform]),
                slicePartitions: 32),
            ["transforms"] = SystemParam.Query([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["movedRoots"] = SystemParam.Query([], new QueryFilter(Without: [CoreComponents.ChildOf], Changed: [CoreComponents.Transform])),
            ["movedChildren"] = SystemParam.Query([], new QueryFilter(With: [CoreComponents.ChildOf], Changed: [CoreComponents.Transform])),
            ["reparented"] = SystemParam.Query([], new QueryFilter(Changed: [CoreComponents.ChildOf])),
            ["orphaning"] = SystemParam.Query([], new QueryFilter(Without: [CoreComponents.Transform], Changed: [CoreComponents.GlobalTransform])),
            ["hierarchy"] = SystemParam.Hierarchy(),
        },
        run: ctx =>
        {
            var q = ctx.Query("candidates");
            var slices = ctx.CurrentSlice is { } only ? [only] : q.Slices(32);
            PropagateSlices(ctx, slices);
        },
        runSlices: PropagateSlices);

    private static void PropagateSlices(SystemContext ctx, IReadOnlyList<QuerySlice> slices)
    {
        var movedRoots = ctx.Query("movedRoots");
        var movedChildren = ctx.Query("movedChildren");
        var reparented = ctx.Query("reparented");
        var orphaning = ctx.Query("orphaning");
        var anyChildDirty = movedChildren.Any() || reparented.Any() || orphaning.Any();
        if (!anyChildDirty && !movedRoots.Any()) return;

        var world = ctx.InternalWorld;
        var tick = ctx.Tick;
        var rootsLast = movedRoots.LastRun;
        var movedLast = movedChildren.LastRun;
        var reparentedLast = reparented.LastRun;
        var orphaningLast = orphaning.LastRun;
        var placedAny = false;

        var stack = t_visitStack ??= new VisitFrame[256];

        void MarkGlobal(Chunk chunk, int gSlot)
        {
            var ticks = chunk.TicksPtr();
            if (ticks[gSlot] != tick) ticks[gSlot] = tick;
            placedAny = true;
        }

        void PlaceBelow(uint link, float* parentMat, bool belowDirty)
        {
            var depth = 0;
            for (;;)
            {
                if (link == 0)
                {
                    if (depth == 0) return;
                    var frame = stack[--depth];
                    link = frame.Link;
                    parentMat = frame.Parent;
                    belowDirty = frame.Dirty;
                }
                var idx = link - 1;
                uint first = 0;
                var moved = belowDirty;
                float* g = null;
                if (world.TryGetLocationByIndex(idx, out _, out var arch, out var chunk, out var row) &&
                    arch is not null && chunk is not null &&
                    arch.TransformSlot >= 0 && arch.GlobalTransformSlot >= 0)
                {
                    var ticks = chunk.TicksPtr();
                    if (!moved && arch.ChildOfSlot >= 0)
                    {
                        moved = Query.IsTickChanged(ticks[arch.TransformSlot], movedLast) ||
                                Query.IsTickChanged(ticks[arch.ChildOfSlot], reparentedLast);
                    }
                    g = chunk.ColumnFloatPtr(arch.GlobalTransformSlot) + row * 12;
                    if (moved)
                    {
                        TransformMath.PlaceChildScalar(parentMat, chunk.ColumnFloatPtr(arch.TransformSlot) + row * 12, g);
                        MarkGlobal(chunk, arch.GlobalTransformSlot);
                    }
                    first = world.FirstChildLink(idx);
                }
                var next = world.NextSiblingLink(idx);
                if (first != 0)
                {
                    if (next != 0)
                    {
                        if (depth == stack.Length)
                        {
                            Array.Resize(ref stack, stack.Length * 2);
                            t_visitStack = stack;
                        }
                        stack[depth++] = new VisitFrame(next, parentMat, belowDirty);
                    }
                    link = first;
                    parentMat = g;
                    belowDirty = moved;
                }
                else
                {
                    link = next;
                }
            }
        }

        foreach (var slice in slices)
        {
            if (slice.From >= slice.To) continue;
            var arch = slice.Archetype;
            var chunk = slice.Chunk;
            var entities = chunk.EntitiesPtr();
            var ts = chunk.ColumnFloatPtr(arch.TransformSlot);
            var gs = chunk.ColumnFloatPtr(arch.GlobalTransformSlot);
            var ticks = chunk.TicksPtr();

            if (arch.ChildOfSlot >= 0)
            {
                if (!anyChildDirty) continue;
                var parents = chunk.ColumnWordPtr(arch.ChildOfSlot);
                for (var i = slice.From; i < slice.To; i++)
                {
                    var pIdx = parents[i * 2];
                    var pGen = parents[i * 2 + 1];
                    var orphaned = false;
                    if (world.TryGetLocationByIndex(pIdx, out var liveGen, out var pArch, out var pChunk, out _) &&
                        liveGen == pGen && pArch is not null && pChunk is not null && pArch.GlobalTransformSlot >= 0)
                    {
                        if (pArch.TransformSlot >= 0) continue;
                        orphaned = Query.IsTickChanged(pChunk.TicksPtr()[pArch.GlobalTransformSlot], orphaningLast);
                    }
                    var dirty = orphaned ||
                                Query.IsTickChanged(ticks[arch.TransformSlot], movedLast) ||
                                Query.IsTickChanged(ticks[arch.ChildOfSlot], reparentedLast);
                    if (dirty)
                    {
                        TransformMath.PlaceRootScalar(ts + i * 12, gs + i * 12);
                        MarkGlobal(chunk, arch.GlobalTransformSlot);
                    }
                    var first = world.FirstChildLink(entities[i].Index);
                    if (first != 0) PlaceBelow(first, gs + i * 12, dirty);
                }
                continue;
            }

            var rootDirty = Query.IsTickChanged(ticks[arch.TransformSlot], rootsLast);
            if (!rootDirty && !anyChildDirty) continue;
            if (rootDirty)
            {
                MarkGlobal(chunk, arch.GlobalTransformSlot);
                TransformMath.PlaceRootsSimd(ts + slice.From * 12, gs + slice.From * 12, slice.To - slice.From);
            }
            for (var i = slice.From; i < slice.To; i++)
            {
                var first = world.FirstChildLink(entities[i].Index);
                if (first != 0) PlaceBelow(first, gs + i * 12, rootDirty);
            }
        }

        if (placedAny) world.BumpStamp(CoreComponents.GlobalTransform);
    }

    public static PluginDefinition Instance { get; } = new(
        "icicle.transform",
        register:
        [
            CoreComponents.GlobalTransform,
            CoreComponents.Transform,
            TransformSet,
            PoseSet,
            PropagateSystem,
        ]);
}
