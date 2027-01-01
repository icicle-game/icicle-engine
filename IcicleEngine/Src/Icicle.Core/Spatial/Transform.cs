using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Icicle.Core;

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
    public static Quaternion MultiplyRotations(in Quaternion a, in Quaternion b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    /// <summary>Creates a Transform in the XY plane rotated by <paramref name="angle"/> radians about Z.</summary>
    public static Transform Transform2D(float x, float y, float angle = 0f, float sx = 1f, float sy = 1f)
    {
        var half = angle * 0.5;
        return new Transform(
            new Vector3(x, y, 0f),
            new Quaternion(0f, 0f, (float)SimMath.Sin(half), (float)SimMath.Cos(half)),
            new Vector3(sx, sy, 1f));
    }

    /// <summary>Extracts rotation about Z in [-pi, pi] from a unit quaternion [x, y, z, w].</summary>
    public static float Angle2D(in Quaternion rotation)
    {
        var z = (double)rotation.Z;
        var w = (double)rotation.W;
        return (float)(w < 0.0 ? 2.0 * SimMath.Atan2(-z, -w) : 2.0 * SimMath.Atan2(z, w));
    }

    /// <summary>Computes a row-major 3x4 affine global matrix in deterministic IEEE-754 float precision (no FMA).</summary>
    public static float[] GlobalMatrix(in Transform transform, ReadOnlySpan<float> parent = default)
    {
        var x = transform.Rotation.X;
        var y = transform.Rotation.Y;
        var z = transform.Rotation.Z;
        var w = transform.Rotation.W;
        var sx = transform.Scale.X;
        var sy = transform.Scale.Y;
        var sz = transform.Scale.Z;
        var tx = transform.Translation.X;
        var ty = transform.Translation.Y;
        var tz = transform.Translation.Z;

        var xx = x * x;
        var yy = y * y;
        var zz = z * z;
        var xy = x * y;
        var xz = x * z;
        var yz = y * z;
        var wx = w * x;
        var wy = w * y;
        var wz = w * z;

        var b0 = (1f - 2f * (yy + zz)) * sx;
        var b1 = (2f * (xy - wz)) * sy;
        var b2 = (2f * (xz + wy)) * sz;
        var b4 = (2f * (xy + wz)) * sx;
        var b5 = (1f - 2f * (xx + zz)) * sy;
        var b6 = (2f * (yz - wx)) * sz;
        var b8 = (2f * (xz - wy)) * sx;
        var b9 = (2f * (yz + wx)) * sy;
        var b10 = (1f - 2f * (xx + yy)) * sz;

        if (parent.IsEmpty)
        {
            return
            [
                b0, b1, b2, tx,
                b4, b5, b6, ty,
                b8, b9, b10, tz,
            ];
        }

        float p0 = parent[0], p1 = parent[1], p2 = parent[2], p3 = parent[3];
        float p4 = parent[4], p5 = parent[5], p6 = parent[6], p7 = parent[7];
        float p8 = parent[8], p9 = parent[9], p10 = parent[10], p11 = parent[11];

        return
        [
            p0 * b0 + p1 * b4 + p2 * b8,
            p0 * b1 + p1 * b5 + p2 * b9,
            p0 * b2 + p1 * b6 + p2 * b10,
            p0 * tx + p1 * ty + p2 * tz + p3,
            p4 * b0 + p5 * b4 + p6 * b8,
            p4 * b1 + p5 * b5 + p6 * b9,
            p4 * b2 + p5 * b6 + p6 * b10,
            p4 * tx + p5 * ty + p6 * tz + p7,
            p8 * b0 + p9 * b4 + p10 * b8,
            p8 * b1 + p9 * b5 + p10 * b9,
            p8 * b2 + p9 * b6 + p10 * b10,
            p8 * tx + p9 * ty + p10 * tz + p11,
        ];
    }

    /// <summary>
    /// Where <paramref name="entity"/> is now: its Transform under the Transforms of its parents. That is right between Steps too,
    /// when a spawn or a write has not reached GlobalTransform yet. An Entity without a Transform is where its GlobalTransform says.
    /// </summary>
    public static float[] CurrentGlobalMatrix(World world, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(world);
        var chain = new Stack<Transform>();
        for (Entity? current = entity; current is { } e && world.TryGet(e, CoreComponents.Transform, out var local);
             current = ValueCodec.TryGetParent(world, e))
            chain.Push(local);

        if (chain.Count == 0)
        {
            return world.Get(entity, CoreComponents.GlobalTransform)?["matrix"] is float[] own && IsPropagated(own)
                ? own
                : GlobalMatrix(new Transform());
        }

        float[] matrix = [];
        while (chain.TryPop(out var local)) matrix = GlobalMatrix(local, matrix);
        return matrix;
    }

    /// <summary>
    /// The same for a loop over rows, without walking the parents: what <paramref name="propagated"/>, the matrix in the row's
    /// GlobalTransform, says. Only for an Entity that propagation has not reached yet is it <see cref="CurrentGlobalMatrix(World, Entity)"/>.
    /// A Rigid Body between two Physics Steps is where interpolation shows it.
    /// </summary>
    public static ReadOnlySpan<float> CurrentGlobalMatrix(Hierarchy hierarchy, Entity entity, ReadOnlySpan<float> propagated) =>
        IsPropagated(propagated) ? propagated : CurrentGlobalMatrix((World)hierarchy, entity);

    /// <summary>The matrix in the GlobalTransform of <paramref name="entity"/>, or where it is now if propagation has not reached it yet.</summary>
    internal static ReadOnlySpan<float> PlacedMatrix(World world, Entity entity)
    {
        ReadOnlySpan<float> propagated = world.TryLocate(entity, out var arch, out var chunk, out var row) && arch.GlobalTransformSlot >= 0
            ? chunk.GetColumn(arch.GlobalTransformSlot).Floats.Slice(row * 12, 12)
            : default;
        return CurrentGlobalMatrix(world, entity, propagated);
    }

    // GlobalTransform is all zero until propagation writes it for the first time.
    private static bool IsPropagated(ReadOnlySpan<float> matrix) => matrix.ContainsAnyExcept(0f);

    private static double Det3(ReadOnlySpan<double> m) =>
        m[0] * (m[5] * m[10] - m[6] * m[9]) -
        m[1] * (m[4] * m[10] - m[6] * m[8]) +
        m[2] * (m[4] * m[9] - m[5] * m[8]);

    /// <summary>
    /// Decomposes a row-major 3x4 world matrix under an optional parent via Shepperd's method.
    /// Drops shear and returns <see cref="Optional{T}.None"/> when either matrix has <c>|det| &lt; 1e-12</c>,
    /// an axis is shorter than <c>1e-12</c>, the basis yields no rotation (an infinite axis, for instance),
    /// or the translation or scale is not a finite float.
    /// By default the scale is positive and a reflection is encoded as negative <c>Scale.X</c>.
    /// With <paramref name="scaleSigns"/> (typically the Transform's current local scale) the scale takes those
    /// component signs, negating X when they disagree with the matrix handedness.
    /// </summary>
    public static Optional<Transform> TransformUnder(
        ReadOnlySpan<float> world,
        ReadOnlySpan<float> parent = default,
        Vector3? scaleSigns = null)
    {
        Span<double> m = stackalloc double[12];
        for (var k = 0; k < 12; k++) m[k] = world[k];

        if (!parent.IsEmpty)
        {
            Span<double> p = stackalloc double[12];
            for (var k = 0; k < 12; k++) p[k] = parent[k];
            var dp = Det3(p);
            if (!(Math.Abs(dp) >= 1e-12)) return Optional<Transform>.None;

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
        if (!(Math.Abs(d) >= 1e-12)) return Optional<Transform>.None;

        var sx = Math.Sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]);
        var sy = Math.Sqrt(m[1] * m[1] + m[5] * m[5] + m[9] * m[9]);
        var sz = Math.Sqrt(m[2] * m[2] + m[6] * m[6] + m[10] * m[10]);
        if (!(sx >= 1e-12 && sy >= 1e-12 && sz >= 1e-12)) return Optional<Transform>.None;
        if (scaleSigns is { } signs)
        {
            var sgnX = signs.X < 0f ? -1.0 : 1.0;
            var sgnY = signs.Y < 0f ? -1.0 : 1.0;
            var sgnZ = signs.Z < 0f ? -1.0 : 1.0;
            if (d * sgnX * sgnY * sgnZ < 0.0) sgnX = -sgnX;
            sx *= sgnX;
            sy *= sgnY;
            sz *= sgnZ;
        }
        else if (d < 0.0)
        {
            sx = -sx;
        }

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
        if (!(Math.Abs(norm) >= 1e-12)) return Optional<Transform>.None;
        var translation = new Vector3((float)m[3], (float)m[7], (float)m[11]);
        var scale = new Vector3((float)sx, (float)sy, (float)sz);
        if (!IsFinite(translation) || !IsFinite(scale)) return Optional<Transform>.None;
        return new Transform(
            translation,
            new Quaternion((float)(qx / norm), (float)(qy / norm), (float)(qz / norm), (float)(qw / norm)),
            scale);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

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

    /// <summary>
    /// Computes <paramref name="count"/> root GlobalTransform 3x4 matrices directly from XOR-masked
    /// Transform columns (12 floats/row), using deterministic non-FMA IEEE-754 float SIMD
    /// (8-wide <see cref="Vector256{T}"/> when hardware-accelerated, 4-wide <see cref="Vector128{T}"/>, scalar tail).
    /// </summary>
    public static void PlaceRootsSimd(float* transforms, float* globals, int count)
    {
        var i = 0;

        if (Vector256.IsHardwareAccelerated && count >= 8)
        {
            var rotWMask256 = Vector256.Create(RotationWMask);
            var sxMask256 = Vector256.Create(ScaleXMask);
            var syMask256 = Vector256.Create(ScaleYMask);
            var szMask256 = Vector256.Create(ScaleZMask);
            var one256 = Vector256.Create(1f);
            var two256 = Vector256.Create(2f);

            for (; i + 8 <= count; i += 8)
            {
                var tLo = transforms + i * 12;
                var tHi = tLo + 48;
                var gLo = globals + i * 12;
                var gHi = gLo + 48;

                var txLo = Vector128.Load(tLo + 0); var tyLo = Vector128.Load(tLo + 12); var tzLo = Vector128.Load(tLo + 24); var tpLo = Vector128.Load(tLo + 36);
                Transpose4x4(ref txLo, ref tyLo, ref tzLo, ref tpLo);
                var txHi = Vector128.Load(tHi + 0); var tyHi = Vector128.Load(tHi + 12); var tzHi = Vector128.Load(tHi + 24); var tpHi = Vector128.Load(tHi + 36);
                Transpose4x4(ref txHi, ref tyHi, ref tzHi, ref tpHi);

                var rxLo = Vector128.Load(tLo + 4); var ryLo = Vector128.Load(tLo + 16); var rzLo = Vector128.Load(tLo + 28); var rwLo = Vector128.Load(tLo + 40);
                Transpose4x4(ref rxLo, ref ryLo, ref rzLo, ref rwLo);
                var rxHi = Vector128.Load(tHi + 4); var ryHi = Vector128.Load(tHi + 16); var rzHi = Vector128.Load(tHi + 28); var rwHi = Vector128.Load(tHi + 40);
                Transpose4x4(ref rxHi, ref ryHi, ref rzHi, ref rwHi);

                var sxLo = Vector128.Load(tLo + 8); var syLo = Vector128.Load(tLo + 20); var szLo = Vector128.Load(tLo + 32); var spLo = Vector128.Load(tLo + 44);
                Transpose4x4(ref sxLo, ref syLo, ref szLo, ref spLo);
                var sxHi = Vector128.Load(tHi + 8); var syHi = Vector128.Load(tHi + 20); var szHi = Vector128.Load(tHi + 32); var spHi = Vector128.Load(tHi + 44);
                Transpose4x4(ref sxHi, ref syHi, ref szHi, ref spHi);

                var x = Vector256.Create(rxLo, rxHi);
                var y = Vector256.Create(ryLo, ryHi);
                var z = Vector256.Create(rzLo, rzHi);
                var w = (Vector256.Create(rwLo, rwHi).AsUInt32() ^ rotWMask256).AsSingle();
                var sx = (Vector256.Create(sxLo, sxHi).AsUInt32() ^ sxMask256).AsSingle();
                var sy = (Vector256.Create(syLo, syHi).AsUInt32() ^ syMask256).AsSingle();
                var sz = (Vector256.Create(szLo, szHi).AsUInt32() ^ szMask256).AsSingle();

                var xx = x * x;
                var yy = y * y;
                var zz = z * z;
                var xy = x * y;
                var xz = x * z;
                var yz = y * z;
                var wx = w * x;
                var wy = w * y;
                var wz = w * z;

                var m0 = (one256 - two256 * (yy + zz)) * sx;
                var m1 = (two256 * (xy - wz)) * sy;
                var m2 = (two256 * (xz + wy)) * sz;
                var m4 = (two256 * (xy + wz)) * sx;
                var m5 = (one256 - two256 * (xx + zz)) * sy;
                var m6 = (two256 * (yz - wx)) * sz;
                var m8 = (two256 * (xz - wy)) * sx;
                var m9 = (two256 * (yz + wx)) * sy;
                var m10 = (one256 - two256 * (xx + yy)) * sz;

                var o0 = m0.GetLower(); var o1 = m1.GetLower(); var o2 = m2.GetLower(); var o3 = txLo;
                Transpose4x4(ref o0, ref o1, ref o2, ref o3);
                var o4 = m4.GetLower(); var o5 = m5.GetLower(); var o6 = m6.GetLower(); var o7 = tyLo;
                Transpose4x4(ref o4, ref o5, ref o6, ref o7);
                var o8 = m8.GetLower(); var o9 = m9.GetLower(); var o10 = m10.GetLower(); var o11 = tzLo;
                Transpose4x4(ref o8, ref o9, ref o10, ref o11);
                o0.Store(gLo + 0); o4.Store(gLo + 4); o8.Store(gLo + 8);
                o1.Store(gLo + 12); o5.Store(gLo + 16); o9.Store(gLo + 20);
                o2.Store(gLo + 24); o6.Store(gLo + 28); o10.Store(gLo + 32);
                o3.Store(gLo + 36); o7.Store(gLo + 40); o11.Store(gLo + 44);

                o0 = m0.GetUpper(); o1 = m1.GetUpper(); o2 = m2.GetUpper(); o3 = txHi;
                Transpose4x4(ref o0, ref o1, ref o2, ref o3);
                o4 = m4.GetUpper(); o5 = m5.GetUpper(); o6 = m6.GetUpper(); o7 = tyHi;
                Transpose4x4(ref o4, ref o5, ref o6, ref o7);
                o8 = m8.GetUpper(); o9 = m9.GetUpper(); o10 = m10.GetUpper(); o11 = tzHi;
                Transpose4x4(ref o8, ref o9, ref o10, ref o11);
                o0.Store(gHi + 0); o4.Store(gHi + 4); o8.Store(gHi + 8);
                o1.Store(gHi + 12); o5.Store(gHi + 16); o9.Store(gHi + 20);
                o2.Store(gHi + 24); o6.Store(gHi + 28); o10.Store(gHi + 32);
                o3.Store(gHi + 36); o7.Store(gHi + 40); o11.Store(gHi + 44);
            }
        }

        var rotWMask = Vector128.Create(RotationWMask);
        var sxMask = Vector128.Create(ScaleXMask);
        var syMask = Vector128.Create(ScaleYMask);
        var szMask = Vector128.Create(ScaleZMask);
        var one = Vector128.Create(1f);
        var two = Vector128.Create(2f);

        for (; i + 4 <= count; i += 4)
        {
            var t = transforms + i * 12;
            var g = globals + i * 12;

            var tx = Vector128.Load(t + 0);
            var ty = Vector128.Load(t + 12);
            var tz = Vector128.Load(t + 24);
            var tp = Vector128.Load(t + 36);
            Transpose4x4(ref tx, ref ty, ref tz, ref tp);

            var x = Vector128.Load(t + 4);
            var y = Vector128.Load(t + 16);
            var z = Vector128.Load(t + 28);
            var w = Vector128.Load(t + 40);
            Transpose4x4(ref x, ref y, ref z, ref w);
            w = (w.AsUInt32() ^ rotWMask).AsSingle();

            var sx = Vector128.Load(t + 8);
            var sy = Vector128.Load(t + 20);
            var sz = Vector128.Load(t + 32);
            var sp = Vector128.Load(t + 44);
            Transpose4x4(ref sx, ref sy, ref sz, ref sp);
            sx = (sx.AsUInt32() ^ sxMask).AsSingle();
            sy = (sy.AsUInt32() ^ syMask).AsSingle();
            sz = (sz.AsUInt32() ^ szMask).AsSingle();

            var xx = x * x;
            var yy = y * y;
            var zz = z * z;
            var xy = x * y;
            var xz = x * z;
            var yz = y * z;
            var wx = w * x;
            var wy = w * y;
            var wz = w * z;

            var o0 = (one - two * (yy + zz)) * sx;
            var o1 = (two * (xy - wz)) * sy;
            var o2 = (two * (xz + wy)) * sz;
            var o3 = tx;
            Transpose4x4(ref o0, ref o1, ref o2, ref o3);

            var o4 = (two * (xy + wz)) * sx;
            var o5 = (one - two * (xx + zz)) * sy;
            var o6 = (two * (yz - wx)) * sz;
            var o7 = ty;
            Transpose4x4(ref o4, ref o5, ref o6, ref o7);

            var o8 = (two * (xz - wy)) * sx;
            var o9 = (two * (yz + wx)) * sy;
            var o10 = (one - two * (xx + yy)) * sz;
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
        var x = t[4];
        var y = t[5];
        var z = t[6];
        var w = BitConverter.UInt32BitsToSingle(u[7] ^ RotationWMask);
        var sx = BitConverter.UInt32BitsToSingle(u[8] ^ ScaleXMask);
        var sy = BitConverter.UInt32BitsToSingle(u[9] ^ ScaleYMask);
        var sz = BitConverter.UInt32BitsToSingle(u[10] ^ ScaleZMask);

        var xx = x * x;
        var yy = y * y;
        var zz = z * z;
        var xy = x * y;
        var xz = x * z;
        var yz = y * z;
        var wx = w * x;
        var wy = w * y;
        var wz = w * z;

        g[0] = (1f - 2f * (yy + zz)) * sx;
        g[1] = (2f * (xy - wz)) * sy;
        g[2] = (2f * (xz + wy)) * sz;
        g[3] = t[0];
        g[4] = (2f * (xy + wz)) * sx;
        g[5] = (1f - 2f * (xx + zz)) * sy;
        g[6] = (2f * (yz - wx)) * sz;
        g[7] = t[1];
        g[8] = (2f * (xz - wy)) * sx;
        g[9] = (2f * (yz + wx)) * sy;
        g[10] = (1f - 2f * (xx + yy)) * sz;
        g[11] = t[2];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PlaceChildScalar(float* parent, float* t, float* g)
    {
        var u = (uint*)t;
        var x = t[4];
        var y = t[5];
        var z = t[6];
        var w = BitConverter.UInt32BitsToSingle(u[7] ^ RotationWMask);
        var sx = BitConverter.UInt32BitsToSingle(u[8] ^ ScaleXMask);
        var sy = BitConverter.UInt32BitsToSingle(u[9] ^ ScaleYMask);
        var sz = BitConverter.UInt32BitsToSingle(u[10] ^ ScaleZMask);

        var xx = x * x;
        var yy = y * y;
        var zz = z * z;
        var xy = x * y;
        var xz = x * z;
        var yz = y * z;
        var wx = w * x;
        var wy = w * y;
        var wz = w * z;

        var b0 = (1f - 2f * (yy + zz)) * sx;
        var b1 = (2f * (xy - wz)) * sy;
        var b2 = (2f * (xz + wy)) * sz;
        var b3 = t[0];
        var b4 = (2f * (xy + wz)) * sx;
        var b5 = (1f - 2f * (xx + zz)) * sy;
        var b6 = (2f * (yz - wx)) * sz;
        var b7 = t[1];
        var b8 = (2f * (xz - wy)) * sx;
        var b9 = (2f * (yz + wx)) * sy;
        var b10 = (1f - 2f * (xx + yy)) * sz;
        var b11 = t[2];

        for (var r = 0; r < 12; r += 4)
        {
            float a0 = parent[r], a1 = parent[r + 1], a2 = parent[r + 2], a3 = parent[r + 3];
            g[r] = a0 * b0 + a1 * b4 + a2 * b8;
            g[r + 1] = a0 * b1 + a1 * b5 + a2 * b9;
            g[r + 2] = a0 * b2 + a1 * b6 + a2 * b10;
            g[r + 3] = a0 * b3 + a1 * b7 + a2 * b11 + a3;
        }
    }

    private sealed class SubtreeScratch
    {
        public Entity[] Entities = new Entity[64];
        public int[] ParentSlots = new int[64];
        public float[] ParentMatrices = new float[12 * 64];
        public int Top;
        public int PushParentSlot;
        public readonly Action<Entity> PushChildCallback;

        public SubtreeScratch()
        {
            PushChildCallback = child => Push(child, PushParentSlot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(Entity e, int parentSlot)
        {
            var top = Top;
            if (top == Entities.Length)
            {
                Array.Resize(ref Entities, top * 2);
                Array.Resize(ref ParentSlots, top * 2);
            }
            Entities[top] = e;
            ParentSlots[top] = parentSlot;
            Top = top + 1;
        }
    }

    [ThreadStatic]
    private static SubtreeScratch? t_scratch;

    /// <summary>
    /// Recomputes GlobalTransforms of <paramref name="root"/> and all descendants without per-node heap allocations.
    /// Thread-safe via thread-static scratch buffers and intrusive sibling links.
    /// </summary>
    public static void PlaceSubtree(
        Entity root,
        Query nodes,
        Hierarchy hierarchy,
        ReadOnlySpan<float> parent = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(hierarchy);

        var s = t_scratch ??= new SubtreeScratch();
        s.Top = 0;
        var world = hierarchy as World;

        if (!parent.IsEmpty)
        {
            parent[..12].CopyTo(s.ParentMatrices);
            s.Push(root, 0);
        }
        else
        {
            s.Push(root, -1);
        }

        var loc = new RowLocation();
        while (s.Top > 0)
        {
            var idxTop = --s.Top;
            var entity = s.Entities[idxTop];
            var parentSlot = s.ParentSlots[idxTop];
            var parentCount = parentSlot + 1;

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

            if (world is not null)
            {
                var first = world.FirstChildLink(entity.Index);
                if (first == 0) continue;
                var dst = parentCount * 12;
                if (s.ParentMatrices.Length < dst + 12)
                {
                    Array.Resize(ref s.ParentMatrices, dst * 2 + 12);
                }
                new ReadOnlySpan<float>(gPtr, 12).CopyTo(s.ParentMatrices.AsSpan(dst, 12));
                var mySlot = parentCount;
                for (var link = first; link != 0; link = world.NextSiblingLink(link - 1))
                {
                    var childIdx = link - 1;
                    if (world.TryGetLocationByIndex(childIdx, out var gen, out _, out _, out _))
                    {
                        s.Push(Entity.FromParts(childIdx, gen), mySlot);
                    }
                }
            }
            else
            {
                if (!hierarchy.HasChildren(entity)) continue;
                var dst = parentCount * 12;
                if (s.ParentMatrices.Length < dst + 12)
                {
                    Array.Resize(ref s.ParentMatrices, dst * 2 + 12);
                }
                new ReadOnlySpan<float>(gPtr, 12).CopyTo(s.ParentMatrices.AsSpan(dst, 12));
                s.PushParentSlot = parentCount;
                hierarchy.ForEachChild(entity, s.PushChildCallback);
            }
        }
    }
}

/// <summary>Registers Transform, GlobalTransform, the <c>icicle.transform</c>, <c>icicle.pose</c> and <c>icicle.view</c> sets, and sliced propagation.</summary>
public static unsafe class TransformPlugin
{
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.PostUpdate"/> that work out <see cref="GlobalTransform"/>: a System that sets a
    /// <see cref="Transform"/> runs before it, one that reads places in the world after it.
    /// </summary>
    public const string TransformSetId = "icicle.transform";
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.PostUpdate"/> that bend Joints once the places in the world are known, such as IK
    /// and springs: a System that reads the final pose runs after it.
    /// </summary>
    public const string PoseSetId = "icicle.pose";
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.PostUpdate"/> that lay something over the place of a Camera in the world, such as a
    /// shot of a cutscene: a System that asks where the picture is taken from runs after it.
    /// </summary>
    public const string ViewSetId = "icicle.view";
    public const string EndPreviewSetId = "icicle.endPreview";
    public const string GenerateSetId = "icicle.generate";
    public const string PropagateSystemId = "icicle.transform.propagate";

    public static SystemSetDefinition TransformSet { get; } = new(TransformSetId);
    public static SystemSetDefinition PoseSet { get; } = new(PoseSetId);
    public static SystemSetDefinition ViewSet { get; } = new(ViewSetId, new Anchors(After: [TransformSetId, PoseSetId]));

    /// <summary>Systems of First that take a preview off the World, before others read what it had written.</summary>
    public static SystemSetDefinition EndPreviewSet { get; } = new(EndPreviewSetId);

    /// <summary>Systems of First that make and remove Entities for another one, such as the trees of a ground, before others read which came and went.</summary>
    public static SystemSetDefinition GenerateSet { get; } = new(GenerateSetId);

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

        var world = ctx.UndeclaredWorld;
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
            if (Volatile.Read(ref ticks[gSlot]) != tick) Volatile.Write(ref ticks[gSlot], tick);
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
            CameraShown.Definition,
            TileMapInstance.Definition,
            TileMapPiece.Definition,
            TransformSet,
            PoseSet,
            ViewSet,
            EndPreviewSet,
            GenerateSet,
            PropagateSystem,
        ]);
}
