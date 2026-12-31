using System.Numerics;

namespace Icicle.Audio;

/// <summary>The numbers of the sense of space that no formula gives: whoever tunes them listens.</summary>
internal static class AudioTuning
{
    /// <summary>What the measured heads are turned down by, so that a sound straight ahead is as loud on headphones as without them.</summary>
    public const float HeadsGain = 0.8f;

    /// <summary>Hz; above it even a sound next to the ears is dull.</summary>
    public const float OpenCutoff = 20_000f;

    /// <summary>Hz that have lost half their power after <see cref="AirDistance"/> meters of air. It falls with the square root of the distance.</summary>
    public const float AirCutoff = 8_000f;
    public const float AirDistance = 30f;

    /// <summary>Seconds of a clip by which a sound may be off after the game has corrected itself. To begin anew would be heard.</summary>
    public const float Unnoticed = 0.25f;

    /// <summary>Meters per second.</summary>
    public const float SpeedOfSound = 343f;

    /// <summary>Meters per second; what changes its distance faster was put there, and did not move.</summary>
    public const float JumpSpeed = 170f;

    /// <summary>What a closed wall takes from a sound: decibels, and all but this many Hz.</summary>
    public const float WallLoss = 12f, WallCutoff = 1_000f;

    /// <summary>Meters around a source from which it is heard too, so that the edge of an obstacle does not switch it off.</summary>
    public const float SourceRadius = 0.5f;

    /// <summary>Seconds in which a sound falls dull behind an obstacle, and opens again.</summary>
    public const float ObstacleTime = 0.15f;

    /// <summary>How much of a sound plain walls swallow each time it meets them, from 0 to 1.</summary>
    public const float Absorption = 0.15f;

    /// <summary>Seconds in which the echo of a World without limits loses 60 dB.</summary>
    public const float OpenEchoTime = 1.5f;

    /// <summary>Seconds that the size of a Volume can lead to.</summary>
    public const float ShortestEchoTime = 0.2f, LongestEchoTime = 4f;

    /// <summary>Hz; what is above it is a high tone to EchoBrightness.</summary>
    public const float BrightTones = 2_000f;
}

/// <summary>Where the ears are and which way they face, by three unit vectors in the World.</summary>
internal readonly record struct AudioEars(Vector3 Position, Vector3 Right, Vector3 Up, Vector3 Back)
{
    /// <summary>The ears of an Entity that faces its -Z axis, by the row-major 3x4 matrix of its GlobalTransform.</summary>
    public static AudioEars At(ReadOnlySpan<float> matrix)
    {
        var back = Unit(new Vector3(matrix[2], matrix[6], matrix[10]), Vector3.UnitZ);
        var right = Unit(Vector3.Cross(new Vector3(matrix[1], matrix[5], matrix[9]), back), Vector3.UnitX);
        return new AudioEars(new Vector3(matrix[3], matrix[7], matrix[11]), right, Vector3.Cross(back, right), back);
    }

    private static Vector3 Unit(Vector3 v, Vector3 otherwise) => v.Length() is > 1e-6f and var length ? v / length : otherwise;
}

/// <summary>
/// What a sound at a place sounds like to the ears. It is worked out here once, so that every Host plays the same; a Host only
/// carries it out.
/// </summary>
internal static class AudioSpace
{
    /// <summary>
    /// Where <paramref name="source"/> is as the ears see it: right, up and back. It is a unit vector from
    /// <paramref name="refDistance"/> on and shorter within, so that a source does not change sides at once as the ears walk
    /// through it.
    /// </summary>
    public static Vector3 Direction(in AudioEars ears, Vector3 source, float refDistance, out float distance)
    {
        var to = source - ears.Position;
        distance = to.Length();
        to /= MathF.Max(MathF.Max(distance, refDistance), 1e-6f);
        return new Vector3(Vector3.Dot(to, ears.Right), Vector3.Dot(to, ears.Up), Vector3.Dot(to, ears.Back));
    }

    /// <summary>
    /// How much of the loudness is left at a distance: all of it up to <paramref name="refDistance"/>, none from
    /// <paramref name="maxDistance"/> on, and in between the inverse curve, moved down so that it ends in silence.
    /// </summary>
    public static float Attenuation(float distance, float refDistance, float maxDistance, float rolloff)
    {
        refDistance = MathF.Max(refDistance, 0.001f);
        if (distance >= maxDistance) return 0f;
        if (distance <= refDistance || rolloff <= 0f) return 1f;
        // The curve less its value at the end, over what that leaves of 1. Written out like that it would be 0 / 0 for a very small rolloff.
        return refDistance / (refDistance + rolloff * (distance - refDistance)) * (maxDistance - distance) / (maxDistance - refDistance);
    }

    /// <summary>The equal-power panning of the Web Audio standard: loudness in each ear, whose squares sum to 1.</summary>
    /// <param name="direction">What <see cref="Direction"/> gives.</param>
    public static (float Left, float Right) Pan(Vector3 direction)
    {
        var (right, left) = MathF.SinCos((MathF.Asin(Math.Clamp(direction.X, -1f, 1f)) + MathF.PI / 2f) / 2f);
        return (left, right);
    }

    /// <summary>
    /// The way of length 1 in which a head hears a source. One that is closer than RefDistance rises, and right at the ears it is
    /// above, where both of them hear the same.
    /// </summary>
    /// <param name="direction">What <see cref="Direction"/> gives.</param>
    public static Vector3 AroundHead(Vector3 direction)
    {
        var length = direction.Length();
        if (length < 0.9999f) direction.Y += 1f - length;
        length = direction.Length();
        return length > 1e-3f ? direction / length : Vector3.UnitY;
    }

    /// <summary>The frequency in Hz above which a sound from <paramref name="distance"/> meters is dull, for walls and the air take high tones first.</summary>
    /// <param name="blocked">From 0, nothing in between, to 1, a closed wall.</param>
    public static float Cutoff(float distance, float blocked) => MathF.Min(
        AudioTuning.OpenCutoff * MathF.Pow(AudioTuning.WallCutoff / AudioTuning.OpenCutoff, blocked),
        AudioTuning.AirCutoff * MathF.Sqrt(AudioTuning.AirDistance / distance));

    /// <summary>How much of the loudness gets through what is in between.</summary>
    public static float Through(float blocked) => MathF.Pow(10f, -AudioTuning.WallLoss * blocked / 20f);

    /// <summary>How much faster a sound plays that comes closer, and slower that goes away: 1 is as recorded, and it stays between 0.5 and 2.</summary>
    /// <param name="factor">1 as in air, 0 not at all.</param>
    /// <param name="before">The distance <paramref name="dt"/> seconds ago.</param>
    public static float Doppler(float factor, float before, float distance, float dt)
    {
        var speed = (distance - before) / dt;
        return MathF.Abs(speed) <= AudioTuning.JumpSpeed ? Math.Clamp(1f - factor * speed / AudioTuning.SpeedOfSound, 0.5f, 2f) : 1f;
    }
}
