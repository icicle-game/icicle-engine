using System.Numerics;
using Icicle.Core;

namespace Icicle.Editor;

/// <summary>What new ground looks like from above: short grass over earth, drawn blade by blade. The picture goes on at its other side.</summary>
internal static class GroundTexture
{
    private const int Side = 512;
    private const int Blades = 26_000;

    public static byte[] Png()
    {
        var random = new Random(1);
        var color = new Vector3[Side * Side];
        for (var i = 0; i < color.Length; i++) color[i] = new Vector3(0.13f, 0.095f, 0.055f) * (0.6f + 0.8f * random.NextSingle());
        // The later a blade is drawn, the higher it lies and the more light it gets.
        for (var i = 0; i < Blades; i++)
        {
            var (x, y) = (random.NextSingle() * Side, random.NextSingle() * Side);
            if (random.NextSingle() > 1.15f - 0.8f * Bare(x, y)) continue;
            var (angle, bend) = (random.NextSingle() * MathF.Tau, 0.03f * (random.NextSingle() - 0.5f));
            var length = 8f + 22f * random.NextSingle();
            var light = (0.35f + 0.65f * i / Blades) * (0.75f + 0.5f * random.NextSingle());
            var end = random.NextSingle() > 0.88f ? new Vector3(0.30f, 0.26f, 0.11f) : new Vector3(0.165f, 0.225f, 0.05f);
            var tint = light * Vector3.Lerp(new(0.085f, 0.16f, 0.028f), end, random.NextSingle());
            for (var t = 0f; t < length; t += 0.5f)
            {
                angle += bend;
                (x, y) = (x + 0.5f * MathF.Cos(angle), y + 0.5f * MathF.Sin(angle));
                ref var at = ref color[((int)MathF.Floor(y) & (Side - 1)) * Side + ((int)MathF.Floor(x) & (Side - 1))];
                at = Vector3.Lerp(at, tint * (0.6f + 0.6f * t / length), 0.8f);
            }
        }
        var pixels = new byte[Side * Side * 4];
        for (var i = 0; i < color.Length; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = (Srgb(color[i].X), Srgb(color[i].Y), Srgb(color[i].Z), 255);
        return PngCodec.EncodeRgba8(Side, Side, pixels);
    }

    /// <summary>How much earth shows, in patches: 0 to 1.</summary>
    private static float Bare(float x, float y)
    {
        var (u, v) = (x * MathF.Tau / Side, y * MathF.Tau / Side);
        return 0.5f + 0.5f * MathF.Sin(u + 2f * MathF.Sin(v)) * MathF.Cos(2f * v + MathF.Sin(3f * u));
    }

    private static byte Srgb(float value) => (byte)(255f * Math.Clamp(1.055f * MathF.Pow(MathF.Max(value, 0f), 1f / 2.4f) - 0.055f, 0f, 1f) + 0.5f);
}
