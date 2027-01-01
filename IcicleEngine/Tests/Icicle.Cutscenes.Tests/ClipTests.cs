using System.Numerics;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;

namespace Icicle.Cutscenes.Tests;

/// <summary>Animation Clips that figures play in a Cutscene, over what they do otherwise, and the marks they stand at.</summary>
public sealed class ClipTests
{
    /// <summary>What the figure does by itself: its Bone goes along X, a unit in a second.</summary>
    private static readonly string Idle = Clip(20f, Track([0f, 20f], [0f, 0f, 0f, 20f, 0f, 0f]));

    /// <summary>What the figure is to do: its Bone is at (10, 0, 0), and 1 unit bigger.</summary>
    private static readonly string Look = Clip(2f, Track([0f], [10f, 0f, 0f]), new AnimationChannelData(Bone, "scale", [0f], [2f, 2f, 2f]));
    private static readonly string Point = Clip(4f, Track([0f], [20f, 0f, 0f]));

    /// <summary>Goes 4 m ahead in 2 seconds, and says so with every step.</summary>
    private static readonly string Walk = AnimationCodec.ToToml(new AnimationClipData(
        [Track([0f], [0f, 1f, 0f])], 2f, Events: [new AnimationEventData(0f, "left"), new AnimationEventData(1f, "right")],
        Root: new AnimationRootTrack(Bone, [0f, 2f], [0f, 0f, 0f, 0f, 0f, -4f], [0f, 0f])));

    /// <summary>Goes ahead and a little to the right in 2 seconds, and turns to the left.</summary>
    private static readonly AnimationRootTrack Way = new(Bone, [0f, 2f], [0f, 0f, 0f, 0.5f, 0f, -4f], [0f, 0.6f]);
    private static readonly string Curve = AnimationCodec.ToToml(new AnimationClipData([Track([0f], [0f, 1f, 0f])], 2f, Root: Way));

    private static uint Bone => AnimationCodec.TargetId("Rig/Bone");
    private static AnimationChannelData Track(float[] times, float[] values) => new(Bone, "translation", times, values);
    private static string Clip(float duration, params AnimationChannelData[] tracks) => AnimationCodec.ToToml(new AnimationClipData(tracks, duration));

    private static readonly Dictionary<string, string> Files = new() { ["Idle.anim"] = Idle, ["Look.anim"] = Look, ["Point.anim"] = Point, ["Walk.anim"] = Walk, ["Curve.anim"] = Curve };

    private static string Block(string text) => $"[[clips]]\nwho = \"guard\"\n{text.ReplaceLineEndings("\n").Replace("clip = \"", "clip = \"icicle.animationClip:")}\n";

    private static void Guard(World world)
    {
        var player = new AnimationPlayer();
        (player.Clip[0], player.Weight[0]) = (AssetStore.Of(world)!.Load("icicle.animationClip:Idle.anim"), 1f);
        var guard = world.Spawn(Stage.Named("guard", new Transform(new(1f, 0f, 0f))));
        var body = world.Spawn(Stage.Named("body", player, new Transform(), new ChildOf(guard)));
        world.Spawn(Stage.Named("bone", new AnimationTarget { Id = Bone }, new Transform(), new ChildOf(body)));
    }

    private static Task<Stage> StartAsync(string cutscene, Action<World>? more = null, IReadOnlyList<PluginRef>? plugins = null) => Stage.StartAsync(
        cutscene,
        world =>
        {
            Guard(world);
            more?.Invoke(world);
        },
        Files, plugins);

    private static Transform At(Stage stage, string id) => stage.World.Get<Transform>(stage.Find(id));

    private static void Near(float expected, float actual) => Assert.InRange(actual, expected - 1e-3f, expected + 1e-3f);
    private static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) <= 1e-3f, $"Expected {expected}, not {actual}.");

    [Fact]
    public async Task AClipFadesInOverTheFigureAndOutIntoWhateverItIsDoingByThen()
    {
        const string look = "duration = 6.0\n";
        await using var plain = await StartAsync(look);
        await using var stage = await StartAsync(look + Block("at = 1.0\nclip = \"Look.anim\"\nfadeIn = 0.5\nfadeOut = 1.0"));
        plain.Play();
        stage.Play();
        for (var step = 1; step <= 40; step++)
        {
            plain.Steps(1);
            stage.Steps(1);
            var time = stage.Now.State == CutsceneState.Stopped ? 6f : stage.Now.Time;
            var weight = Math.Clamp(MathF.Min((time - 1f) / 0.5f, 3f - time), 0f, 1f);
            var (own, seen) = (At(plain, "bone"), At(stage, "bone"));
            Near(own.Translation.X + (10f - own.Translation.X) * weight, seen.Translation.X);
            Near(1f + weight, seen.Scale.X);
            Assert.Equal(weight > 0f, stage.World.Has<AnimationOverride>(stage.Find("body")));
        }
        Assert.Equal(At(plain, "bone"), At(stage, "bone"));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("0.0")]
    public async Task OneClipGoesOverIntoTheNextWithoutTheFigureInBetween(string fadeOut)
    {
        await using var stage = await StartAsync(
            "duration = 6.0\n" + Block($"at = 0.0\nclip = \"Look.anim\"\nfadeIn = 0.0\nfadeOut = {fadeOut}") + Block("at = 1.0\nclip = \"Point.anim\"\nfadeIn = 1.0"));
        stage.Play();
        stage.Steps(8);
        Near(10f, At(stage, "bone").Translation.X);
        for (var step = 1; step <= 8; step++)
        {
            stage.Steps(1);
            Near(10f + 10f * step / 8f, At(stage, "bone").Translation.X);
        }
        stage.Steps(8);
        Near(20f, At(stage, "bone").Translation.X);
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("stop")]
    [InlineData("despawn")]
    public async Task TheFigureIsItselfAgainHoweverItEnds(string how)
    {
        await using var plain = await StartAsync("duration = 6.0");
        await using var stage = await StartAsync("duration = 6.0\n" + Block("at = 0.0\nclip = \"Look.anim\"\nfadeIn = 0.0"));
        stage.Play();
        stage.Steps(4);
        Near(10f, At(stage, "bone").Translation.X);
        if (how == "skip") stage.World.Send(new SkipCutscene());
        if (how == "stop") stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Stopped });
        if (how == "despawn") stage.World.Despawn(stage.Alarm);
        stage.Steps(1);
        plain.Steps(5);
        Assert.Equal(At(plain, "bone"), At(stage, "bone"));
        Assert.False(stage.World.Has<AnimationOverride>(stage.Find("body")));
    }

    [Fact]
    public async Task AFigureStandsAtItsMarkAndWalksOnFromThere_AndStaysWhereItGot()
    {
        await using var stage = await StartAsync(
            "duration = 8.0\n" + Block("at = 1.0\nclip = \"Walk.anim\"\nlength = 5.0\nloop = true\nmark = \"door\""),
            static world =>
            {
                var left = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
                world.Spawn(Stage.Named("door", new Transform(new(0f, 0f, 9f), left) with { Scale = new(3f) }));
                var cart = world.Spawn(Stage.Named("cart", new Transform(new(0f, 5f, 0f), left)));
                world.Set(world.FindBySceneId("guard")!.Value, new ChildOf(cart));
            });
        stage.Play();
        Vector3 World() => stage.World.Get<GlobalTransform>(stage.Find("guard")).Translation;
        stage.Steps(7);
        var before = World();
        Assert.NotEqual(0f, before.Y);
        stage.Steps(1);
        Near(new(0f, 0f, 9f), World());

        Assert.Equal(Vector3.One, At(stage, "guard").Scale);

        // Three quarters of the clip, then two and a half times all of it.
        stage.Steps(12);
        Near(new(-3f, 0f, 9f), World());
        stage.Steps(28);
        Near(new(-10f, 0f, 9f), World());
        var guard = stage.Find("guard");
        stage.World.Set(guard, new Transform(new(7f, 7f, 7f)));
        stage.Steps(1);
        Assert.Equal(new Vector3(7f, 7f, 7f), At(stage, "guard").Translation);

        // Skipping leaves it at the last place too.
        stage.Play();
        stage.Steps(2);
        stage.World.Send(new SkipCutscene());
        stage.Steps(1);
        Near(new(-10f, 0f, 9f), World());
    }

    [Theory]
    [InlineData("guard", 2f, 2f, 2f)]
    [InlineData("body", 2f, 2f, 2f)]
    [InlineData("cart", 2f, 2f, 2f)]
    [InlineData("body", 1f, 1f, 1f, 3f)]
    [InlineData("body", -1f, 1f, 1f)]
    [InlineData("guard", 2f, 2f, -2f)]
    [InlineData("cart", -1f, 1f, 1f)]
    [InlineData("cart", 2f, 2f, -2f, 0.4f)]
    public async Task AFigureGoesFromItsMarkAsItsFeetDoHoweverItStandsInWhatIsAboveIt(string which, float x, float y, float z, float turned = 0f)
    {
        await using var stage = await StartAsync(
            "duration = 8.0\n" + Block("at = 1.0\nclip = \"Curve.anim\"\nmark = \"door\""),
            world =>
            {
                world.Spawn(Stage.Named("door", new Transform(new(0f, 0f, 9f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f)) with { Scale = new(3f) }));
                world.Set(world.FindBySceneId("guard")!.Value, new ChildOf(world.Spawn(Stage.Named("cart", new Transform(new(0f, 5f, 0f))))));
                var one = world.FindBySceneId(which)!.Value;
                world.Set(one, world.Get<Transform>(one) with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, turned), Scale = new(x, y, z) });
            });
        Vector3 Seen(Vector3 inFigure)
        {
            var m = TransformMath.CurrentGlobalMatrix(stage.World, stage.Find("body"));
            return new(
                m[0] * inFigure.X + m[1] * inFigure.Y + m[2] * inFigure.Z + m[3],
                m[4] * inFigure.X + m[5] * inFigure.Y + m[6] * inFigure.Z + m[7],
                m[8] * inFigure.X + m[9] * inFigure.Y + m[10] * inFigure.Z + m[11]);
        }
        stage.Play();
        stage.Steps(8);
        Near(new(0f, 0f, 9f), Seen(default));
        // Where a point of the figure would be if the clip still moved its bones.
        var point = new Vector3(0.3f, 1f, -1f);
        var expected = Seen(Vector3.Transform(point, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.6f)) + new Vector3(0.5f, 0f, -4f));
        stage.Steps(16);
        Near(expected, Seen(point));
    }

    /// <summary>The numbers were written down when the scale of a figure did not count for the way it goes, so they are those of one that has none.</summary>
    [Fact]
    public async Task AFigureWithoutScaleGoesFromItsMarkToTheLastBit()
    {
        var curve = AnimationCodec.ToToml(new AnimationClipData([Track([0f], [0f, 1f, 0f])], 0.7f,
            Root: new AnimationRootTrack(Bone, [0f, 0.3f, 0.7f], [0f, 0f, 0f, 0.1f, 0f, 0.4f, 0.3f, 0f, 1.3f], [0f, 0.2f, 0.61f])));
        await using var stage = await Stage.StartAsync(
            "duration = 8.0\n" + Block("at = 0.5\nclip = \"Round.anim\"\nlength = 5.0\nloop = true\nmark = \"door\""),
            static world =>
            {
                Guard(world);
                world.Spawn(Stage.Named("door", new Transform(new(0.3f, 0.2f, 9.1f), Quaternion.CreateFromYawPitchRoll(0.7f, 0.1f, 0.2f)) with { Scale = new(3f) }));
                var cart = world.Spawn(Stage.Named("cart", new Transform(new(0.7f, 5.3f, 0.1f), Quaternion.CreateFromYawPitchRoll(1.1f, 0.3f, 0.1f))));
                world.Set(world.FindBySceneId("guard")!.Value, new ChildOf(cart));
            }, new Dictionary<string, string>(Files) { ["Round.anim"] = curve });
        stage.Play();
        foreach (var (steps, expected) in ((int, string)[])[
            (4, "c1089ae3 c03bbd76 40a221c7 be00dca7 be362bc5 3db48c64 3f78d39d"),
            (16, "c0e64bb6 bff5e7eb 40fe462b be185770 3f1f983f bd1d5248 3f4442cc"),
            (16, "c08f3fa4 c004ce02 40c55724 bd8a1d6d 3f7ce2a3 be0d5f19 3cc4dd73"),
            (16, "c09e5cad c027fc3c 408f8c81 3b0884ac bf675567 3e1d527c 3eccae5c")])
        {
            stage.Steps(steps);
            var (at, turn) = (At(stage, "guard").Translation, At(stage, "guard").Rotation);
            Assert.Equal(expected, string.Join(' ', ((float[])[at.X, at.Y, at.Z, turn.X, turn.Y, turn.Z, turn.W]).Select(static number => BitConverter.SingleToUInt32Bits(number).ToString("x8"))));
        }
    }

    [Fact]
    public async Task ACharacterStaysAtItsMarkWhilePhysicsGoesOn()
    {
        await using var stage = await StartAsync(
            "duration = 3.0\n" + Block("at = 1.0\nclip = \"Look.anim\"\nmark = \"door\""),
            static world =>
            {
                world.Spawn(Stage.Named("door", new Transform(new(0f, 6f, 0f))));
                world.Spawn(new Transform(new(0f, -0.5f, 0f)), new RigidBody { Kind = RigidBodyKind.Static }, PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", new[] { 9f, 0.5f, 9f })));
                var guard = world.FindBySceneId("guard")!.Value;
                world.Set(guard, new CharacterController());
                world.Set(guard, new Transform(new(1f, 1f, 0f)));
            },
            [JoltPhysicsPlugin.Instance]);
        stage.Play();
        for (var i = 0; i < 260; i++)
        {
            stage.App.Step(1.0 / 144.0);
            if (stage.Now.Time is > 1.02f and < 2.99f) Near(new(0f, 6f, 0f), stage.World.Get<GlobalTransform>(stage.Find("guard")).Translation);
        }
        for (var i = 0; i < 400; i++) stage.App.Step(1.0 / 144.0);
        Assert.Equal(CutsceneState.Stopped, stage.Now.State);
        Assert.InRange(At(stage, "guard").Translation.Y, 0f, 2f);
    }

    [Fact]
    public async Task ABodyFallsFromItsMarkAsFromRest()
    {
        await using var stage = await StartAsync(
            "duration = 4.0\n" + Block("at = 0.0\nclip = \"Point.anim\"\nlength = 3.0\nmark = \"door\""),
            static world =>
            {
                world.Spawn(Stage.Named("door", new Transform(new(0f, 60f, 0f))));
                var guard = world.FindBySceneId("guard")!.Value;
                world.Set(guard, new RigidBody { Kind = RigidBodyKind.Dynamic });
                world.Set(guard, new Collider());
            },
            [JoltPhysicsPlugin.Instance]);
        void Run(int steps)
        {
            for (var i = 0; i < steps; i++) stage.App.Step(1.0 / 60.0);
        }
        stage.Play();
        Run(178);
        Near(new(0f, 60f, 0f), stage.World.Get<GlobalTransform>(stage.Find("guard")).Translation);
        // Three seconds of the cutscene, and then one at 9.81 m/s².
        Run(62);
        Assert.InRange(stage.World.Get<Velocity>(stage.Find("guard")).Linear.Y, -10.2f, -9.4f);
    }

    [Fact]
    public async Task TheEventsOfAClipComeOnceEachButNotWhenSkipped()
    {
        var heard = "";
        await using var stage = await StartAsync(
            "duration = 9.0\n" + Block("at = 0.5\nclip = \"Walk.anim\"\nfrom = 0.5\nlength = 4.0\nloop = true"),
            plugins:
            [
                new PluginDefinition("steps", register:
                [
                    SystemDefinition.Define("steps.heard", on: CoreSchedules.Update, after: [CutscenePlugin.StepSystemId], run: (MessageReader<AnimationEvent> events) =>
                    {
                        foreach (var e in events) heard += $"{e.Name} {e.Time} {e.Layer}, ";
                    }),
                ]),
            ]);
        stage.Play();
        stage.Steps(20);
        Assert.Equal("right 1 4, left 0 4, ", heard);
        stage.World.Set(stage.Alarm, stage.Now with { Time = 0.75f });
        stage.Steps(12);
        Assert.Equal("right 1 4, left 0 4, ", heard);
        stage.Steps(24);
        Assert.Equal("right 1 4, left 0 4, right 1 4, left 0 4, ", heard);

        // Over the first two, to just before the third.
        heard = "";
        stage.Play();
        stage.Steps(2);
        stage.World.Set(stage.Alarm, stage.Now with { Time = 2.5f });
        stage.Steps(6);
        Assert.Equal("right 1 4, ", heard);
        stage.World.Send(new SkipCutscene());
        stage.Steps(4);
        Assert.Equal("right 1 4, ", heard);
    }

    [Theory]
    [InlineData("clip = \"Look.anim\"", "none", "has no Animation Player, nor has anything below it")]
    [InlineData("clip = \"Look.anim\"", "two", "has 2 Animation Players at or below it")]
    [InlineData("clip = \"Look.anim\"\nfrom = 2.5", "", "clip 1 begins after the end of its Animation Clip")]
    [InlineData("clip = \"Look.anim\"\nmark = \"bone\"", "", "its mark is a part of it")]
    [InlineData("clip = \"Look.anim\"\nmark = \"nowhere\"", "", "its mark has no Transform")]
    [InlineData("clip = \"Look.anim\"\n[[clips]]\nat = 0.5\nwho = \"guard\"\nclip = \"Look.anim\"\n[[clips]]\nat = 1.5\nwho = \"guard\"\nclip = \"Look.anim\"", "", "clip 3: \"guard\" plays 2 others already")]
    public async Task AClipThatCannotBePlayedIsToldOf(string block, string players, string says)
    {
        await using var stage = await StartAsync("duration = 6.0\n" + Block("at = 0.0\n" + block), world =>
        {
            var body = world.FindBySceneId("body")!.Value;
            world.Spawn(Stage.Named("nowhere"));
            if (players == "none") world.Remove<AnimationPlayer>(body);
            if (players == "two") world.Spawn(new AnimationPlayer(), new ChildOf(body));
        });
        stage.Play();
        Assert.Contains(says, Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
        Assert.Equal(CutsceneState.Stopped, stage.Now.State);
        stage.Steps(1);
    }

    /// <summary>A file that takes its time.</summary>
    private sealed class FarAway(Task<byte[]> file) : IAssetSource
    {
        public string Id => "far.files";
        public string Prefix => "far/";
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) => file;
    }

    [Fact]
    public async Task ItBeginsOnceItsFilesAreLoaded()
    {
        var file = new TaskCompletionSource<byte[]>();
        var files = new Dictionary<string, string>(Files) { ["Late.cutscene"] = Stage.Head + "duration = 6.0\n" + Block("at = 0.0\nclip = \"far/Look.anim\"\nfadeIn = 0.0") };
        await using var stage = await Stage.StartAsync("duration = 1.0", Guard, files, [new PluginDefinition("far", register: [new FarAway(file.Task)])]);
        var late = stage.App.Assets.Load("icicle.cutscene:Late.cutscene");
        stage.World.Set(stage.Alarm, new Cutscene { Asset = late });
        stage.Play();
        for (var i = 0; stage.App.Assets.GetState(late) != AssetState.Ready && i < 5000; i++)
        {
            stage.Steps(1);
            await Task.Delay(1);
        }
        Assert.Equal(AssetState.Ready, stage.App.Assets.GetState(late));
        stage.Steps(3);
        Assert.Equal((0f, CutsceneState.Playing), (stage.Now.Time, stage.Now.State));

        file.SetResult(System.Text.Encoding.UTF8.GetBytes(Look));
        await stage.App.Assets.SettledAsync();
        stage.Steps(1);
        Assert.Equal(0.125f, stage.Now.Time);
        Near(10f, At(stage, "bone").Translation.X);
    }

    [Fact]
    public async Task ASkipThatComesBeforeItsFilesIsNotForgotten()
    {
        var file = new TaskCompletionSource<byte[]>();
        var files = new Dictionary<string, string>(Files) { ["Late.cutscene"] = Stage.Head + "duration = 6.0\n" + Block("at = 0.0\nclip = \"far/Look.anim\"") + "\n[[events]]\nat = 5.0\nname = \"door\"\n" };
        await using var stage = await Stage.StartAsync("duration = 1.0", Guard, files, [new PluginDefinition("far", register: [new FarAway(file.Task)])]);
        stage.World.Set(stage.Alarm, new Cutscene { Asset = stage.App.Assets.Load("icicle.cutscene:Late.cutscene") });
        stage.Play();
        stage.Steps(1);
        stage.World.Send(new SkipCutscene());
        stage.Steps(3);
        Assert.Equal(("", CutsceneState.Playing), (stage.Told, stage.Now.State));

        file.SetResult(System.Text.Encoding.UTF8.GetBytes(Look));
        for (var i = 0; stage.Now.State == CutsceneState.Playing && i < 5000; i++)
        {
            await stage.App.Assets.SettledAsync();
            stage.Steps(1);
        }
        stage.Steps(1);
        Assert.Equal(("(door) (end)", 6f), (stage.Told, stage.Now.Time));
    }

    [Fact]
    public async Task ItWaitsForTheSceneThatItsFigureIsIn()
    {
        var files = new Dictionary<string, string>(Files)
        {
            ["Figure.scene"] = """
                format = "icicle.scene@1"
                [components]
                "icicle.AnimationPlayer" = 1
                [[entities]]
                id = "body"
                [entities.components."icicle.AnimationPlayer"]
                """,
            ["Room.scene"] = """
                format = "icicle.scene@1"
                [components]
                "icicle.SceneInstance" = 1
                [[entities]]
                id = "guard"
                [entities.components."icicle.SceneInstance"]
                scene = "icicle.scene:Figure.scene"
                """,
        };
        await using var stage = await Stage.StartAsync("duration = 6.0\n" + Block("at = 0.0\nclip = \"Look.anim\"\nfadeIn = 0.0"), files: files);
        stage.World.Spawn(Stage.Named("guard", new Transform(), new SceneInstance { Scene = stage.App.Assets.Load("icicle.scene:Room.scene") }));
        await stage.App.Assets.SettledAsync();
        stage.Play();

        // A Scene in a Scene comes one Step later.
        stage.Steps(1);
        Assert.Equal((0f, CutsceneState.Playing), (stage.Now.Time, stage.Now.State));
        stage.Steps(1);
        Assert.Equal(0.125f, stage.Now.Time);
        Assert.True(stage.World.Has<AnimationOverride>(stage.Find("guard/guard/body")));
    }
}
