namespace Icicle.UI;

/// <summary>Intersection of a world-space 3D ray with a local <c>z = 0</c> UI quad.</summary>
public readonly record struct UiRayHit(
    double Distance,
    (double X, double Y, double Z) WorldPoint,
    (double X, double Y) LocalPoint,
    (double U, double V) Uv,
    (double X, double Y) Pixel);

/// <summary>3D ray intersection against a world-space UI quad transformed by a row-major 3x4 affine matrix.</summary>
public static class UiQuadRaycaster
{
    /// <summary>Inverts the linear 3x3 part of a row-major 3x4 affine matrix; returns <see langword="null"/> if singular.</summary>
    public static double[]? InvertLinear(ReadOnlySpan<double> matrix3x4)
    {
        if (matrix3x4.Length < 12)
        {
            throw new ArgumentException("Affine matrix must contain at least 12 elements (row-major 3x4).", nameof(matrix3x4));
        }

        double m0 = matrix3x4[0], m1 = matrix3x4[1], m2 = matrix3x4[2];
        double m4 = matrix3x4[4], m5 = matrix3x4[5], m6 = matrix3x4[6];
        double m8 = matrix3x4[8], m9 = matrix3x4[9], m10 = matrix3x4[10];

        var c00 = m5 * m10 - m6 * m9;
        var c01 = m2 * m9 - m1 * m10;
        var c02 = m1 * m6 - m2 * m5;
        var det = m0 * c00 + m4 * c01 + m8 * c02;
        if (Math.Abs(det) < 1e-12)
        {
            return null;
        }

        var invDet = 1.0 / det;
        return
        [
            c00 * invDet,
            c01 * invDet,
            c02 * invDet,
            (m6 * m8 - m4 * m10) * invDet,
            (m0 * m10 - m2 * m8) * invDet,
            (m2 * m4 - m0 * m6) * invDet,
            (m4 * m9 - m5 * m8) * invDet,
            (m1 * m8 - m0 * m9) * invDet,
            (m0 * m5 - m1 * m4) * invDet,
        ];
    }

    /// <summary>Multiplies a row-major 3x3 matrix by a 3D vector.</summary>
    public static (double X, double Y, double Z) ApplyLinear(
        ReadOnlySpan<double> matrix3x3,
        (double X, double Y, double Z) v)
    {
        if (matrix3x3.Length < 9)
        {
            throw new ArgumentException("Linear matrix must contain at least 9 elements (row-major 3x3).", nameof(matrix3x3));
        }
        return (
            matrix3x3[0] * v.X + matrix3x3[1] * v.Y + matrix3x3[2] * v.Z,
            matrix3x3[3] * v.X + matrix3x3[4] * v.Y + matrix3x3[5] * v.Z,
            matrix3x3[6] * v.X + matrix3x3[7] * v.Y + matrix3x3[8] * v.Z);
    }

    /// <summary>
    /// Intersects <c>rayOrigin + t * rayDir</c> against the local <c>z = 0</c> quad
    /// <c>[-panelWidth/2, panelWidth/2] x [-panelHeight/2, panelHeight/2]</c>.
    /// </summary>
    public static UiRayHit? Raycast(
        (double X, double Y, double Z) rayOrigin,
        (double X, double Y, double Z) rayDir,
        ReadOnlySpan<double> panelTransform,
        double panelWidth,
        double panelHeight,
        double textureWidth = 1.0,
        double textureHeight = 1.0,
        bool doubleSided = false)
    {
        var inverse = InvertLinear(panelTransform);
        if (inverse is null)
        {
            return null;
        }

        var (localOx, localOy, localOz) = ApplyLinear(
            inverse,
            (rayOrigin.X - panelTransform[3], rayOrigin.Y - panelTransform[7], rayOrigin.Z - panelTransform[11]));
        var (localDx, localDy, localDz) = ApplyLinear(inverse, rayDir);

        if (Math.Abs(localDz) < 1e-9)
        {
            return null;
        }
        // Front face normal is +Z, so a front-facing ray travels along -Z (localDz < 0).
        if (!doubleSided && localDz >= 0.0)
        {
            return null;
        }

        var t = -localOz / localDz;
        if (t < 0.0)
        {
            return null;
        }

        var lx = localOx + t * localDx;
        var ly = localOy + t * localDy;
        var halfW = panelWidth * 0.5;
        var halfH = panelHeight * 0.5;
        if (lx < -halfW || lx > halfW || ly < -halfH || ly > halfH)
        {
            return null;
        }

        var u = lx / panelWidth + 0.5;
        var v = 0.5 - ly / panelHeight;
        return new UiRayHit(
            Distance: t,
            WorldPoint: (rayOrigin.X + t * rayDir.X, rayOrigin.Y + t * rayDir.Y, rayOrigin.Z + t * rayDir.Z),
            LocalPoint: (lx, ly),
            Uv: (u, v),
            Pixel: (u * textureWidth, v * textureHeight));
    }
}
