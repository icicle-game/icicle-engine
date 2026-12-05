using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Render.ForwardPlus;

/// <summary>A shadow cascade's orthographic reversed-Z clip-from-world matrix and texel scale.</summary>
public sealed record ShadowCascade(float[] ClipFromWorld, float Texel, float DepthPerMeter);

/// <summary>Column-major 4x4 matrix math (matching WGSL <c>mat4x4f</c>) and row-major 3x4 affine conversion.</summary>
public static class ViewMath
{
    public static readonly float[] Identity4x4 =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    public static readonly float[] Identity3x4 =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
    ];

    // Reinterpreting WGSL column-major memory as row-major Matrix4x4 yields M^T, so (A*B)^T = B^T * A^T and (M^T)^-1 = (M^-1)^T.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Matrix4x4 LoadTransposed(ReadOnlySpan<float> m) =>
        MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(m[..16]));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTransposed(in Matrix4x4 m, Span<float> dst) =>
        MemoryMarshal.Write(MemoryMarshal.AsBytes(dst[..16]), in m);

    /// <summary>Writes column-major <c>a * b</c> into <paramref name="dst"/> (at least 16 floats).</summary>
    public static void Multiply(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> dst)
    {
        var prod = LoadTransposed(b) * LoadTransposed(a);
        StoreTransposed(in prod, dst);
    }

    /// <summary>Computes column-major <c>a * b</c>.</summary>
    public static float[] Multiply(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var m = new float[16];
        Multiply(a, b, m);
        return m;
    }

    /// <summary>Writes a row-major 3x4 affine matrix as column-major 4x4 into <paramref name="dst"/>.</summary>
    public static void FromAffine(ReadOnlySpan<float> m, Span<float> dst)
    {
        var mat = new Matrix4x4(
            m[0], m[4], m[8], 0f,
            m[1], m[5], m[9], 0f,
            m[2], m[6], m[10], 0f,
            m[3], m[7], m[11], 1f);
        StoreTransposed(in mat, dst);
    }

    /// <summary>Converts a row-major 3x4 affine matrix to column-major 4x4.</summary>
    public static float[] FromAffine(ReadOnlySpan<float> m)
    {
        var dst = new float[16];
        FromAffine(m, dst);
        return dst;
    }

    /// <summary>Inverts an invertible column-major 4x4 matrix into <paramref name="dst"/> using SIMD <see cref="Matrix4x4"/>.</summary>
    public static void Invert(ReadOnlySpan<float> m, Span<float> dst)
    {
        Matrix4x4.Invert(LoadTransposed(m), out var inv);
        StoreTransposed(in inv, dst);
    }

    /// <summary>Inverts an invertible column-major 4x4 matrix.</summary>
    public static float[] Invert(ReadOnlySpan<float> m)
    {
        var dst = new float[16];
        Invert(m, dst);
        return dst;
    }

    /// <summary>Transforms <paramref name="p"/> by column-major 4x4 <paramref name="m"/> and performs perspective divide.</summary>
    public static Vector3 Project(ReadOnlySpan<float> m, Vector3 p)
    {
        var r = Vector4.Transform(new Vector4(p, 1f), LoadTransposed(m));
        return new Vector3(r.X / r.W, r.Y / r.W, r.Z / r.W);
    }

    /// <summary>Writes six normalized inward-facing frustum planes <c>(nx, ny, nz, d)</c> into <paramref name="dst"/> (24 floats).</summary>
    public static void FrustumPlanes(ReadOnlySpan<float> m, Span<float> dst)
    {
        var rx = new Vector4(m[0], m[4], m[8], m[12]);
        var ry = new Vector4(m[1], m[5], m[9], m[13]);
        var rz = new Vector4(m[2], m[6], m[10], m[14]);
        var rw = new Vector4(m[3], m[7], m[11], m[15]);

        dst[..24].Clear();
        WritePlane(dst, 0, rw + rx);
        WritePlane(dst, 4, rw - rx);
        WritePlane(dst, 8, rw + ry);
        WritePlane(dst, 12, rw - ry);
        WritePlane(dst, 16, rz);
        WritePlane(dst, 20, rw - rz);
    }

    /// <summary>Six normalized inward-facing frustum planes <c>(nx, ny, nz, d)</c> for WebGPU clip space (<c>-w &lt;= x,y &lt;= w, 0 &lt;= z &lt;= w</c>).</summary>
    public static float[] FrustumPlanes(ReadOnlySpan<float> m)
    {
        var outPlanes = new float[24];
        FrustumPlanes(m, outPlanes);
        return outPlanes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePlane(Span<float> dst, int at, Vector4 p)
    {
        var len = MathF.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
        if (len > 1e-12f)
        {
            var inv = 1f / len;
            dst[at] = p.X * inv;
            dst[at + 1] = p.Y * inv;
            dst[at + 2] = p.Z * inv;
            dst[at + 3] = p.W * inv;
        }
    }

    /// <summary>Fits an orthographic reversed-Z directional shadow cascade around the camera frustum up to <paramref name="distance"/>.</summary>
    public static ShadowCascade FitCascade(
        ReadOnlySpan<float> clipFromWorld,
        Vector3 toLight,
        float distance,
        float casters,
        int size)
    {
        Matrix4x4.Invert(LoadTransposed(clipFromWorld), out var worldFromClip);
        Span<Vector3> corners = stackalloc Vector3[8];
        ReadOnlySpan<(float X, float Y)> ndc = [(-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f)];
        var center = Vector3.Zero;
        for (var i = 0; i < 4; i++)
        {
            var rn = Vector4.Transform(new Vector4(ndc[i].X, ndc[i].Y, 1f, 1f), worldFromClip);
            var rf = Vector4.Transform(new Vector4(ndc[i].X, ndc[i].Y, 0f, 1f), worldFromClip);
            var near = new Vector3(rn.X / rn.W, rn.Y / rn.W, rn.Z / rn.W);
            var far = new Vector3(rf.X / rf.W, rf.Y / rf.W, rf.Z / rf.W);
            var ray = far - near;
            var rayLen = ray.Length();
            var t = rayLen > 1e-6f ? MathF.Min(1f, distance / rayLen) : 1f;
            var end = near + ray * t;
            corners[2 * i] = near;
            corners[2 * i + 1] = end;
            center += near + end;
        }
        center /= 8f;

        var r = 0f;
        for (var i = 0; i < 8; i++)
        {
            var dist = (corners[i] - center).Length();
            if (dist > r) r = dist;
        }
        r = MathF.Max(r, 1e-3f);

        var z = Vector3.Normalize(toLight.LengthSquared() > 1e-12f ? toLight : Vector3.UnitY);
        var up = MathF.Abs(z.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY;
        var x = Vector3.Normalize(Vector3.Cross(up, z));
        var y = Vector3.Cross(z, x);
        var depth = 2f * r + casters;

        float[] mat =
        [
            x.X / r, y.X / r, z.X / depth, 0f,
            x.Y / r, y.Y / r, z.Y / depth, 0f,
            x.Z / r, y.Z / r, z.Z / depth, 0f,
            -Vector3.Dot(x, center) / r, -Vector3.Dot(y, center) / r, (r - Vector3.Dot(z, center)) / depth, 1f,
        ];
        return new ShadowCascade(mat, (2f * r) / size, 1f / depth);
    }
}
