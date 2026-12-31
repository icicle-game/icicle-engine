using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio.Tests;

/// <summary>What a sound at a place sounds like to the ears.</summary>
public sealed class AudioSpaceTests
{
    /// <summary>At the origin, facing -Z.</summary>
    private static readonly AudioEars Ears = AudioEars.At(TransformMath.GlobalMatrix(new Transform()));

    // By hand: at 3 m the inverse curve is 1/3 and at 50 m it is 1/50, so (1/3 - 1/50) / (1 - 1/50) is left.
    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, 1f)]
    [InlineData(3f, 0.319728f)]
    [InlineData(49.9f, 0.0000409f)]
    [InlineData(50f, 0f)]
    [InlineData(1000f, 0f)]
    public void ASourceFadesFromItsRefDistanceToSilenceAtItsMaxDistance(float distance, float loudness) =>
        Assert.Equal(loudness, AudioSpace.Attenuation(distance, 1f, 50f, 1f), 5);

    // The less it fades, the closer its curve is to the straight line from 1 at 1 m to 0 at 50 m: 46/49 at 4 m.
    [Theory]
    [InlineData(1e-4f)]
    [InlineData(1e-9f)]
    public void ASourceThatHardlyFadesIsHeard(float rolloff) =>
        Assert.Equal(0.93878f, AudioSpace.Attenuation(4f, 1f, 50f, rolloff), 0.001f);

    [Fact]
    public void ARolloffOfZeroKeepsFullLoudnessUpToTheMaxDistance()
    {
        Assert.Equal(1f, AudioSpace.Attenuation(49.9f, 1f, 50f, 0f));
        Assert.Equal(0f, AudioSpace.Attenuation(50f, 1f, 50f, 0f));
    }

    [Fact]
    public void AMaxDistanceWithinTheRefDistanceCutsOff()
    {
        Assert.Equal(1f, AudioSpace.Attenuation(1.9f, 5f, 2f, 1f));
        Assert.Equal(0f, AudioSpace.Attenuation(2f, 5f, 2f, 1f));
    }

    // The equal-power formula of the Web Audio standard at a pan of azimuth / 90 degrees.
    [Theory]
    [InlineData(0f, 0f, -5f, 0.707107f, 0.707107f)] // ahead
    [InlineData(5f, 0f, 0f, 0f, 1f)] // to the right
    [InlineData(-5f, 0f, 0f, 1f, 0f)]
    [InlineData(5f, 0f, -5f, 0.382683f, 0.923880f)] // 45 degrees to the right
    [InlineData(5f, 0f, 5f, 0.382683f, 0.923880f)] // the same behind
    [InlineData(0f, 5f, 0f, 0.707107f, 0.707107f)] // overhead
    [InlineData(0f, 0f, 0f, 0.707107f, 0.707107f)] // inside the head
    [InlineData(0.5f, 0f, 0f, 0.5f, 0.8660254f)] // closer than its RefDistance, so half way back to the middle: 30 degrees
    public void ASourceIsHeardFromWhereItIs(float x, float y, float z, float left, float right)
    {
        var heard = AudioSpace.Pan(AudioSpace.Direction(Ears, new Vector3(x, y, z), refDistance: 1f, out _));
        Assert.Equal(left, heard.Left, 5);
        Assert.Equal(right, heard.Right, 5);
    }

    [Fact]
    public void TurnedEarsHearTheWorldTurned()
    {
        // Facing -X, so that what is at -Z is on the right.
        var ears = AudioEars.At(TransformMath.GlobalMatrix(new Transform(new Vector3(10f, 2f, 3f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2))));
        var direction = AudioSpace.Direction(ears, new Vector3(10f, 2f, -4f), 1f, out var distance);
        Assert.Equal(7f, distance, 5);
        Assert.Equal(1f, direction.X, 5);
        Assert.Equal(0f, direction.Y, 5);
        Assert.Equal(0f, direction.Z, 5);
    }
}
