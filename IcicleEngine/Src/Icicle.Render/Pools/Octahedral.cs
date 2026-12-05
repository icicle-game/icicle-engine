using System.Numerics;

namespace Icicle.Render.Pools;

/// <summary>Octahedral <c>snorm16x2</c> unit-vector codec (<c>x</c> in low 16 bits, <c>y</c> in high).</summary>
public static class Octahedral
{
    /// <summary>Sentinel value (both halves -32768) indicating no authored outline normal.</summary>
    public const uint NoOutlineNormal = 0x80008000u;

    private static float SignNotZero(float v) => v >= 0f ? 1f : -1f;

    private static uint PackSnorm16(float v)
    {
        var clamped = Math.Clamp(v, -1f, 1f);
        var rounded = (int)MathF.Floor(clamped * 32767f + 0.5f);
        return (uint)(rounded & 0xffff);
    }

    /// <summary>Packs a nonzero direction as octahedral <c>snorm16x2</c>.</summary>
    public static uint Encode(float x, float y, float z)
    {
        var l1 = MathF.Abs(x) + MathF.Abs(y) + MathF.Abs(z);
        var u = x / l1;
        var v = y / l1;
        if (z < 0f)
        {
            var fu = (1f - MathF.Abs(v)) * SignNotZero(u);
            var fv = (1f - MathF.Abs(u)) * SignNotZero(v);
            u = fu;
            v = fv;
        }
        return PackSnorm16(u) | (PackSnorm16(v) << 16);
    }

    /// <summary>Packs a nonzero direction as octahedral <c>snorm16x2</c>.</summary>
    public static uint Encode(Vector3 dir) => Encode(dir.X, dir.Y, dir.Z);

    /// <summary>Unpacks an octahedral <c>snorm16x2</c> direction to a unit vector.</summary>
    public static Vector3 Decode(uint packed)
    {
        var rawX = (short)(packed & 0xffffu);
        var rawY = (short)(packed >>> 16);
        var u = MathF.Max(-1f, rawX / 32767f);
        var v = MathF.Max(-1f, rawY / 32767f);
        var z = 1f - MathF.Abs(u) - MathF.Abs(v);
        if (z < 0f)
        {
            var fu = (1f - MathF.Abs(v)) * SignNotZero(u);
            var fv = (1f - MathF.Abs(u)) * SignNotZero(v);
            u = fu;
            v = fv;
        }
        var len = MathF.Sqrt(u * u + v * v + z * z);
        return new Vector3(u / len, v / len, z / len);
    }
}
