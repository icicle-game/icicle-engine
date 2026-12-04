using System.Numerics;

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

    /// <summary>Computes column-major <c>a * b</c>.</summary>
    public static float[] Multiply(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var m = new float[16];
        for (var c = 0; c < 4; c++)
        {
            for (var r = 0; r < 4; r++)
            {
                var sum = 0.0;
                for (var k = 0; k < 4; k++) sum += (double)a[4 * k + r] * b[4 * c + k];
                m[4 * c + r] = (float)sum;
            }
        }
        return m;
    }

    /// <summary>Converts a row-major 3x4 affine matrix to column-major 4x4.</summary>
    public static float[] FromAffine(ReadOnlySpan<float> m) =>
    [
        m[0], m[4], m[8], 0f,
        m[1], m[5], m[9], 0f,
        m[2], m[6], m[10], 0f,
        m[3], m[7], m[11], 1f,
    ];

    /// <summary>Inverts an invertible column-major 4x4 matrix via cofactors in double precision.</summary>
    public static float[] Invert(ReadOnlySpan<float> m)
    {
        double a00 = m[0], a01 = m[1], a02 = m[2], a03 = m[3];
        double a10 = m[4], a11 = m[5], a12 = m[6], a13 = m[7];
        double a20 = m[8], a21 = m[9], a22 = m[10], a23 = m[11];
        double a30 = m[12], a31 = m[13], a32 = m[14], a33 = m[15];

        var b00 = a00 * a11 - a01 * a10;
        var b01 = a00 * a12 - a02 * a10;
        var b02 = a00 * a13 - a03 * a10;
        var b03 = a01 * a12 - a02 * a11;
        var b04 = a01 * a13 - a03 * a11;
        var b05 = a02 * a13 - a03 * a12;
        var b06 = a20 * a31 - a21 * a30;
        var b07 = a20 * a32 - a22 * a30;
        var b08 = a20 * a33 - a23 * a30;
        var b09 = a21 * a32 - a22 * a31;
        var b10 = a21 * a33 - a23 * a31;
        var b11 = a22 * a33 - a23 * a32;

        var d = 1.0 / (b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06);
        return
        [
            (float)((a11 * b11 - a12 * b10 + a13 * b09) * d),
            (float)((a02 * b10 - a01 * b11 - a03 * b09) * d),
            (float)((a31 * b05 - a32 * b04 + a33 * b03) * d),
            (float)((a22 * b04 - a21 * b05 - a23 * b03) * d),
            (float)((a12 * b08 - a10 * b11 - a13 * b07) * d),
            (float)((a00 * b11 - a02 * b08 + a03 * b07) * d),
            (float)((a32 * b02 - a30 * b05 - a33 * b01) * d),
            (float)((a20 * b05 - a22 * b02 + a23 * b01) * d),
            (float)((a10 * b10 - a11 * b08 + a13 * b06) * d),
            (float)((a01 * b08 - a00 * b10 - a03 * b06) * d),
            (float)((a30 * b04 - a31 * b02 + a33 * b00) * d),
            (float)((a21 * b02 - a20 * b04 - a23 * b00) * d),
            (float)((a11 * b07 - a10 * b09 - a12 * b06) * d),
            (float)((a00 * b09 - a01 * b07 + a02 * b06) * d),
            (float)((a31 * b01 - a30 * b03 - a32 * b00) * d),
            (float)((a20 * b03 - a21 * b01 + a22 * b00) * d),
        ];
    }

    /// <summary>Transforms <paramref name="p"/> by column-major 4x4 <paramref name="m"/> and performs perspective divide.</summary>
    public static Vector3 Project(ReadOnlySpan<float> m, Vector3 p)
    {
        var rx = m[0] * p.X + m[4] * p.Y + m[8] * p.Z + m[12];
        var ry = m[1] * p.X + m[5] * p.Y + m[9] * p.Z + m[13];
        var rz = m[2] * p.X + m[6] * p.Y + m[10] * p.Z + m[14];
        var rw = m[3] * p.X + m[7] * p.Y + m[11] * p.Z + m[15];
        return new Vector3(rx / rw, ry / rw, rz / rw);
    }

    /// <summary>Six normalized inward-facing frustum planes <c>(nx, ny, nz, d)</c> for WebGPU clip space (<c>-w &lt;= x,y &lt;= w, 0 &lt;= z &lt;= w</c>).</summary>
    public static float[] FrustumPlanes(ReadOnlySpan<float> m)
    {
        Span<float> rx = [m[0], m[4], m[8], m[12]];
        Span<float> ry = [m[1], m[5], m[9], m[13]];
        Span<float> rz = [m[2], m[6], m[10], m[14]];
        Span<float> rw = [m[3], m[7], m[11], m[15]];

        var outPlanes = new float[24];
        WritePlane(outPlanes, 0, rw[0] + rx[0], rw[1] + rx[1], rw[2] + rx[2], rw[3] + rx[3]);
        WritePlane(outPlanes, 4, rw[0] - rx[0], rw[1] - rx[1], rw[2] - rx[2], rw[3] - rx[3]);
        WritePlane(outPlanes, 8, rw[0] + ry[0], rw[1] + ry[1], rw[2] + ry[2], rw[3] + ry[3]);
        WritePlane(outPlanes, 12, rw[0] - ry[0], rw[1] - ry[1], rw[2] - ry[2], rw[3] - ry[3]);
        WritePlane(outPlanes, 16, rz[0], rz[1], rz[2], rz[3]);
        WritePlane(outPlanes, 20, rw[0] - rz[0], rw[1] - rz[1], rw[2] - rz[2], rw[3] - rz[3]);
        return outPlanes;
    }

    private static void WritePlane(float[] dst, int at, float a, float b, float c, float d)
    {
        var len = MathF.Sqrt(a * a + b * b + c * c);
        if (len > 1e-12f)
        {
            var inv = 1f / len;
            dst[at] = a * inv;
            dst[at + 1] = b * inv;
            dst[at + 2] = c * inv;
            dst[at + 3] = d * inv;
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
        var worldFromClip = Invert(clipFromWorld);
        Span<Vector3> corners = stackalloc Vector3[8];
        ReadOnlySpan<(float X, float Y)> ndc = [(-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f)];
        var center = Vector3.Zero;
        for (var i = 0; i < 4; i++)
        {
            var near = Project(worldFromClip, new Vector3(ndc[i].X, ndc[i].Y, 1f));
            var far = Project(worldFromClip, new Vector3(ndc[i].X, ndc[i].Y, 0f));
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
