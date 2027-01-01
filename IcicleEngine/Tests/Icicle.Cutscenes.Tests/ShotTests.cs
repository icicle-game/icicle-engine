using System.Numerics;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render;

namespace Icicle.Cutscenes.Tests;

/// <summary>Cameras of the game that show shots, and then what they see themselves again.</summary>
public sealed class ShotTests
{
    /// <summary>The game until 1, a cut to <c>near</c>, a cut to <c>far</c> at 2, back to the game from 3 to 4.</summary>
    private const string Tour = """
        duration = 5.0

        [[shots]]
        at = 1.0
        view = "near"

        [[shots]]
        at = 2.0
        view = "far"

        [[shots]]
        at = 3.0
        blend = 1.0
        """;

    private static readonly Vector3 Home = new(1f, 2f, 3f);
    private static readonly Quaternion Left = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

    private static void Place(World world)
    {
        world.Spawn(Stage.Named("eye", new Camera(), new Projection { FovY = 1f }, new Transform(Home)));
        world.Spawn(Stage.Named("near", new Shot { FovY = 0.5f }, new Transform(new(10f, 0f, 0f), Left)));
        world.Spawn(Stage.Named("far", new Shot(), new Transform(new(100f, 0f, 0f))));
    }

    private static (Vector3 Place, Vector3 Forward) See(Stage stage, string camera = "eye")
    {
        var m = CameraShown.EyeOf(stage.World, stage.Find(camera));
        return (new(m[3], m[7], m[11]), -new Vector3(m[2], m[6], m[10]));
    }

    private static CameraShown Shown(Stage stage, string camera = "eye") => stage.World.TryGet(stage.Find(camera), out CameraShown shown) ? shown : default;

    private static void Near(Vector3 expected, Vector3 actual, float tolerance = 1e-4f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"Expected {expected}, not {actual}.");

    [Fact]
    public async Task TheCameraShowsEachShotAndIsThenTheGamesAgain()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.Play();
        stage.Steps(7);
        Assert.Equal((Home, 0u), (See(stage).Place, Shown(stage).Cut));

        stage.Steps(1);
        Near(new(10f, 0f, 0f), See(stage).Place);
        Near(-Vector3.UnitX, See(stage).Forward);
        Assert.Equal((0.5f, 1u), (Shown(stage).FovY, Shown(stage).Cut));
        stage.Steps(7);
        Assert.Equal(1u, Shown(stage).Cut);

        stage.Steps(1);
        Near(new(100f, 0f, 0f), See(stage).Place);
        Assert.Equal((1f, 2u), (Shown(stage).FovY, Shown(stage).Cut));

        // Half of a blend that starts and ends gently is half of the way, and a quarter is less than that.
        stage.Steps(10);
        Near(Vector3.Lerp(new(100f, 0f, 0f), Home, 0.15625f), See(stage).Place, 1e-3f);
        stage.Steps(2);
        Near((new Vector3(100f, 0f, 0f) + Home) / 2f, See(stage).Place, 1e-3f);
        stage.Steps(4);
        Assert.Equal((Home, 0f, 2u), (See(stage).Place, Shown(stage).FovY, Shown(stage).Cut));
        stage.Steps(10);
        Assert.Equal((Home, 2u, CutsceneState.Stopped), (See(stage).Place, Shown(stage).Cut, stage.Now.State));
        Assert.Equal((new Transform(Home), Home), (stage.World.Get<Transform>(stage.Find("eye")), stage.World.Get<GlobalTransform>(stage.Find("eye")).Translation));
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("stop")]
    [InlineData("despawn")]
    public async Task ACameraThatStandsStillComesBackAtOnceHoweverItEnds(string how)
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.Play();
        stage.Steps(9);
        Assert.NotEqual(Home, See(stage).Place);
        if (how == "skip") stage.World.Send(new SkipCutscene());
        if (how == "stop") stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Stopped });
        if (how == "despawn") stage.World.Despawn(stage.Alarm);
        stage.Steps(1);
        Assert.Equal((Home, 0f, 2u), (See(stage).Place, Shown(stage).FovY, Shown(stage).Cut));
        stage.Steps(3);
        Assert.Equal((Home, 2u), (See(stage).Place, Shown(stage).Cut));
    }

    [Fact]
    public async Task AGameThatWentBackGetsItsCameraBackAsWell()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.Play();
        stage.Steps(9);
        stage.World.Send(new SkipCutscene());
        using var filmed = stage.App.Capture();
        stage.Steps(3);

        stage.App.GoBack(filmed);
        Near(new(10f, 0f, 0f), See(stage).Place);
        stage.Steps(1);
        Assert.Equal((Home, 0f, 2u), (See(stage).Place, Shown(stage).FovY, Shown(stage).Cut));
    }

    [Fact]
    public async Task EveryStepOfATourComesOutTheSameWhenItIsPlayedAgain()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.Play();
        var test = new SyncTest(stage.App, 4);
        for (var step = 0; step < 45; step++)
        {
            test.BeforeStep();
            stage.Steps(1);
            var differences = test.AfterStep() ?? [];
            Assert.True(test.DiffersAt is null, $"Step {test.DiffersAt}: {string.Join(", ", differences.Select(static one => one.Path))}");
        }
        Assert.Equal(2u, Shown(stage).Cut);
    }

    [Fact]
    public async Task AShotIsTheSameWhetherPlayedToOrJumpedTo()
    {
        const string moving = """
            duration = 4.0
            [[shots]]
            at = 0.0
            view = "near"
            [[shots]]
            at = 1.0
            view = "far"
            blend = 2.0
            ease = "linear"
            [[keys]]
            who = "near"
            path = "translation"
            times = [0.0, 4.0]
            values = [0.0, 0.0, 0.0, 8.0, 0.0, 0.0]
            """;
        static void Shaking(World world)
        {
            Place(world);
            foreach (var name in new[] { "near", "far" })
            {
                var shot = world.FindBySceneId(name)!.Value;
                world.Set(shot, world.Get<Shot>(shot) with { Shake = 0.1f, ShakeSpeed = 3f });
            }
        }
        await using var played = await Stage.StartAsync(moving, Shaking);
        played.Play();
        played.Steps(12);
        // A quarter of the even way from near, which its keys have moved to 3, to far.
        Near(new(3f + 97f / 4f, 0f, 0f), See(played).Place, 1e-3f);

        await using var jumped = await Stage.StartAsync(moving, Shaking);
        jumped.Play();
        jumped.Steps(1);
        jumped.World.Set(jumped.Alarm, jumped.Now with { Time = 1.375f });
        jumped.Steps(1);
        Assert.Equal(Shown(played), Shown(jumped));
    }

    [Fact]
    public async Task AShotTurnsToWhomItLooksAtAndMovesWithItsParent()
    {
        const string text = """
            duration = 4.0
            [[shots]]
            at = 0.0
            view = "follow"
            """;
        await using var stage = await Stage.StartAsync(text, static world =>
        {
            Place(world);
            var guard = world.Spawn(Stage.Named("guard", new Transform(new(0f, 0f, 5f))));
            var cart = world.Spawn(Stage.Named("cart", new Transform(new(0f, 1f, 0f))));
            world.Spawn(Stage.Named("follow", new Shot { LookAt = guard, LookOffset = new(0f, 1f, 0f) }, new Transform(), new ChildOf(cart)));
        });
        stage.Play();
        stage.Steps(1);
        Near(Vector3.UnitZ, See(stage).Forward);

        stage.World.Set(stage.Find("guard"), new Transform(new(3f, 4f, 0f)));
        stage.World.Set(stage.Find("cart"), new Transform(new(0f, 1f, 0f)));
        stage.Steps(1);
        Near(new(0.6f, 0.8f, 0f), See(stage).Forward);
        stage.World.Set(stage.Find("cart"), new Transform(new(6f, 1f, 0f)));
        stage.Steps(1);
        Near(new(6f, 1f, 0f), See(stage).Place);
        Near(new(-0.6f, 0.8f, 0f), See(stage).Forward);

        // Whoever is filmed may go: the picture stays where it is.
        stage.World.Despawn(stage.Find("guard"));
        stage.Steps(1);
        Near(new(6f, 1f, 0f), See(stage).Place);
        stage.World.Despawn(stage.Find("cart"));
        stage.Steps(1);
        Assert.Equal(Home, See(stage).Place);
    }

    [Fact]
    public async Task AShakeStaysWithinItsAngleAndMovesEveryWhichWay()
    {
        await using var stage = await Stage.StartAsync("duration = 40.0\n[[shots]]\nat = 0.0\nview = \"far\"", static world =>
        {
            Place(world);
            world.Set(world.FindBySceneId("far")!.Value, new Shot { Shake = 0.05f, ShakeSpeed = 2f });
        });
        stage.Play();
        var (least, most) = (Vector3.One, -Vector3.One);
        for (var i = 0; i < 300; i++)
        {
            stage.Steps(1);
            var forward = See(stage).Forward;
            (least, most) = (Vector3.Min(least, forward), Vector3.Max(most, forward));
            Near(new(100f, 0f, 0f), See(stage).Place);
        }
        foreach (var side in new[] { -least.X, most.X, -least.Y, most.Y }) Assert.InRange(side, 0.03f, 0.0501f);
    }

    [Fact]
    public async Task ItTakesTheMainCameraUnlessItNamesOne()
    {
        const string text = "duration = 4.0\n[[shots]]\nat = 0.0\nview = \"far\"";
        await using var stage = await Stage.StartAsync(text, static world =>
        {
            world.Spawn(Stage.Named("hud", new Camera { Path = "icicle.ui", Order = -5 }, new Transform()));
            world.Spawn(Stage.Named("flat", new Camera { Path = "icicle.2d", Order = -4 }, new Transform()));
            world.Spawn(Stage.Named("mirror", new Camera { Target = CameraTarget.Image, Order = -3 }, new Transform()));
            world.Spawn(Stage.Named("second", new Camera { Order = 2 }, new Transform()));
            Place(world);
        }, more: [new PluginDefinition("icicle.testPaths", register: [new RenderPathEntry(new("icicle.ui", [], Kind: RenderPathKind.Interface)), new RenderPathEntry(new("icicle.2d", [], Kind: RenderPathKind.Scene2D))])]);
        stage.Play();
        stage.Steps(1);
        string Moved() => string.Join(" ", new[] { "hud", "flat", "mirror", "second", "eye" }.Where(id => See(stage, id).Place.X == 100f));
        Assert.Equal("eye", Moved());
        stage.World.Set(stage.Alarm, stage.Now with { Camera = stage.Find("second") });
        stage.Steps(1);
        Assert.Equal("second", Moved());
    }

    /// <summary>Whoever has no Camera of their own, for one who is out of the game, looks through the one for all.</summary>
    /// <param name="isMap">Whether that fills only a part of the window, beside what each player sees.</param>
    [Theory]
    [InlineData(false, "one all")]
    [InlineData(true, "one")]
    public async Task APlayerWithoutACameraSeesTheShotInTheOneForAll(bool isMap, string shows)
    {
        await using var stage = await Stage.StartAsync("duration = 4.0\n[[shots]]\nat = 0.0\nview = \"far\"", world =>
        {
            Place(world);
            world.Despawn(world.FindBySceneId("eye")!.Value);
            world.Spawn(Stage.Named("one", new Camera { Player = 1 }, new Transform(Home)));
            world.Spawn(Stage.Named("all", new Camera { Order = 1, Viewport = isMap ? new(0.8f, 0f, 0.2f, 0.2f) : new(0f, 0f, 1f, 1f) }, new Transform(-Home)));
        });
        stage.Play();
        stage.Steps(1);
        Assert.Equal(shows, string.Join(" ", new[] { "one", "all" }.Where(id => See(stage, id).Place.X == 100f)));
    }

    /// <summary>Two machines of one game, with a Camera for each player and a part of the World that comes in where a shot looks from.</summary>
    /// <param name="hasSource">Whether the game says around what the World is to be there.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryPlayerSeesTheShotAndTheirWorldsStayTheSame(bool hasSource)
    {
        async Task<Stage> StartAsync(uint player)
        {
            var land = "id = \"land000001\"\nformat = \"icicle.scene@1\"\n\n[components]\n\"icicle.Transform\" = 1\n\n[[entities]]\nid = \"tree\"\n\n[entities.components.\"icicle.Transform\"]\n";
            var stage = await Stage.StartAsync(
                Tour,
                world =>
                {
                    Place(world);
                    world.Despawn(world.FindBySceneId("eye")!.Value);
                    world.Spawn(Stage.Named("one", new Camera { Player = 1 }, new Projection { FovY = 1f }, new Transform(Home)));
                    world.Spawn(Stage.Named("two", new Camera { Player = 2 }, new Projection { FovY = 1f }, new Transform(-Home)));
                    if (hasSource) world.Spawn(new Transform(), WorldStreamingComponents.StreamingSource.Init());
                    foreach (var (name, at) in new[] { ("home", 0f), ("island", 100f) })
                    {
                        world.Spawn(Stage.Named(
                            name, new Transform(new(at, 0f, 0f)), new Volume { HalfExtents = Vector3.One },
                            WorldStreamingComponents.SubScene.Init(("scene", "icicle.scene:Land.scene"), ("loadRadius", 10f), ("unloadRadius", 20f))));
                    }
                },
                new Dictionary<string, string> { ["Land.scene"] = land },
                [WorldStreamingPlugin.Instance]);
            stage.World.Resource<LocalPlayer>().Number = player;
            stage.Play();
            return stage;
        }
        await using var one = await StartAsync(1);
        await using var two = await StartAsync(2);
        static string Loaded(Stage stage) => string.Join(" ", new[] { "home", "island" }.Where(id => stage.World.Children(stage.Find(id)).Count > 0));
        var loaded = new List<string>();
        for (var step = 1; step <= 40; step++)
        {
            foreach (var stage in new[] { one, two })
            {
                stage.Steps(1);
                await stage.App.Assets.SettledAsync();
            }
            Assert.Equal((step, WorldHasher.Compute(one.World).Hash), (step, WorldHasher.Compute(two.World).Hash));
            // The hash leaves out what came in with a Scene.
            Assert.Equal((step, Loaded(one)), (step, Loaded(two)));
            // Nor does what is worked out from the World differ, which a System of the game may go by.
            foreach (var camera in new[] { "one", "two" })
            {
                Assert.Equal((Shown(one, camera), one.World.Get<GlobalTransform>(one.Find(camera))), (Shown(two, camera), two.World.Get<GlobalTransform>(two.Find(camera))));
                if (step is >= 16 and < 24) Assert.Equal(new(100f, 0f, 0f), See(one, camera).Place);
            }
            loaded.Add(Loaded(one));
        }
        // From the cut at the 16th Step on the island is loaded, until the picture has gone back to the game. What is around the
        // players stays, for they are there again at once.
        Assert.All(loaded.Skip(2), static at => Assert.StartsWith("home", at, StringComparison.Ordinal));
        Assert.Equal(("home", "home island", "home"), (loaded[14], loaded[20], loaded[^1]));
    }

    /// <summary>Who hears with a Camera hears from where its picture is seen; ears elsewhere stay there.</summary>
    [Theory]
    [InlineData("", 100f)]
    [InlineData("eye", 100f)]
    [InlineData("near", 10f)]
    public async Task TheEarsAreWhereThePictureIsSeenFrom(string listener, float meanwhile)
    {
        await using var stage = await Stage.StartAsync(Tour, world =>
        {
            Place(world);
            if (listener.Length > 0) world.Insert(world.FindBySceneId(listener)!.Value, new AudioListener());
        }, more: [InspectionPlugin.Instance]);
        var client = new ProtocolClient(stage.App.Inspection.CreateHandler(new InspectionServeOptions()));
        async Task<float> Ears() => (await client.CallAsync("audio.status"))!["listener"]!["position"]![0]!.GetValue<float>();
        stage.Play();
        stage.Steps(17);
        Assert.Equal(meanwhile, await Ears());
        stage.World.Send(new SkipCutscene());
        stage.Steps(1);
        Assert.Equal(listener == "near" ? meanwhile : Home.X, await Ears());
    }

    [Fact]
    public async Task ACameraShowsOneCutsceneAtATime()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        var second = stage.World.Spawn(new Cutscene { Asset = stage.Asset });
        stage.Play();
        stage.Steps(4);
        stage.World.Send(new PlayCutscene { Cutscene = second });
        stage.Steps(5);
        Near(new(10f, 0f, 0f), See(stage).Place);
        stage.Steps(4);
        Assert.Equal(1u, Shown(stage).Cut);
    }

    [Fact]
    public async Task FadeAndBarsAreOverThePictureOnlyMeanwhile()
    {
        const string text = """
            duration = 4.0
            bars = 2.0
            [fade]
            color = [1.0, 0.5, 0.0]
            times = [0.5, 1.5]
            values = [1.0, 0.0]
            """;
        await using var stage = await Stage.StartAsync(text, Place);
        stage.Steps(1);
        // What covers it takes a moment to prepare, and the first picture is to be covered already.
        Assert.True(stage.World.Has<CameraShown>(stage.Find("eye")));
        stage.Play();
        stage.Steps(2);
        Assert.Equal((new Vector4(1f, 0.5f, 0f, 1f), 2f, 0.5f), (Shown(stage).Cover, Shown(stage).Bars, Shown(stage).BarsIn));
        stage.Steps(4);
        Assert.Equal((0.75f, 1f), (Shown(stage).Cover.W, Shown(stage).BarsIn));
        stage.Steps(24);
        Assert.Equal((0f, 0.5f, Home), (Shown(stage).Cover.W, Shown(stage).BarsIn, See(stage).Place));
        stage.Steps(2);
        Assert.Equal(new CameraShown(), Shown(stage));
    }

    [Fact]
    public async Task AShotThatBlendsFromTheGameIsNoCut()
    {
        await using var stage = await Stage.StartAsync("duration = 4.0\n[[shots]]\nat = 0.0\nview = \"far\"\nblend = 1.0", Place);
        stage.Play();
        stage.Steps(4);
        Near((new Vector3(100f, 0f, 0f) + Home) / 2f, See(stage).Place, 1e-3f);
        Assert.Equal(0u, Shown(stage).Cut);
    }

    [Fact]
    public async Task APausedGameKeepsTheShot()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.Play();
        stage.Steps(9);
        var seen = Shown(stage);
        stage.App.Clock.Paused = true;
        stage.Steps(3);
        Assert.Equal((1u, seen), (seen.Cut, Shown(stage)));
    }

    [Fact]
    public async Task ACameraThatIsNoneIsToldOf()
    {
        await using var stage = await Stage.StartAsync(Tour, Place);
        stage.World.Set(stage.Alarm, stage.Now with { Camera = stage.Find("near") });
        stage.Play();
        var told = Assert.ThrowsAny<Exception>(() => stage.Steps(1));
        Assert.Contains("The Cutscene of \"alarm\" cannot be played: \"near\", which is to be its Camera, has no icicle.Camera.", told.Message, StringComparison.Ordinal);
        Assert.Equal(CutsceneState.Stopped, stage.Now.State);
        stage.Steps(2);
    }

    [Fact]
    public async Task AViewWithoutAShotIsToldOf()
    {
        await using var stage = await Stage.StartAsync(Tour, static world =>
        {
            Place(world);
            world.Remove<Shot>(world.FindBySceneId("far")!.Value);
        });
        stage.Play();
        Assert.Contains("shot 2 is seen from \"far\", which has no icicle.Shot", Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
    }

    [Fact]
    public async Task TheWorldDoesNotKnowWhetherItIsFilmed()
    {
        static async Task<(List<string> Hashes, Vector3 Seen)> RunAsync(string text)
        {
            await using var stage = await Stage.StartAsync(
                text,
                world =>
                {
                    Place(world);
                    var ball = world.Spawn(Stage.Named(
                        "ball", new Transform(new(0f, 4f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic },
                        PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f))));
                    world.Spawn(new Transform(), new RigidBody { Kind = RigidBodyKind.Static }, PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", new[] { 9f, 0.5f, 9f })));
                    world.Insert(world.FindBySceneId("eye")!.Value, new FollowCamera { Target = ball });
                    world.Spawn(Stage.Named("child", new Camera { Order = 3 }, new Transform(new(0f, 1f, 0f)), new ChildOf(ball)));
                },
                more: [VolumePlugin.Instance, JoltPhysicsPlugin.Instance]);
            stage.Play();
            var (hashes, seen) = (new List<string>(), Vector3.Zero);
            for (var i = 0; i < 60; i++)
            {
                stage.Steps(1);
                if (i == 12) seen = See(stage).Place;
                hashes.Add($"{WorldHasher.Compute(stage.World).Hash} {stage.World.Get<GlobalTransform>(stage.Find("eye"))}");
            }
            return (hashes, seen);
        }
        var filmed = await RunAsync(Tour);
        var plain = await RunAsync("duration = 5.0");
        Assert.NotEqual(filmed.Seen, plain.Seen);
        Assert.Equal(plain.Hashes, filmed.Hashes);
    }
}
