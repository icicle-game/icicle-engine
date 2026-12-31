using System.Numerics;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>
/// Sines, powers, interpolation and rotations that give the same bits on every machine: what writes the World uses these, so that
/// its World Hash is the same everywhere. <see cref="Math"/> and <see cref="MathF"/> ask the C library of the system for them, and
/// <c>Vector3.Lerp</c>, <c>Quaternion.Slerp</c> or a <c>Matrix4x4</c> round differently on a processor with a fused multiply-add.
/// That is no harm to what is only drawn or heard. <c>+ - * /</c>, square roots, rounding, <c>Vector3.Dot</c>, <c>Cross</c> and
/// <c>Normalize</c>, products of quaternions and <c>Vector3.Transform</c> with a quaternion are the same everywhere.
/// </summary>
/// <remarks>
/// Angles are in radians. A float result is the nearest float or the one beside it. For double, sines and cosines are right to
/// 3e-16, the others to 8e-16 of their value, and powers to 1e-13 of it. Beyond a million radians an angle is as coarse as
/// the number that holds it.
/// </remarks>
public static class SimMath
{
    // Each constant in two parts. The first has 33 bits, so that its product with a number of up to 20 bits is exact.
    private const double HalfPiHigh = 1.5707963267341256, HalfPiLow = 6.077100506506192e-11;
    private const double Ln2High = 0.6931471804855391, Ln2Low = 7.440617110012397e-11;

    /// <summary>Added to a number that is not too large, it rounds it to a whole one, whose last bits are then those of the sum.</summary>
    private const double Rounder = 6755399441055744.0;

    /// <summary>The sine of an angle in radians.</summary>
    public static double Sin(double x)
    {
        var (sin, cos) = OfAnEighth(WithinAnEighth(x, out var quarters));
        return Pick(sin, cos, quarters);
    }

    /// <summary>The cosine of an angle in radians.</summary>
    public static double Cos(double x)
    {
        var (sin, cos) = OfAnEighth(WithinAnEighth(x, out var quarters));
        return Pick(sin, cos, quarters + 1);
    }

    /// <summary>The sine and the cosine of an angle in radians, for less than one after the other.</summary>
    public static (double Sin, double Cos) SinCos(double x)
    {
        var (sin, cos) = OfAnEighth(WithinAnEighth(x, out var quarters));
        return (Pick(sin, cos, quarters), Pick(sin, cos, quarters + 1));
    }

    /// <summary>
    /// What is left of an angle, an eighth of a turn to each side at most, after taking away the nearest number of quarter turns,
    /// of which only the last two bits count.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double WithinAnEighth(double x, out long quarters)
    {
        // Not by %: that is a call, over which a caller could keep nothing in the registers.
        while (Math.Abs(x) > 1e6) x -= Math.Tau * Math.Truncate(x / Math.Tau);
        var rounded = x * (2.0 / Math.PI) + Rounder;
        quarters = BitConverter.DoubleToInt64Bits(rounded);
        var turned = rounded - Rounder;
        return x - turned * HalfPiHigh - turned * HalfPiLow;
    }

    /// <summary>
    /// The sine and cosine of up to an eighth of a turn. The coefficients here and below make the largest error in their range as
    /// small as it can be, and the terms are added in pairs, which a processor computes side by side.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double Sin, double Cos) OfAnEighth(double y)
    {
        var z = y * y;
        var z2 = z * z;
        return (y + y * z * (-0.16666666666666632 + 0.00833333333332242 * z
                + z2 * (-0.00019841269829812524 + 2.7557313693608855e-06 * z + z2 * (-2.5050758388314866e-08 + 1.5896811948237728e-10 * z))),
            1.0 - 0.5 * z + z2 * (0.0416666666666666 - 0.0013888888888874136 * z
                + z2 * (2.4801587289488002e-05 - 2.755731435386068e-07 * z + z2 * (2.087572346796683e-09 - 1.1359657492896421e-11 * z))));
    }

    /// <summary>The same with an error of up to 4e-9 of the value, a sixteenth of what a float can tell.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double Sin, double Cos) OfAnEighthForFloats(double y)
    {
        var z = y * y;
        return (y + y * z * (-0.16666654940837988 + z * (0.008332177860460708 - 0.00019517255236371225 * z)),
            1.0 - 0.5 * z + z * z * (0.041666646874703915 + z * (2.4438440112541855e-05 * z - 0.0013887367606956209)));
    }

    /// <summary>The sine after so many quarter turns. It takes no branch, since they are as good as random to a processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Pick(double sin, double cos, long quarters)
    {
        var isOdd = -(quarters & 1);
        var bits = (BitConverter.DoubleToInt64Bits(sin) & ~isOdd) | (BitConverter.DoubleToInt64Bits(cos) & isOdd);
        return BitConverter.Int64BitsToDouble(bits ^ ((quarters & 2) << 62));
    }

    /// <summary>The tangent of an angle in radians.</summary>
    public static double Tan(double x)
    {
        var (sin, cos) = SinCos(x);
        return sin / cos;
    }

    /// <summary>The angle whose sine is <paramref name="x"/>, from -pi/2 to pi/2.</summary>
    public static double Asin(double x) => Atan2(x, Math.Sqrt((1.0 - x) * (1.0 + x)));

    /// <summary>The angle whose cosine is <paramref name="x"/>, from 0 to pi.</summary>
    public static double Acos(double x) => Atan2(Math.Sqrt((1.0 - x) * (1.0 + x)), x);

    /// <summary>The angle whose tangent is <paramref name="x"/>, from -pi/2 to pi/2.</summary>
    public static double Atan(double x) => Atan2(x, 1.0);

    /// <summary>The angle of the point (<paramref name="x"/>, <paramref name="y"/>) from the X axis, from -pi to pi.</summary>
    public static double Atan2(double y, double x)
    {
        var (up, along) = (Math.Abs(y), Math.Abs(x));
        if (double.IsInfinity(up) && double.IsInfinity(along)) up = along = 1.0;
        double angle;
        if (up == 0.0 && !double.IsNaN(along)) angle = 0.0;
        else if (up <= 0.41421356237309503 * along) angle = AtanNearZero(up / along);
        else if (up < 2.414213562373095 * along) angle = Math.PI / 4.0 + AtanNearZero((up - along) / (up + along));
        else angle = Math.PI / 2.0 - AtanNearZero(along / up);
        return Math.CopySign(double.IsNegative(x) ? Math.PI - angle : angle, y);
    }

    /// <summary>e to the power of <paramref name="x"/>.</summary>
    public static double Exp(double x)
    {
        if (!(Math.Abs(x) <= 700.0))
        {
            if (double.IsNaN(x)) return x;
            if (Math.Abs(x) > 1400.0) return x > 0.0 ? double.PositiveInfinity : 0.0;
            var root = Exp(x * 0.5);
            return root * root;
        }
        var rounded = x * 1.4426950408889634 + Rounder;
        var doublings = rounded - Rounder;
        var r = x - doublings * Ln2High - doublings * Ln2Low;
        var r2 = r * r;
        var tail = 0.5000000000000012 + 0.166666666666667 * r + r2 * (0.04166666666651543 + 0.008333333333307184 * r)
            + r2 * r2 * (0.0013888888947013055 + 0.0001984126991744855 * r + r2 * (2.480148994461855e-05 + 2.755721623292611e-06 * r)
                + r2 * r2 * (2.763127965730281e-07 + 2.5117884004799374e-08 * r));
        return (1.0 + (r + r2 * tail)) * BitConverter.Int64BitsToDouble((BitConverter.DoubleToInt64Bits(rounded) + 1023L) << 52);
    }

    /// <summary>The natural logarithm.</summary>
    public static double Log(double x)
    {
        if (!(x > 0.0)) return x == 0.0 ? double.NegativeInfinity : double.NaN;
        if (double.IsPositiveInfinity(x)) return x;
        var doublings = -1023;
        if (!double.IsNormal(x)) (x, doublings) = (x * 18014398509481984.0, doublings - 54);
        var bits = BitConverter.DoubleToInt64Bits(x);
        doublings += (int)(bits >> 52);
        var m = BitConverter.Int64BitsToDouble((bits & 0xF_FFFF_FFFF_FFFF) | (1023L << 52));
        if (m > 1.4142135623730951) (m, doublings) = (m * 0.5, doublings + 1);
        var s = (m - 1.0) / (m + 1.0);
        var w = s * s;
        var w2 = w * w;
        var tail = 0.3333333333333333 + 0.20000000000003124 * w + w2 * (0.1428571428454296 + 0.11111111323393764 * w)
            + w2 * w2 * (0.09090887833219055 + 0.07693545355546871 * w + w2 * (0.06625059638740725 + 0.06625659011489081 * w));
        return doublings * Ln2High + (doublings * Ln2Low + (2.0 * s + 2.0 * s * w * tail));
    }

    /// <summary><paramref name="x"/> to the power of <paramref name="y"/>; exact where multiplying is, so 2 to the power of 10 is 1024.</summary>
    public static double Pow(double x, double y)
    {
        if (Math.Abs(y) <= 64.0 && y == Math.Floor(y))
        {
            var product = 1.0;
            for (var left = (int)Math.Abs(y); left > 0; left >>= 1, x *= x)
                if ((left & 1) != 0) product *= x;
            return y < 0.0 ? 1.0 / product : product;
        }
        if (!(x < 0.0) || y != Math.Floor(y)) return OfPositive(x, y);
        var size = OfPositive(-x, y);
        return y % 2.0 is 1.0 or -1.0 ? -size : size;

        // Its logarithm is 0, which times infinity is no number.
        static double OfPositive(double x, double y) => x == 1.0 ? 1.0 : Exp(y * Log(x));
    }

    /// <inheritdoc cref="Sin(double)"/>
    public static float Sin(float x) => SinCos(x).Sin;

    /// <inheritdoc cref="Cos(double)"/>
    public static float Cos(float x) => SinCos(x).Cos;

    /// <inheritdoc cref="SinCos(double)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float Sin, float Cos) SinCos(float x)
    {
        var (sin, cos) = SinCosForFloats(x);
        return ((float)sin, (float)cos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double Sin, double Cos) SinCosForFloats(double x)
    {
        var (sin, cos) = OfAnEighthForFloats(WithinAnEighth(x, out var quarters));
        return (Pick(sin, cos, quarters), Pick(sin, cos, quarters + 1));
    }

    /// <inheritdoc cref="Tan(double)"/>
    public static float Tan(float x)
    {
        var (sin, cos) = SinCosForFloats(x);
        return (float)(sin / cos);
    }

    /// <inheritdoc cref="Asin(double)"/>
    public static float Asin(float x) => (float)Asin((double)x);

    /// <inheritdoc cref="Acos(double)"/>
    public static float Acos(float x) => (float)Acos((double)x);

    /// <inheritdoc cref="Atan(double)"/>
    public static float Atan(float x) => (float)Atan((double)x);

    /// <inheritdoc cref="Atan2(double, double)"/>
    public static float Atan2(float y, float x) => (float)Atan2((double)y, x);

    /// <inheritdoc cref="Exp(double)"/>
    public static float Exp(float x) => (float)Exp((double)x);

    /// <inheritdoc cref="Log(double)"/>
    public static float Log(float x) => (float)Log((double)x);

    /// <inheritdoc cref="Pow(double, double)"/>
    public static float Pow(float x, float y) => (float)Pow((double)x, y);

    /// <summary>From <paramref name="a"/> at 0 to <paramref name="b"/> at 1, both exactly; outside of that it goes on.</summary>
    public static double Lerp(double a, double b, double t) => a * (1.0 - t) + b * t;

    /// <inheritdoc cref="Lerp(double, double, double)"/>
    public static float Lerp(float a, float b, float t) => a * (1f - t) + b * t;

    /// <inheritdoc cref="Lerp(double, double, double)"/>
    public static Vector2 Lerp(Vector2 a, Vector2 b, float t) => a * (1f - t) + b * t;

    /// <inheritdoc cref="Lerp(double, double, double)"/>
    public static Vector3 Lerp(Vector3 a, Vector3 b, float t) => a * (1f - t) + b * t;

    /// <inheritdoc cref="Lerp(double, double, double)"/>
    public static Vector4 Lerp(Vector4 a, Vector4 b, float t) => a * (1f - t) + b * t;

    /// <summary>The shorter way from one unit quaternion to the other, at an even speed.</summary>
    public static Quaternion Slerp(Quaternion a, Quaternion b, float t)
    {
        double cos = Quaternion.Dot(a, b);
        var sign = cos < 0.0 ? -1f : 1f;
        cos = Math.Abs(cos);
        if (cos > 1.0 - 1e-6) return a * (1f - t) + b * (t * sign);
        var sin = Math.Sqrt((1.0 - cos) * (1.0 + cos));
        var (sinPart, cosPart) = SinCosForFloats(t * Atan2(sin, cos));
        var share = sinPart / sin;
        return a * (float)(cosPart - cos * share) + b * ((float)share * sign);
    }

    /// <summary>The turn by <paramref name="angle"/> about <paramref name="axis"/>, whose length is 1.</summary>
    public static Quaternion AxisAngle(Vector3 axis, float angle)
    {
        var (sin, cos) = SinCos(angle * 0.5f);
        return new Quaternion(axis * sin, cos);
    }

    /// <summary>First the turn by <paramref name="roll"/> about Z, then by <paramref name="pitch"/> about X, then by <paramref name="yaw"/> about Y.</summary>
    public static Quaternion YawPitchRoll(float yaw, float pitch, float roll)
    {
        var (sy, cy) = SinCos(yaw * 0.5f);
        var (sp, cp) = SinCos(pitch * 0.5f);
        var (sr, cr) = SinCos(roll * 0.5f);
        return new Quaternion(cy * sp * cr + sy * cp * sr, sy * cp * cr - cy * sp * sr, cy * cp * sr - sy * sp * cr, cy * cp * cr + sy * sp * sr);
    }

    /// <summary>
    /// The turn of something at <paramref name="from"/> whose front, -Z, looks at <paramref name="to"/>. Not a number where the two
    /// are one point.
    /// </summary>
    public static Quaternion LookAt(Vector3 from, Vector3 to, Vector3 up)
    {
        var z = Vector3.Normalize(from - to);
        var side = Vector3.Cross(up, z);
        // Straight up or down any side would do. This one is what is reached by bowing or looking up from -Z.
        if (side.LengthSquared() < 1e-12f) side = Vector3.Cross(up, up is { X: 0f, Y: 0f } ? -Vector3.UnitY : Vector3.UnitZ);
        var x = Vector3.Normalize(side);
        var y = Vector3.Cross(z, x);
        return Quaternion.CreateFromRotationMatrix(new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f));
    }

    /// <summary>Up to the tangent of a sixteenth of a turn to each side.</summary>
    private static double AtanNearZero(double x)
    {
        var z = x * x;
        var z2 = z * z;
        var z4 = z2 * z2;
        return x + x * z * (-0.333333333333332 + 0.19999999999954043 * z + z2 * (-0.1428571428024418 + 0.11111110785908423 * z)
            + z4 * (-0.09090897829556553 + 0.07692061510127053 * z + z2 * (-0.06663118896912192 + 0.05847997811591076 * z)
                + z4 * (-0.05039794292866992 + 0.038076991538987796 * z - 0.017920794324044385 * z2)));
    }
}
