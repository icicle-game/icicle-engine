using System.Numerics;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Tests;

public sealed class SunCascadesTests
{
    private const int Size = 2048;
    private static readonly Vector3 ToSun = Vector3.Normalize(new(0.4f, 1f, 0.3f));
    private static readonly float[] Lens = CameraComponents.ProjectionMatrix(new ProjectionData { Kind = "perspective", FovY = 1f, Near = 0.1f, Far = 500f }, 1600, 900);

    private static float[] Placed(Vector3 at, Quaternion turn)
    {
        var (x, y, z) = (Vector3.Transform(Vector3.UnitX, turn), Vector3.Transform(Vector3.UnitY, turn), Vector3.Transform(Vector3.UnitZ, turn));
        return [x.X, y.X, z.X, at.X, x.Y, y.Y, z.Y, at.Y, x.Z, y.Z, z.Z, at.Z];
    }

    private static SunCascades Fit(Vector3 eye, Quaternion look, int count = 4) => SunCascades.Fit(Placed(eye, look), Lens, ToSun, new() { Cascades = count }, Size);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void EverythingInSightUpToTheShadowDistanceIsWellInsideASquare(int count)
    {
        var look = Quaternion.CreateFromYawPitchRoll(2f, -0.4f, 0.1f);
        var sun = Fit(new(3f, 5f, -7f), look, count);
        Assert.Equal(count, sun.All.Count);
        for (var depth = 0.2f; depth < 100f; depth *= 1.3f)
        {
            foreach (var (x, y) in new[] { (0f, 0f), (-1f, -1f), (1f, 1f), (1f, -1f), (0.5f, 1f) })
            {
                var half = MathF.Tan(0.5f) * depth;
                var world = Vector3.Transform(new(x * half * 16f / 9f, y * half, -depth), look) + new Vector3(3f, 5f, -7f);
                Assert.Contains(sun.All, c => ViewMath.Project(c.ClipFromWorld, world) is { Z: >= 0f and <= 1f } p && MathF.Max(MathF.Abs(p.X), MathF.Abs(p.Y)) < 0.901f);
            }
        }
    }

    [Fact]
    public void TheFirstSquareIsManyTimesFinerThanTheLast()
    {
        var sun = Fit(Vector3.Zero, Quaternion.Identity).All;
        Assert.True(sun[0].Texel < 0.005f && sun[3].Texel > 20f * sun[0].Texel, $"Texels are {string.Join(", ", sun.Select(c => c.Texel))} m wide.");
        Assert.True(sun[0].Texel < sun[1].Texel && sun[1].Texel < sun[2].Texel && sun[2].Texel < sun[3].Texel);
    }

    [Fact]
    public void MovingAndTurningTheCameraMovesASquareByWholeTexels()
    {
        var before = Fit(new(1f, 2f, 3f), Quaternion.Identity).All;
        var random = new Random(5);
        for (var n = 0; n < 50; n++)
        {
            var eye = new Vector3(1f, 2f, 3f) + 4f * new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
            var after = Fit(eye, Quaternion.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() - 0.5f, 0f)).All;
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(before[i].Texel, after[i].Texel);
                var (a, b) = (ViewMath.Project(before[i].ClipFromWorld, Vector3.One), ViewMath.Project(after[i].ClipFromWorld, Vector3.One));
                var (x, y) = ((a.X - b.X) * Size / 2f, (a.Y - b.Y) * Size / 2f);
                Assert.True(MathF.Abs(x - MathF.Round(x)) < 0.02f && MathF.Abs(y - MathF.Round(y)) < 0.02f, $"Square {i} moved by {x}, {y} texels.");
            }
        }
    }
}
