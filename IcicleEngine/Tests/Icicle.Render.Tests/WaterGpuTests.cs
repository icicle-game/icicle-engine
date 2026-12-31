using System.Numerics;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

public sealed class WaterGpuTests
{
    private static readonly Vector3 Red = new(1f, 0f, 0f);

    private static Task<ScreenSpaceStage> StageAsync(string path = "icicle.forwardPlus") =>
        ScreenSpaceStage.SunlitAsync(path, new(0.3f, 1f, 0.2f), plugins: [WaterPlugin.Instance]);

    private static Entity Fill(ScreenSpaceStage stage, Vector3 center, Vector3 half, Water water, VolumeFlags flags = VolumeFlags.Enabled) =>
        stage.App.World.Spawn(new Transform(center), new Volume { HalfExtents = half, Flags = flags }, water);

    /// <summary>A red plane lies where the waves reach in part: what is higher than it in the simulation has to hide it in the picture.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus", 0f)]
    [InlineData("icicle.forwardPlus", 0.02f)]
    [InlineData("icicle.visibilityBuffer", -0.02f)]
    public async Task TheSurfaceIsDrawnAsHighAsItStandsInTheSimulation(string path, float plane)
    {
        await using var stage = await StageAsync(path);
        var water = new Water { Clarity = 0.01f, Foam = 0f, WaveHeading = 0.4f };
        stage.Box("plane", new(0f, plane - 0.1f, 0f), new(20f, 0.1f, 20f), BuiltInShadingModels.Unlit, Red);
        stage.LightEvenly(Vector3.Zero);
        stage.App.World.Set(stage.Sun, new DirectionalLight { Intensity = 0f });
        Fill(stage, new(0f, -5f, 0f), new(20f, 5f, 20f), water);
        stage.LookFrom(new(0f, 1.2f, 0f), Vector3.Zero);
        var image = await stage.ShootAsync();
        var time = stage.App.World.Resource<TimeData>().Elapsed;
        var waves = new WaterWaves(water);
        var (over, under) = (0, 0);
        for (var y = 0; y < ScreenSpaceStage.Size; y += 2)
        for (var x = 0; x < ScreenSpaceStage.Size; x += 2)
        {
            var at = stage.Seen((x, y), plane);
            var above = waves.HeightAt(at.X, at.Z, time) - plane;
            // Of what lies a millimeter deep in this water, a fifth of the red is gone.
            var red = ScreenSpaceStage.Pixel(image, (x, y)).X;
            if (above > 0.002f) { over++; Assert.True(red < 220f, $"{above} m over the plane at {at}: {red}"); }
            if (above < -0.001f) { under++; Assert.True(red > 250f, $"{-above} m under the plane at {at}: {red}"); }
        }
        Assert.True(over > 1000 && under > 1000, $"{over} over, {under} under");
    }
    /// <summary>Where squares of different sizes meet nothing shows through: no pixel is as red as the ground far below.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task NoGapOpensInASea(string path)
    {
        await using var stage = await StageAsync(path);
        stage.Box("ground", new(0f, -30f, 0f), new(400f, 0.1f, 400f), BuiltInShadingModels.Unlit, Red);
        stage.LightEvenly(new(0.1f));
        Fill(stage, new(0f, -5f, 0f), new(5f), new Water { Clarity = 0.01f, Foam = 0f, WaveHeight = 2f, WaveLength = 12f }, VolumeFlags.Enabled | VolumeFlags.Unbound);
        foreach (var (eye, at) in new (Vector3, Vector3)[]
            { (new(0f, 2f, 0f), new(-10f, 0f, -10f)), (new(3.3f, 12f, 1.7f), new(8f, 0f, 9f)), (new(-40.4f, 30f, 7f), new(-41f, 0f, 8f)), (new(71f, 60f, 7f), new(0f, 0f, 0f)), (new(1.23f, 120f, 7f), new(2f, 0f, 7.1f)) })
        {
            stage.LookFrom(eye, at);
            var image = await stage.ShootAsync();
            for (var y = 0; y < ScreenSpaceStage.Size; y++)
            for (var x = 0; x < ScreenSpaceStage.Size; x++)
            {
                var pixel = ScreenSpaceStage.Pixel(image, (x, y));
                Assert.False(pixel.X > pixel.Y + 60f, $"from {eye} at {x}, {y}: {pixel}");
            }
        }
    }

    /// <summary>The camera sees 500 m far, and the horizon is where the sea is 100 m below it, however far that is away.</summary>
    [Fact]
    public async Task ASeaReachesTheHorizonHoweverFarTheCameraSees()
    {
        await using var stage = await StageAsync();
        stage.LightEvenly(new(1f));
        Fill(stage, new(0f, -5f, 0f), new(5f), new Water { WaveHeight = 0f }, VolumeFlags.Enabled | VolumeFlags.Unbound);
        stage.LookFrom(new(20_000f, 100f, 0f), new(20_000f, 100f, -100f));
        var image = await stage.ShootAsync();
        Assert.True(ScreenSpaceStage.Pixel(image, (128, 126)).X > 250f, "the sky starts lower than it should");
        for (var y = 130; y < 256; y += 5) Assert.True(ScreenSpaceStage.Pixel(image, (128, y)).X < 240f, $"there is no sea at {y}");
    }

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task WaterTakesMoreOfTheLightTheDeeperItIs(string path)
    {
        await using var stage = await StageAsync(path);
        stage.LightEvenly(Vector3.Zero);
        // Steps that go down into the water: dry, a hand deep, 2 m, 8 m and 40 m.
        float[] depths = [-0.2f, 0.1f, 2f, 8f, 40f];
        for (var i = 0; i < depths.Length; i++)
            stage.Box($"step{i}", new(i - 2f, -depths[i] - 0.5f, 0f), new(0.5f, 0.5f, 4f), BuiltInShadingModels.Unlit, Vector3.One);
        Fill(stage, new(0f, -50f, 0f), new(20f, 50f, 20f), new Water { WaveHeight = 0f, Clarity = 8f, Foam = 0f, Color = new(0.01f, 0.05f, 0.05f) });
        stage.LookFrom(new(0f, 200f, 0f), Vector3.Zero);
        var seen = new Vector3[depths.Length];
        for (var i = 0; i < depths.Length; i++)
        {
            stage.LookFrom(new(i - 2f, 6f, 0f), new(i - 2f, 0f, 0f));
            seen[i] = ScreenSpaceStage.Pixel(await stage.ShootAsync(), (128, 128));
        }
        Assert.True(seen[0].X > 250f, $"dry: {seen[0]}");
        Assert.True(seen[1].Y > 235f, $"a hand deep: {seen[1]}");
        for (var i = 1; i < depths.Length; i++) Assert.True(seen[i].X < seen[i - 1].X && seen[i].Y < seen[i - 1].Y, $"{seen[i]} below {seen[i - 1]}");
        // Red goes first, and of what lies as deep as the water is clear about a third is left: 98 % of it goes through the surface, and the picture has a gamma of 2.2.
        Assert.True(seen[2].X < seen[2].Y - 20f, $"2 m: {seen[2]}");
        var left = (Linear(seen[3].X) + Linear(seen[3].Y) + Linear(seen[3].Z)) / 3f;
        Assert.InRange(left, 0.25f, 0.42f);
        Assert.True(Linear(seen[4].Y) < 0.08f, $"40 m: {seen[4]}");

        static float Linear(float value) => MathF.Pow(value / 255f, 2.2f);
    }

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task StillWaterMirrorsWhatThePictureShowsWhereThatIsSwitchedOn(string path)
    {
        await using var stage = await StageAsync(path);
        stage.LightEvenly(Vector3.Zero);
        stage.Box("wall", new(0f, 2f, -6f), new(1.5f, 2f, 0.1f), BuiltInShadingModels.Unlit, Red);
        Fill(stage, new(0f, -5f, 0f), new(30f, 5f, 30f), new Water { WaveHeight = 0f, Foam = 0f });
        stage.LookFrom(new(0f, 1f, 6f), new(0f, 0.6f, -6f));
        // The middle of the wall, 2 m high and 12 m away, shows in the water a third of the way there from an eye 1 m high.
        var at = stage.At(new(0f, 0f, 2f));
        var off = ScreenSpaceStage.Pixel(await stage.ShootAsync(), at);
        var on = ScreenSpaceStage.Pixel(await stage.ShootAsync(("ssrEnabled", 1u)), at);
        Assert.True(off.X < 40f, $"off: {off}");
        Assert.True(on.X > off.X + 60f && on.X > 3f * on.Y, $"on: {on}, off: {off}");
    }

    /// <summary>The squares that one camera needs are not those of another, and would lie in its way.</summary>
    /// <summary>From a shore that goes down evenly the water gets darker evenly, also where one looks along it and the bent view meets the ground in front.</summary>
    [Fact]
    public async Task OverAnEvenSlopeTheWaterGetsDarkerWithoutAJump()
    {
        await using var stage = await StageAsync();
        stage.LightEvenly(Vector3.Zero);
        var slope = stage.Box("slope", default, new(60f, 0.01f, 60f), BuiltInShadingModels.Unlit, Vector3.One);
        // Out of the water 1 m in front of the middle, and 0.12 m deeper with every meter.
        stage.App.World.Set(slope, stage.App.World.Get<Transform>(slope) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan(0.12f)), Translation = new(0f, -0.48f, -5f) });
        Fill(stage, new(0f, -15f, 0f), new(60f, 15f, 60f), new Water { WaveHeight = 0f, Foam = 0f, Clarity = 2f });
        stage.LookFrom(new(3f, 1.2f, 3f), new(0f, -0.2f, -5f));
        var image = await stage.ShootAsync();
        var (last, darkest) = (255f, 255f);
        for (var y = 250; y > 110; y--)
        {
            var seen = ScreenSpaceStage.Pixel(image, (128, y)).X;
            Assert.True(MathF.Abs(seen - last) < 12f || last > 250f, $"{last} and then {seen} at {y}");
            (last, darkest) = (seen, MathF.Min(darkest, seen));
        }
        Assert.True(darkest < 120f, $"nowhere darker than {darkest}");
    }

    [Fact]
    public async Task AThingThatFloatsLeavesTheWaterBeyondItAsItWas()
    {
        await using var stage = await StageAsync();
        stage.LightEvenly(Vector3.Zero);
        var slope = stage.Box("slope", default, new(60f, 0.01f, 60f), BuiltInShadingModels.Unlit, Vector3.One);
        stage.App.World.Set(slope, stage.App.World.Get<Transform>(slope) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan(0.12f)), Translation = new(0f, -0.48f, -5f) });
        var crate = stage.Box("crate", new(0f, 0.2f, -2f), new(1f, 1f, 1f), BuiltInShadingModels.Unlit, new(1f, 0f, 0f));
        Fill(stage, new(0f, -15f, 0f), new(60f, 15f, 60f), new Water { WaveHeight = 0f, Foam = 0f, Clarity = 2f });
        stage.LookFrom(new(0f, 1.6f, 3f), new(0f, 0f, -5f));
        var image = await stage.ShootAsync();
        stage.App.World.Set(crate, stage.App.World.Get<Transform>(crate) with { Translation = new(0f, 500f, 0f) });
        var without = await stage.ShootAsync();
        var top = Enumerable.Range(0, 200).First(y => ScreenSpaceStage.Pixel(image, (128, y)) is { X: > 200f, Y: < 60f });
        for (var y = top - 3; y > top - 15; y--)
        {
            var (beyond, before) = (ScreenSpaceStage.Pixel(image, (128, y)), ScreenSpaceStage.Pixel(without, (128, y)));
            Assert.True(Vector3.Distance(beyond, before) < 4f, $"{beyond} beyond the crate and {before} without it at {y}, the crate ends at {top}");
        }
    }

    /// <summary>Light that meets the surface from below at more than 48.6 degrees off the vertical does not get out, so nothing above is seen there.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task FromBelowOneSeesOutOverheadAndTheFloorMirroredFurtherOff(string path)
    {
        await using var stage = await StageAsync(path);
        stage.LightEvenly(Vector3.Zero);
        stage.Box("ceiling", new(0f, 3f, 0f), new(40f, 0.1f, 40f), BuiltInShadingModels.Unlit, Red);
        stage.Box("floor", new(0f, -4f, 0f), new(40f, 0.1f, 40f), BuiltInShadingModels.Unlit, new(0f, 1f, 0f));
        Fill(stage, new(0f, -5f, 0f), new(40f, 5f, 40f), new Water { WaveHeight = 0f });
        var eye = new Vector3(0f, -2f, 0f);
        stage.LookFrom(eye, new(2.4f, 0f, 0f));
        var image = await stage.ShootAsync();
        var (overhead, further) = (0, 0);
        for (var y = 0; y < ScreenSpaceStage.Size; y += 3)
        for (var x = 0; x < ScreenSpaceStage.Size; x += 3)
        {
            var way = stage.Seen((x, y), 0f) - eye;
            var angle = MathF.Atan2(new Vector2(way.X, way.Z).Length(), way.Y) * 180f / MathF.PI;
            var red = ScreenSpaceStage.Pixel(image, (x, y)).X;
            if (angle < 42f) { overhead++; Assert.True(red > 200f, $"{angle} degrees: {red}"); }
            // The wind leans the surface by up to three degrees.
            if (angle > 55f) { further++; Assert.True(red < 40f, $"{angle} degrees: {red}"); }
        }
        Assert.True(overhead > 300 && further > 300, $"{overhead} overhead, {further} further");

        // Looking level, the floor is in the picture and shows in the surface above it, where that is switched on.
        stage.LookFrom(eye, new(10f, -2f, 0f));
        var without = ScreenSpaceStage.Pixel(await stage.ShootAsync(), (128, 70)).Y;
        var with = ScreenSpaceStage.Pixel(await stage.ShootAsync(("ssrEnabled", 1u)), (128, 70)).Y;
        Assert.True(with > without + 100f, $"{without} without, {with} with");
    }

    [Fact]
    public async Task ACameraIsNotShownTheSquaresOfAnother()
    {
        await using var stage = await StageAsync();
        stage.LightEvenly(new(0.4f));
        Fill(stage, new(0f, -5f, 0f), new(80f, 5f, 80f), new Water { WaveHeight = 1.5f });
        stage.LookFrom(new(0f, 3f, 0f), new(10f, 0f, 10f));
        var alone = await stage.ShootAsync();
        var time = stage.App.World.Resource<TimeData>();
        var surface = stage.App.World.Resource<WaterSurface>();
        var squares = surface.Squares;
        stage.App.World.Spawn(new Transform(new Vector3(40f, 80f, 40f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -1.5f)), new Projection(), new Camera { Order = -1 });
        stage.App.World.Resource<GameClock>().Paused = true;
        var both = await stage.ShootAsync();
        Assert.True(surface.Squares > squares);
        Assert.Equal(time.Elapsed, stage.App.World.Resource<TimeData>().Elapsed);
        Assert.Equal(alone.Pixels, both.Pixels);
    }

    [Fact]
    public async Task TheShadowPagesOfTheSunStayWhileWavesRunAndTheCameraMoves()
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync("icicle.visibilityBuffer", new(0.3f, 1f, 0.2f), [WaterPlugin.Instance], ("virtualShadows", 1u));
        stage.Box("ground", new(0f, -2f, 0f), new(30f, 0.1f, 30f), BuiltInShadingModels.Pbr, Vector3.One);
        Fill(stage, new(0f, -5f, 0f), new(30f, 5f, 30f), new Water());
        stage.LookFrom(new(0f, 3f, 0f), new(3f, 0f, 3f));
        await stage.ShootAsync();
        var drawn = 0u;
        for (var i = 0; i < 4; i++)
        {
            // Not far enough for the light to need other pages, but the rings follow.
            stage.LookFrom(new(0.05f * i, 3f, 0f), new(3f + 0.05f * i, 0f, 3f));
            stage.App.Step(1.0 / 60.0);
            drawn += (await stage.ShadowPagesAsync()).Drawn;
        }
        Assert.InRange(drawn, 0u, 4u);
    }

    [Fact]
    public async Task ItIsTheSameWorldWhetherItsWaterIsDrawnOrNot()
    {
        async Task<string> HashAsync(bool drawn)
        {
            await using var stage = await StageAsync();
            var water = Fill(stage, new(0f, -5f, 0f), new(30f, 5f, 30f), new Water());
            if (!drawn) stage.App.World.InsertObjectResource(VisibilityComponents.RenderHidden, new RenderHiddenState(new HashSet<Entity> { water }, Only: false, Version: 1));
            for (var i = 0; i < 5; i++) stage.App.Step(1.0 / 60.0);
            Assert.Equal(drawn, stage.App.World.Resource<WaterSurface>().Squares > 0);
            return WorldHasher.Compute(stage.App.World).Hash;
        }
        Assert.Equal(await HashAsync(drawn: false), await HashAsync(drawn: true));
    }
}
