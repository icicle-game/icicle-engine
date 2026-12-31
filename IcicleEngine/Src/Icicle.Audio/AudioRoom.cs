using Icicle.Core;

namespace Icicle.Audio;

/// <summary>The echo of a room. A hall answers a click with something like noise that dies away, so that is what a room is here.</summary>
internal static class AudioRoom
{
    public const int SampleRate = 48_000;

    /// <summary>
    /// What each ear hears of a click in a room whose echo loses 60 dB in <paramref name="seconds"/>, and its high tones in the
    /// share <paramref name="brightness"/> of that. Together the ears hear as much of any room as of a source right ahead.
    /// </summary>
    public static (float[] Left, float[] Right) Click(float seconds, float brightness)
    {
        var length = (int)MathF.Round(seconds * SampleRate);
        // Two noises, for a room that sounds the same in both ears sounds as if it were inside the head.
        float[] left = Noise(0x2545F491), right = Noise(0x9E3779B9);
        var power = 0.0;
        for (var i = 0; i < length; i++) power += (double)left[i] * left[i] + (double)right[i] * right[i];
        var scale = (float)(1.0 / Math.Sqrt(power));
        for (var i = 0; i < length; i++)
        {
            left[i] *= scale;
            right[i] *= scale;
        }
        return (left, right);

        // The low tones and the high ones are noises of their own, each through a filter of second order; together the filters let
        // all of the power through.
        float[] Noise(uint state)
        {
            var click = new float[length];
            var (sin, cos) = Math.SinCos(2 * Math.PI * AudioTuning.BrightTones / SampleRate);
            var k = 1 / (1 + sin / Math.Sqrt(2));
            double lowShare = (1 - cos) / 2 * k, highShare = (1 + cos) / 2 * k, a1 = -2 * cos * k, a2 = (1 - sin / Math.Sqrt(2)) * k;
            double lowFade = Math.Pow(10, -3.0 / (seconds * SampleRate)), highFade = Math.Pow(10, -3.0 / (seconds * brightness * SampleRate));
            double lowGain = 1, highGain = 1, x1 = 0, x2 = 0, y1 = 0, y2 = 0, u1 = 0, u2 = 0, v1 = 0, v2 = 0;
            for (var i = 0; i < length; i++)
            {
                double x = Next(), u = Next();
                var y = lowShare * (x + 2 * x1 + x2) - a1 * y1 - a2 * y2;
                var v = highShare * (u - 2 * u1 + u2) - a1 * v1 - a2 * v2;
                (x2, x1, y2, y1, u2, u1, v2, v1) = (x1, x, y1, y, u1, u, v1, v);
                click[i] = (float)(y * lowGain + v * highGain);
                lowGain *= lowFade;
                highGain *= highFade;
            }
            return click;

            int Next()
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                return (int)state;
            }
        }
    }

    /// <summary>How long the echo of a room of this size takes to lose 60 dB, by the formula of Sabine for plain walls.</summary>
    /// <param name="matrix">The row-major 3x4 matrix that places the Volume.</param>
    public static float SecondsOf(in Volume volume, ReadOnlySpan<float> matrix)
    {
        if (volume.IsUnbound) return AudioTuning.OpenEchoTime;
        float x = Scale(matrix, 0), y = Scale(matrix, 1), z = Scale(matrix, 2);
        float space, walls;
        if (volume.Shape == VolumeShape.Box)
        {
            (x, y, z) = (volume.HalfExtents.X * x, volume.HalfExtents.Y * y, volume.HalfExtents.Z * z);
            (space, walls) = (8f * x * y * z, 8f * (x * y + y * z + z * x));
        }
        else
        {
            // A sphere, and for a capsule a cylinder between its halves.
            var radius = volume.Radius * MathF.Max(x, z);
            var height = volume.Shape == VolumeShape.Capsule ? 2f * volume.HalfHeight * y : 0f;
            (space, walls) = (MathF.PI * radius * radius * (4f / 3f * radius + height), 2f * MathF.PI * radius * (2f * radius + height));
        }
        var seconds = 0.161f * space / (AudioTuning.Absorption * walls);
        return float.IsFinite(seconds) ? Math.Clamp(seconds, AudioTuning.ShortestEchoTime, AudioTuning.LongestEchoTime) : AudioTuning.ShortestEchoTime;

        static float Scale(ReadOnlySpan<float> m, int axis) => MathF.Sqrt(m[axis] * m[axis] + m[axis + 4] * m[axis + 4] + m[axis + 8] * m[axis + 8]);
    }
}
