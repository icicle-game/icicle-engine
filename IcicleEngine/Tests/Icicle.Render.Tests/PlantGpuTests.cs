using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

public sealed class PlantGpuTests
{
    public static TheoryData<string> Paths => ["icicle.forwardPlus", "icicle.deferred"];

    private static readonly PlantKind Grass = new() { Name = "Grass", PerSquareMeter = 12f, Range = 20f, Material = "icicle.material:#red" };

    /// <summary>A flat white ground in sunlight, painted all over with plants that are red and give no light back.</summary>
    private static async Task<(ScreenSpaceStage Stage, Entity Ground)> StageAsync(string path, params PlantKind[] kinds)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, new(0.5f, 1f, 0.2f), plugins: [PlantsPlugin.Instance]);
        var assets = stage.App.Assets;
        assets.Create("icicle.material:#red", Look(BuiltInShadingModels.Unlit, new(1f, 0f, 0f)));
        var paint = new PlantField(64, kinds);
        for (var kind = 0; kind < kinds.Length; kind++)
        for (var i = 0; i < 4; i++) paint = paint.Paint(kind, Vector2.Zero, 200f, 1f);
        var ground = stage.App.World.Spawn(new Transform(), new Terrain
        {
            Heights = assets.Create("icicle.terrain:#ground", new TerrainField(64)),
            Material = assets.Create("icicle.material:#white", Look(BuiltInShadingModels.Pbr, new(0.8f), ("roughnessFactor", 1.0))),
        }, new Plants { Paint = assets.Create("icicle.plants:#paint", paint) });
        // Plants come with the ground they stand on, whose meshes have to be made.
        for (var i = 0; i < 3; i++) stage.App.Step(1.0 / 60.0);
        return (stage, ground);
    }

    private static MaterialData Look(ShadingModelDefinition model, Vector3 color, params (string Name, JsonNode? Value)[] more)
    {
        var parameters = more.ToDictionary(StringComparer.Ordinal);
        parameters["baseColorFactor"] = new JsonArray(color.X, color.Y, color.Z, 1.0);
        return MaterialData.Create(model, parameters);
    }

    private static int Red(RgbaImage image, int top = 0, int bottom = ScreenSpaceStage.Size) => Pixels(image, top, bottom).Count(static pixel => pixel.X > 60f && pixel.Y < 0.5f * pixel.X);

    /// <summary>How bright the ground is where no plant hides it.</summary>
    private static float Bare(RgbaImage image) => Pixels(image).Where(static pixel => pixel.Y > 0.8f * pixel.X).Average(static pixel => pixel.Y);

    private static IEnumerable<Vector3> Pixels(RgbaImage image, int top = 0, int bottom = ScreenSpaceStage.Size)
    {
        for (var y = top; y < bottom; y++)
        for (var x = 0; x < ScreenSpaceStage.Size; x++) yield return ScreenSpaceStage.Pixel(image, (x, y));
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task GrassIsThereUpToItsRangeAndFollowsPaintAndSight(string path)
    {
        var (stage, ground) = await StageAsync(path, Grass);
        await using var _ = stage;
        // From above everything in the picture is about as far away as the camera is high.
        var red = new List<int>();
        foreach (var height in new[] { 4f, 14f, 22f })
        {
            stage.LookFrom(new(0f, height, 0.01f), Vector3.Zero);
            red.Add(Red(await stage.ShootAsync()));
        }
        Assert.True(red[0] > 3000, $"{red[0]} pixels of grass");
        Assert.InRange(red[1], 1, red[0] / 2);
        Assert.Equal(0, red[2]);

        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        var world = stage.App.World;
        world.Insert(ground, new Visibility { Mode = VisibilityMode.Hidden });
        Assert.Equal(0, Red(await stage.ShootAsync()));
        world.Insert(ground, new Visibility());
        Assert.Equal(red[0], Red(await stage.ShootAsync()));
        world.Insert(ground, new Plants { Paint = stage.App.Assets.Create("icicle.plants:#bare", new PlantField(64, [Grass])) });
        Assert.Equal(0, Red(await stage.ShootAsync()));
    }

    /// <summary>Grass is no Entity. What a click on it finds is the ground, and what is dropped on it stands where the plant does.</summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task APixelOfGrassAnswersWithTheGroundItGrowsOn(string path)
    {
        var (stage, ground) = await StageAsync(path, Grass);
        await using var _ = stage;
        stage.LookFrom(new(0f, 0.5f, 3f), Vector3.Zero);
        var image = await stage.ShootAsync();
        var blades = (from y in Enumerable.Range(0, ScreenSpaceStage.Size) from x in Enumerable.Range(0, ScreenSpaceStage.Size)
            let pixel = ScreenSpaceStage.Pixel(image, (x, y)) where pixel.X > 60f && pixel.Y < 0.1f * pixel.X select (X: x, Y: y)).ToArray();
        Assert.True(blades.Length > 1000, $"{blades.Length} pixels of grass");
        foreach (var (x, y) in new[] { blades[0], blades[blades.Length / 2] })
        {
            var picked = await CallRpcAsync(stage.App, "render.pick", new JsonObject { ["x"] = x, ["y"] = y });
            Assert.Equal(ground.Raw, picked?["entity"]?.GetValue<ulong>());
            Assert.Equal(0f, picked!["point"]![1]!.GetValue<float>(), 0.01f);
        }
        var box = await CallRpcAsync(stage.App, "render.pick_rect", new JsonObject { ["x"] = blades[0].X, ["y"] = blades[0].Y, ["width"] = 1, ["height"] = 1 });
        Assert.Equal(ground.Raw, Assert.Single(box!["entities"]!.AsArray())!["entity"]!.GetValue<ulong>());
    }

    [Fact]
    public async Task GrassThatHasNoRoomIsToldOfAndComesWhenThereIsSome()
    {
        var (stage, ground) = await StageAsync("icicle.forwardPlus", Grass);
        await using var _ = stage;
        stage.LookFrom(new(300f, 4f, 0.01f), new(300f, 0f, 0f));
        Assert.Equal(0, Red(await stage.ShootAsync()));
        // Something else takes all the room there is but that for 2048 Instances.
        const int Most = 32768;
        stage.Limits = new() { MaxStorageBufferBindingSize = Most * InstancePool.RecordBytes, MaxBufferSize = Most * InstancePool.RecordBytes };
        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        var taken = new List<InstanceOwner>();
        do taken.Add(instances.NewPartOf(ground));
        while (instances.Reserve(taken[^1], ResidentMesh.Of(1f, new GeometryMeshSection(0, 1, 1)), 1024));
        foreach (var one in taken[^3..]) instances.Free(one);
        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        for (var i = 0; i < 10; i++) stage.App.Step(1.0 / 60.0);
        var told = Assert.Single(stage.App.Log.Read().Records, static record => record.Level >= LogLevel.Warn);
        Assert.Contains("The Instance Pool needs", told.Message, StringComparison.Ordinal);
        Assert.Equal(ground.Raw, Assert.Single(told.Data!["entities"]!.AsArray())!.GetValue<ulong>());
        var some = Red(await stage.ShootAsync());

        stage.Limits = null;
        for (var i = 0; i < 40; i++) stage.App.Step(1.0 / 60.0);
        var all = Red(await stage.ShootAsync());
        Assert.True(0 < some && some < all, $"{some} pixels of {all}");
        Assert.Single(stage.App.Log.Read().Records, static record => record.Level >= LogLevel.Warn);
    }

    [Fact]
    public async Task BushesOfMoreClustersThanAPictureHasRoomForAreToldOfAndComeWhenThereIsSome()
    {
        var (stage, ground) = await StageAsync("icicle.forwardPlus", Grass with { Name = "Bush", Shape = PlantShape.Bush, PerSquareMeter = 2f });
        await using var _ = stage;
        stage.LookFrom(new(300f, 4f, 0.01f), new(300f, 0f, 0f));
        Assert.Equal(0, Red(await stage.ShootAsync()));
        stage.Limits = new() { MaxStorageBufferBindingSize = 6 << 20, MaxBufferSize = 6 << 20 };
        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        for (var i = 0; i < 10; i++) stage.App.Step(1.0 / 60.0);
        var told = Assert.Single(stage.App.Log.Read().Records, static record => record.Level >= LogLevel.Warn);
        Assert.Contains("The Visible Clusters buffer needs", told.Message, StringComparison.Ordinal);
        Assert.Equal(ground.Raw, Assert.Single(told.Data!["entities"]!.AsArray())!.GetValue<ulong>());
        var some = Red(await stage.ShootAsync());

        stage.Limits = null;
        for (var i = 0; i < 10; i++) stage.App.Step(1.0 / 60.0);
        var all = Red(await stage.ShootAsync());
        Assert.True(0 < some && some < all, $"{some} pixels of {all}");
        Assert.Single(stage.App.Log.Read().Records, static record => record.Level >= LogLevel.Warn);
    }

    /// <summary>A mesh that is loaded anew may have more clusters in as many sections.</summary>
    [Fact]
    public async Task AnOwnerWhoseMeshChangesIsCountedAnew()
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync("icicle.forwardPlus", Vector3.UnitY);
        stage.Box("floor", Vector3.Zero, Vector3.One, BuiltInShadingModels.Unlit, Vector3.One);
        await stage.ShootAsync();
        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        stage.Limits = new() { MaxStorageBufferBindingSize = 1 << 20, MaxBufferSize = 1 << 20 };
        static GeometryMesh Of(int clusters) => ResidentMesh.Of(1f, new GeometryMeshSection(0, clusters, clusters));
        var (one, other) = (new Entity(1000), new Entity(1001));
        Assert.True(instances.Reserve(one, Of(10_000)));
        Assert.False(instances.Reserve(other, Of(10_000)));
        Assert.True(instances.Reserve(one, Of(5_000)));
        Assert.True(instances.Reserve(other, Of(10_000)));
        var slots = instances.SlotsOf(one);
        Assert.True(instances.Reserve(one, Of(6_000)));
        Assert.Equal(slots, instances.SlotsOf(one));
        Assert.False(instances.Reserve(one, Of(10_000)));
        Assert.Null(instances.SlotsOf(one));
        instances.Free(other);
        Assert.True(instances.Reserve(one, Of(10_000)));
        Assert.Empty(instances.Refused);
    }

    /// <summary>Grass is thin and comes and goes with the camera, which light from all sides must not.</summary>
    [Fact]
    public async Task PlantsAroundTheCameraAreNotInTheDistanceFieldOfTheScene()
    {
        var (stage, ground) = await StageAsync("icicle.forwardPlus", Grass);
        await using var _ = stage;
        var box = stage.Box("box", Vector3.Zero, Vector3.One, BuiltInShadingModels.Pbr, Vector3.One);
        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        await stage.ShootAsync();
        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        uint[] FieldsOf(Func<InstanceOwner, bool> which) =>
            [.. Enumerable.Range(0, instances.Length).Where(slot => instances.OwnerOf(slot) is { } owner && which(owner)).Select(slot => instances.Words[slot * InstancePool.RecordWords + 24])];
        var plants = FieldsOf(owner => owner.IsPart && owner.Entity == ground);
        Assert.True(plants.Length > 1000, $"{plants.Length} plants");
        Assert.All(plants, static field => Assert.Equal(0u, field));
        Assert.NotEqual(0u, Assert.Single(FieldsOf(owner => owner == box)));
    }

    [Fact]
    public async Task TreesAreHiddenWithTheirGround()
    {
        var tree = new PlantKind { Name = "Tree", Shape = PlantShape.Tree, PerSquareMeter = 0.1f, Trunk = new(0.2f, 3f), Material = "icicle.material:#red" };
        var (stage, ground) = await StageAsync("icicle.forwardPlus", tree);
        await using var _ = stage;
        stage.LookFrom(new(0f, 30f, 0.01f), Vector3.Zero);
        var world = stage.App.World;
        await stage.ShootAsync();
        var red = Red(await stage.ShootAsync());
        Assert.True(red > 3000, $"{red} pixels of trees");
        world.Insert(ground, new Visibility { Mode = VisibilityMode.Hidden });
        await stage.ShootAsync();
        Assert.Equal(0, Red(await stage.ShootAsync()));
        world.Insert(ground, new Visibility());
        await stage.ShootAsync();
        // Where two leaves are at one depth the first one drawn wins, and the order is another one now.
        Assert.Equal(red, Red(await stage.ShootAsync()), 100f);

        // What the eye in the Hierarchy does, which leaves the World as it is.
        async Task<int> RedWithAsync(bool only, params Entity[] entities)
        {
            world.InsertObjectResource(VisibilityComponents.RenderHidden, new RenderHiddenState(entities.ToHashSet(), only, world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden)?.Version + 1 ?? 1));
            return Red(await stage.ShootAsync());
        }
        Assert.Equal(0, await RedWithAsync(only: false, ground));
        foreach (var (_, _, visibility) in Query<PlantTrunk, Visibility>.In(world)) Assert.Equal(VisibilityMode.Inherited, visibility.Mode);
        Assert.Equal(red, await RedWithAsync(only: true, ground), 100f);
        Assert.Equal(0, await RedWithAsync(only: true, stage.Sun));
        Assert.Equal(red, await RedWithAsync(only: false), 100f);
    }

    [Fact]
    public async Task GrassIsNotMadeAnewWhenTheGameGoesBack()
    {
        var (stage, _) = await StageAsync("icicle.forwardPlus", Grass);
        await using var __ = stage;
        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        for (var i = 0; i < 20; i++) stage.App.Step(1.0 / 60.0);
        var before = await stage.ShootAsync();
        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        InstanceOwner?[] Owners() => [.. Enumerable.Range(0, instances.Length).Select(instances.OwnerOf)];
        var owners = Owners();
        Assert.True(owners.Length > 1000);
        stage.App.GoBack(stage.App.Capture());
        Assert.Equal(before.Pixels, (await stage.ShootAsync()).Pixels);
        Assert.Equal(owners.Where(static owner => owner is { IsPart: true }), Owners().Where(static owner => owner is { IsPart: true }));
    }

    [Fact]
    public async Task GrassThatNobodyIsNearTakesNoRoom()
    {
        var (stage, _) = await StageAsync("icicle.forwardPlus", Grass);
        await using var __ = stage;
        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        int Blades() => Enumerable.Range(0, instances.Length).Count(slot => instances.OwnerOf(slot) is { IsPart: true });
        var blades = new List<int>();
        foreach (var x in new[] { 0f, 300f, 0f })
        {
            stage.LookFrom(new(x, 4f, 0.01f), new(x, 0f, 0f));
            for (var i = 0; i < 40; i++) stage.App.Step(1.0 / 60.0);
            blades.Add(Blades());
        }
        Assert.True(blades[0] > 10_000);
        Assert.Equal([blades[0], 0, blades[0]], blades);
    }

    [Fact]
    public async Task TheAirMovesWhereTheWindBlowsAndWhereSomebodyIsNear()
    {
        var (stage, _) = await StageAsync("icicle.forwardPlus", Grass);
        await using var __ = stage;
        var world = stage.App.World;
        // A quarter turn to the left, as an Entity turned so looks along -X.
        world.Spawn(new Wind { Heading = MathF.PI / 2f, Speed = 5f });
        for (var i = 0; i < 20; i++) world.Spawn(new Transform(new(i, 0f, 0f)), new PlantPusher { Radius = 0.5f });
        stage.LookFrom(new(30f, 2f, 0f), Vector3.Zero);
        stage.App.Step(1.0 / 60.0);
        stage.App.Step(1.0 / 60.0);
        var air = world.Resource<MovingAir>();
        Assert.True(Vector2.Distance(new(-5f, 0f), air.Wind) < 1e-4f, $"{air.Wind}");
        Assert.Equal(Enumerable.Range(4, 16).Reverse().Select(static x => (float)x), air.Pushers.Take(MovingAir.MostPushers).Select(static pusher => pusher.X));
    }

    /// <summary>The Instance Pool of the smallest device holds a million Instances, and the rest of the Scene needs some too.</summary>
    [Fact]
    public async Task MorePlantsThanThereIsRoomForEndNearerAndThatIsToldOnce()
    {
        var (stage, _) = await StageAsync("icicle.forwardPlus", Grass);
        await using var __ = stage;
        var assets = stage.App.Assets;
        var paint = new PlantField(128, [Grass with { PerSquareMeter = 100f, Range = 150f }]);
        for (var i = 0; i < 4; i++) paint = paint.Paint(0, Vector2.Zero, 100f, 1f);
        stage.App.World.Spawn(new Transform(), new Terrain { Heights = assets.Create("icicle.terrain:#large", new TerrainField(128)) }, new Plants { Paint = assets.Create("icicle.plants:#dense", paint) });
        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        for (var i = 0; i < 4; i++) stage.App.Step(1.0 / 60.0);

        var instances = stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        Assert.InRange(instances.Length, 300_000, 750_000);
        Assert.Equal(
            ["There are more plants around the cameras than the 750000 there is room for, so none is seen farther than 26 % of its range. Most are \"Grass\", 100 in a square meter up to 150 m away: take fewer or a shorter range."],
            stage.App.Log.Read().Records.Where(static record => record.Level == LogLevel.Warn).Select(static record => record.Message));
    }

    /// <summary>The plants of the engine bow to the wind and to who walks through them, and stay at their root.</summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task WindAndFeetMoveGrassAtItsTips(string path)
    {
        var (stage, _) = await StageAsync(path, Grass with { Material = "", PerSquareMeter = 4f });
        await using var __ = stage;
        stage.LookFrom(new(0f, 0.25f, 2f), new(0f, 0.25f, 0f));
        var still = await stage.ShootAsync();
        Assert.Equal(still.Pixels, (await stage.ShootAsync()).Pixels);

        var wind = stage.App.World.Spawn(new Wind { Speed = 8f });
        var blown = await stage.ShootAsync();
        Assert.NotEqual(blown.Pixels, (await stage.ShootAsync()).Pixels);
        // Of the nearest grass the tips are above the middle of the picture and the roots at its bottom.
        Assert.True(Changed(still, blown, 60, 128) > 1000, $"{Changed(still, blown, 60, 128)} pixels");

        stage.App.World.Despawn(wind);
        Assert.Equal(still.Pixels, (await stage.ShootAsync()).Pixels);
        stage.App.World.Spawn(new Transform(new(0f, 0f, 1f)), new PlantPusher { Radius = 1.2f });
        var pushed = await stage.ShootAsync();
        Assert.True(Changed(still, pushed, 0, 256) > 1000, $"{Changed(still, pushed, 0, 256)} pixels");
        Assert.Equal(pushed.Pixels, (await stage.ShootAsync()).Pixels);

        static int Changed(RgbaImage a, RgbaImage b, int top, int bottom) => Pixels(a, top, bottom).Zip(Pixels(b, top, bottom)).Count(static pair => (pair.First - pair.Second).Length() > 12f);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task OnlyAKindThatCastsAShadowDarkensTheGround(string path)
    {
        var light = new List<float>();
        foreach (var kind in new[] { Grass with { MaxHeight = -1f }, Grass, Grass with { CastsShadow = true } })
        {
            var (stage, _) = await StageAsync(path, kind);
            await using var __ = stage;
            stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
            light.Add(Bare(await stage.ShootAsync()));
        }
        Assert.Equal(light[0], light[1], 3f);
        Assert.True(light[2] < 0.93f * light[1], string.Join(", ", light));
    }

    [Fact]
    public async Task TheWorldDoesNotKnowWhatACameraSeesOfGrass()
    {
        var hashes = new List<string>();
        foreach (var grass in new[] { Grass, Grass with { MaxHeight = -1f } })
        {
            var tree = new PlantKind { Name = "Tree", Shape = PlantShape.Tree, PerSquareMeter = 0.02f, Trunk = new(0.2f, 3f) };
            var (stage, _) = await StageAsync("icicle.forwardPlus", grass, tree);
            await using var __ = stage;
            foreach (var far in new[] { 5f, 25f, 5f })
            {
                stage.LookFrom(new(far, 4f, 0f), Vector3.Zero);
                stage.App.Step(1.0 / 60.0);
            }
            Assert.InRange(Query<PlantTrunk>.In(stage.App.World).Count(), 60, 100);
            hashes.Add(WorldHasher.Compute(stage.App.World).Hash);
        }
        Assert.Equal(hashes[0], hashes[1]);
    }
}
