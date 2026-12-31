using System;
using System.Collections.Generic;

namespace Icicle.Generators;

/// <summary>The functions of .NET that give other last bits on another machine, and what a System calls in their place.</summary>
internal static class UnequalMath
{
    private const string Numbers = "Math MathF Single Double";
    private const string Vectors = "Vector2 Vector3 Vector4";
    private const string Lanes = "Vector Vector64 Vector128 Vector256 Vector512";

    /// <summary>What to write, by the type and the name of the function.</summary>
    public static readonly Dictionary<(string Type, string Method), string> Instead = Build(
        (Numbers, "Sin Cos SinCos Tan Asin Acos Atan Atan2 Exp Log Pow", "SimMath.{0}"),
        (Numbers, "Log2 Log10 LogP1 Log2P1 Log10P1", "SimMath.Log"),
        (Numbers, "Sinh Cosh Tanh ExpM1 Exp2 Exp10 Exp2M1 Exp10M1", "SimMath.Exp"),
        (Numbers, "Asinh Acosh Atanh", "SimMath.Log"),
        (Numbers, "SinPi CosPi TanPi SinCosPi AsinPi AcosPi AtanPi Atan2Pi", "SimMath with a factor of pi"),
        (Numbers, "Cbrt RootN", "SimMath.Pow"),
        (Numbers + " " + Vectors, "MultiplyAddEstimate ReciprocalEstimate ReciprocalSqrtEstimate", "* + /"),
        ("Single Double " + Vectors, "Lerp", "SimMath.Lerp"),
        (Vectors, "Sin Cos SinCos Exp Log Log2 Hypot", "SimMath for each side"),
        (Lanes, "Sin Cos SinCos Exp Log Log2 Hypot Lerp", "SimMath for each lane, or sums and products"),
        (Lanes, "MultiplyAddEstimate ReciprocalEstimate ReciprocalSqrtEstimate", "* + /"),
        (Vectors, "Reflect", "v - 2f * Dot(v, normal) * normal"),
        (Vectors, "TransformNormal", "Transform with a Quaternion"),
        ("Quaternion", "Slerp Lerp", "SimMath.Slerp"),
        ("Quaternion", "CreateFromAxisAngle", "SimMath.AxisAngle"),
        ("Quaternion", "CreateFromYawPitchRoll", "SimMath.YawPitchRoll"),
        ("Matrix4x4 Matrix3x2",
            "Multiply Invert Lerp Transform CreateRotation CreateRotationX CreateRotationY CreateRotationZ CreateFromAxisAngle CreateFromYawPitchRoll CreateLookAt CreateLookAtLeftHanded CreateLookTo CreateLookToLeftHanded CreateReflection CreateShadow CreateSkew CreatePerspectiveFieldOfView CreatePerspectiveFieldOfViewLeftHanded",
            "Transform or a Quaternion, and SimMath.LookAt"));

    private static Dictionary<(string, string), string> Build(params (string Types, string Methods, string Instead)[] rows)
    {
        var all = new Dictionary<(string, string), string>();
        foreach (var (types, methods, instead) in rows)
            foreach (var type in types.Split(' '))
                foreach (var method in methods.Split(' ')) all.Add((type, method), string.Format(instead, method));
        return all;
    }
}
