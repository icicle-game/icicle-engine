using System.Numerics;
using Icicle.Core;
using Icicle.Nature;

namespace Icicle.Render.Tests;

public sealed class WaterTests
{
    private static async Task<App> StartAsync()
    {
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default, WaterPlugin.Instance]));
        await app.StartAsync();
        return app;
    }

    private static Entity Pond(App app, Vector3 center, Vector3 half, Water water, VolumeFlags flags = VolumeFlags.Enabled, float yaw = 0f) =>
        app.World.Spawn(new Transform(center, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)), new Volume { HalfExtents = half, Flags = flags }, water);

    [Fact]
    public void AllWavesTogetherAreAsHighAsTheWaterSays()
    {
        var waves = new WaterWaves(new Water { WaveHeight = 2f, WaveLength = 20f });
        float low = 0f, high = 0f, sum = 0f;
        for (var i = 0; i < 200_000; i++)
        {
            var height = waves.HeightAt(i % 447 * 1.37f, i / 447 * 2.11f, 3f);
            (low, high, sum) = (MathF.Min(low, height), MathF.Max(high, height), sum + height);
        }
        Assert.InRange(high - low, 1.4f, 2f);
        // Crests are sharper than troughs, so they stand further from the calm surface.
        Assert.True(high > -low, $"{high} above, {-low} below");
        Assert.InRange(sum / 200_000, -0.02f, 0.02f);
    }

    // A wave 20 m long runs at 5.59 m/s on deep water: the root of 9.81 m/s² times its length over 2 pi.
    [Theory]
    [InlineData(0f, 0f, -1f)]
    [InlineData(MathF.PI / 2f, -1f, 0f)]
    [InlineData(MathF.PI, 0f, 1f)]
    public void WavesRunWhereTheyHeadAsFastAsOnDeepWater(float heading, float x, float z)
    {
        var waves = new WaterWaves(new Water { WaveHeight = 2f, WaveLength = 20f, WaveHeading = heading });
        float AlikeAfterASecond(Vector2 way)
        {
            var sum = 0f;
            for (var i = 0; i < 20_000; i++)
            {
                var (px, pz) = (i % 141 * 1.37f, i / 141 * 2.11f);
                sum += waves.HeightAt(px, pz, 0f) * waves.HeightAt(px + way.X, pz + way.Y, 1f);
            }
            return sum;
        }
        var along = AlikeAfterASecond(new Vector2(x, z) * 5.59f);
        Assert.True(along > 0f);
        foreach (var other in new[] { new Vector2(x, z) * 2f, new Vector2(x, z) * 9f, new Vector2(-x, -z) * 5.59f, new Vector2(z, -x) * 5.59f, new Vector2(-z, x) * 5.59f })
            Assert.True(along > AlikeAfterASecond(other), $"{other} fits better than {x}, {z}");
    }

    [Fact]
    public async Task ADepthIsMeasuredFromTheSurfaceOfTheWaterAPointIsIn()
    {
        await using var app = await StartAsync();
        Pond(app, new(10f, -5f, 0f), new(4f, 5f, 2f), new Water { WaveHeight = 0f });
        Assert.Equal(2f, Water.DepthAt(app.World, new(10f, -2f, 0f)), 1e-5f);
        Assert.Equal(9f, Water.DepthAt(app.World, new(13.9f, -9f, -1.9f)), 1e-5f);
        Assert.Equal(0f, Water.DepthAt(app.World, new(10f, 0.5f, 0f)));
        Assert.Equal(0f, Water.DepthAt(app.World, new(15f, -2f, 0f)));
        Assert.Equal(0f, Water.DepthAt(app.World, new(10f, -10.5f, 0f)));
    }

    [Fact]
    public async Task ATurnedAndScaledBoxHoldsTheWaterItShows()
    {
        await using var app = await StartAsync();
        var pond = Pond(app, new(0f, 0f, 0f), new(4f, 1f, 1f), new Water { WaveHeight = 0f }, yaw: MathF.PI / 2f);
        app.World.Set(pond, app.World.Get<Transform>(pond) with { Scale = new(1f, 2f, 1f) });
        Assert.Equal(2f, Water.DepthAt(app.World, new(0f, 0f, 3.5f)), 1e-5f);
        Assert.Equal(0f, Water.DepthAt(app.World, new(3.5f, 0f, 0f)));
    }

    [Fact]
    public async Task ASeaReachesEverywhere()
    {
        await using var app = await StartAsync();
        Pond(app, new(0f, -5f, 0f), new(4f, 5f, 2f), new Water { WaveHeight = 0f }, VolumeFlags.Enabled | VolumeFlags.Unbound);
        Assert.Equal(70f, Water.DepthAt(app.World, new(3000f, -70f, 900f)), 1e-4f);
    }

    [Fact]
    public async Task WhereWatersOverlapTheHighestSurfaceCounts()
    {
        await using var app = await StartAsync();
        Pond(app, new(0f, -5f, 0f), new(50f, 5f, 50f), new Water { WaveHeight = 0f });
        Pond(app, new(0f, -2f, 0f), new(3f, 5f, 3f), new Water { WaveHeight = 0f });
        // Its floor is at 10 m, so it is not above what is under water in the others.
        Pond(app, new(0f, 15f, 0f), new(3f, 5f, 3f), new Water { WaveHeight = 0f });
        Pond(app, new(0f, 0f, 0f), new(3f, 50f, 3f), new Water { WaveHeight = 0f }, VolumeFlags.None);
        Assert.Equal(4f, Water.DepthAt(app.World, new(0f, -1f, 0f)), 1e-5f);
        Assert.Equal(1f, Water.DepthAt(app.World, new(10f, -1f, 0f)), 1e-5f);
        Assert.Equal(8f, Water.DepthAt(app.World, new(0f, 12f, 0f)), 1e-5f);
    }

    [Theory]
    [InlineData(VolumeShape.Sphere, 0f, "is no box")]
    [InlineData(VolumeShape.Box, 0.3f, "is tilted")]
    public async Task WaterThatCannotLieLevelInABoxIsLeftOutAndTheLogSaysSo(VolumeShape shape, float tilt, string why)
    {
        await using var app = await StartAsync();
        app.World.Spawn(
            new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, tilt)), new Volume { Shape = shape, HalfExtents = new(5f) }, new Water());
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(0f, Water.DepthAt(app.World, new(0f, -2f, 0f)));
        Assert.Single(app.Log.Read().Records, entry => entry.Message.Contains(why, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    public async Task WavesWithoutALengthAreNoWaterAndTheLogSaysSo(float length)
    {
        await using var app = await StartAsync();
        Pond(app, default, new(5f), new Water { WaveLength = length });
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        Assert.Equal(0f, Water.DepthAt(app.World, new(0f, 2f, 0f)));
        Assert.Single(app.Log.Read().Records, static entry => entry.Message.Contains("waveLength", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLookUnderWaterBeginsAtTheWavesInFrontOfTheCamera(bool isSea)
    {
        await using var app = await StartAsync();
        var world = app.World;
        world.Spawn(new Transform(), new PostProcess { Exposure = 1f });
        world.Spawn(
            new Transform(new(0f, -10f, 0f)),
            new Volume { HalfExtents = new(50f, 10f, 50f), Flags = isSea ? VolumeFlags.Enabled | VolumeFlags.Unbound : VolumeFlags.Enabled },
            new Water { WaveHeight = 2f, WaveLength = 20f }, new PostProcess { Exposure = 0.25f }, new FogVolume { Density = 0.2f });
        app.Step(1.0 / 60.0);
        (float Exposure, bool IsFoggy) At(Vector3 eye) => LightingComponents.ExtractFromWorld(world, cameraPosition: eye) is var seen
            ? (seen.PostProcess!.Exposure, seen.FogVolumes.Length > 0) : default;

        var (above, below) = (false, false);
        for (var x = -40f; x <= 40f; x += 3.7f)
        {
            var surface = Water.DepthAt(world, new(x, -5f, x / 2f)) - 5f;
            (above, below) = (above || surface > 0.2f, below || surface < -0.2f);
            Assert.Equal((0.25f, true), At(new(x, surface - 0.01f, x / 2f)));
            Assert.Equal((1f, false), At(new(x, surface + 0.01f, x / 2f)));
        }
        Assert.True(above && below, "the waves never left the calm surface");
        Assert.Equal((0.25f, true), At(new(0f, -19f, 0f)));
        Assert.Equal(isSea ? 0.25f : 1f, At(new(0f, -21f, 0f)).Exposure);
        // Beside a lake the camera is not in it, but from below its surface one sees into it.
        Assert.Equal((isSea ? 0.25f : 1f, true), At(new(60f, -5f, 0f)));
        Assert.Equal((1f, false), At(new(60f, 3f, 0f)));
    }

    [Fact]
    public async Task TheLookUnderWaterFadesOverTheBlendRadius()
    {
        await using var app = await StartAsync();
        app.World.Spawn(new Transform(), new PostProcess { Exposure = 1f });
        app.World.Spawn(new Transform(new(0f, -10f, 0f)), new Volume { HalfExtents = new(50f, 10f, 50f), BlendRadius = 1f }, new Water { WaveHeight = 0f }, new PostProcess { Exposure = 0f });
        app.Step(1.0 / 60.0);
        Assert.Equal(0.5f, LightingComponents.ExtractFromWorld(app.World, cameraPosition: new(3f, 0.5f, 0f)).PostProcess!.Exposure, 1e-4f);
    }

    /// <summary>
    /// Between a small square and a large one no gap opens if along their edge all vertices of the small one have slid to those of the large one,
    /// and none of the large one has set off to the next ring. How far they have is what the shader works out from the distance to the eye.
    /// </summary>
    [Theory]
    [InlineData(0f, 0f, 1.7f)]
    [InlineData(17.3f, -61.2f, 0.4f)]
    [InlineData(99.9f, 40f, 3f)]
    [InlineData(-300f, 12f, 25f)]
    [InlineData(5f, 5f, -4f)]
    public void TheSquaresOfASurfaceCoverItOnceAndFitTogether(float x, float z, float above)
    {
        const float Cell = 0.08f;
        var (eye, half) = (new Vector2(x, z), new Vector2(100f, 63f));
        var tiles = new List<WaterTile>();
        WaterRings.Select(eye, above, half, Cell, tiles);
        WaterTile[] At(Vector2 point) => [.. tiles.Where(tile =>
        {
            var side = WaterRings.SideOf(tile.Level, Cell);
            return point.X >= tile.X * side && point.X < (tile.X + 1) * side && point.Y >= tile.Z * side && point.Y < (tile.Z + 1) * side;
        })];
        float Slid(WaterTile tile, Vector2 point) =>
            (MathF.Sqrt((point - eye).LengthSquared() + above * above) / (WaterRings.SideOf(tile.Level, Cell) * WaterRings.Reach) - WaterRings.SlideFrom) / (WaterRings.SlideTo - WaterRings.SlideFrom);
        var random = new Random(4);
        for (var i = 0; i < 2000; i++)
        {
            var point = (new Vector2(random.NextSingle(), random.NextSingle()) * 2f - Vector2.One) * half;
            var tile = Assert.Single(At(point));
            var side = WaterRings.SideOf(tile.Level, Cell);
            // Across each edge, at the height of the point.
            foreach (var (edge, over) in new (Vector2, Vector2)[]
                { (new(tile.X * side, point.Y), new(-1f, 0f)), (new((tile.X + 1) * side, point.Y), new(1f, 0f)), (new(point.X, tile.Z * side), new(0f, -1f)), (new(point.X, (tile.Z + 1) * side), new(0f, 1f)) })
            {
                if (At(edge + over * 0.01f) is not [var next] || next.Level == tile.Level) continue;
                Assert.Equal(1, Math.Abs(next.Level - tile.Level));
                var (small, large) = next.Level < tile.Level ? (next, tile) : (tile, next);
                Assert.True(Slid(small, edge) >= 1f, $"{small} has not slid to {large} at {edge}");
                Assert.True(Slid(large, edge) <= 0f, $"{large} slides at {edge}, where {small} is");
            }
        }
    }

    [Fact]
    public void ALargerSurfaceIsDrawnWithHardlyMoreSquares()
    {
        int Squares(float? half, float above = 2f)
        {
            var tiles = new List<WaterTile>();
            WaterRings.Select(Vector2.Zero, above, half is { } h ? new(h) : null, 0.08f, tiles);
            return tiles.Count;
        }
        var lake = Squares(100f);
        Assert.InRange(lake, 100, 1300);
        // Ten thousand times the area.
        Assert.InRange(Squares(10_000f), lake, 2.5f * lake);
        Assert.InRange(Squares(null), lake, 3f * lake);
        Assert.InRange(Squares(null, above: 400f), 100, 3f * lake);
    }
}
