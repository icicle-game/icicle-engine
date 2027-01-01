using System.Numerics;
using System.Text;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Animation.Tests;

public sealed class RootMotionTests
{
    private const string Walk = """
        duration = 2.0
        channels = []

        [root]
        target = 7
        times = [0.0, 1.0, 2.0]
        move = [0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 3.0]
        turn = [0.0, 0.0, 0.5]
        """;

    private static AnimationClip Decode(string toml)
    {
        var registry = App.Assemble([TransformPlugin.Instance, AnimationPlugin.Instance]).Registry;
        return AnimationCodec.DecodeBinary(AnimationCodec.EncodeBinary(AnimationCodec.FromToml(toml, "walk.anim")), registry, "walk.anim");
    }

    [Fact]
    public void AClipKeepsItsRootTrackInBothFormats()
    {
        var clip = Decode(Walk);
        Assert.NotNull(clip.Root);
        Assert.Equal(7u, clip.Root.Target);
        Assert.False(clip.Root.Height);
        Assert.Equal([0f, 1f, 2f], clip.Root.Times);
        Assert.Equal([0f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 3f], clip.Root.Move);
        Assert.Equal([0f, 0f, 0.5f], clip.Root.Turn);

        var again = Decode(AnimationCodec.ToToml(AnimationCodec.DataOf(clip)));
        Assert.Equal(clip.Root.Move, again.Root!.Move);
        Assert.Equal(clip.Root.Turn, again.Root.Turn);
        Assert.Equal(clip.Root.Times, again.Root.Times);
    }

    [Fact]
    public void AClipWithoutADurationLastsAsLongAsItsRootTrack() =>
        Assert.Equal(2f, Decode(Walk.Replace("duration = 2.0", "")).Duration);

    [Theory]
    [InlineData("times = [0.0, 1.0, 2.0]", "times = [0.0, 2.0, 1.0]", "strictly increasing")]
    [InlineData("times = [0.0, 1.0, 2.0]", "times = [0.0, 1.0]", "3 numbers in move")]
    [InlineData("turn = [0.0, 0.0, 0.5]", "turn = [0.0]", "one number in turn")]
    [InlineData("move = [0.0, 0.0, 0.0, 0.0, 0.0, 1.0,", "move = [0.0, 0.0, 0.0, 0.0, 0.5, 1.0,", "height = true")]
    [InlineData("target = 7", "target = -1", "target")]
    public void ARootTrackThatCannotBeRightIsRefused(string from, string to, string says) =>
        Assert.Contains(says, Assert.Throws<FormatException>(() => Decode(Walk.Replace(from, to))).Message);

    /// <summary>A clip whose travel goes straight on and turns evenly; the hips, target 7, bob on the spot.</summary>
    private static string Travel(float seconds, float forward, float turn = 0f, float up = 0f) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"""
        duration = {seconds:F6}

        [root]
        target = 7
        height = {(up != 0f ? "true" : "false")}
        times = [0.0, {seconds:F6}]
        move = [0.0, 0.0, 0.0, 0.0, {up:F6}, {forward:F6}]
        turn = [0.0, {turn:F6}]

        [[channels]]
        target = 7
        path = "translation"
        times = [0.0, {seconds:F6}]
        values = [0.0, 1.0, 0.0, 0.0, 1.0, 0.0]
        """);

    /// <summary>A clip that stays where it is and moves only <paramref name="target"/>.</summary>
    private static string InPlace(uint target = 7) => $"""
        duration = 1.0
        channels = [{"{"} target = {target}, path = "translation", times = [0.0], values = [0.0, 1.0, 0.0] {"}"}]
        """;

    private static async Task<App> Start(params (string Path, string Text)[] files)
    {
        var app = App.Create(new AppOptions(Plugins:
        [
            TransformPlugin.Instance, AnimationPlugin.Instance,
            new PluginDefinition("test.assets", register: [new MemoryAssetSource("test.mem", files.ToDictionary(static f => f.Path, static f => Encoding.UTF8.GetBytes(f.Text)))]),
        ]));
        await app.StartAsync();
        return app;
    }

    private static async Task<uint> Load(App app, string reference)
    {
        var handle = app.Assets.Load(reference);
        await app.Assets.SettledAsync();
        app.Step(0.0);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo(handle)!.State);
        return handle;
    }

    private static Task<uint> Clip(App app, string path) => Load(app, $"icicle.animationClip:{path}");

    private static void Run(App app, int steps, float dt = 1f / 60f)
    {
        for (var i = 0; i < steps; i++) app.Step(dt);
    }

    [Fact]
    public async Task AHundredLoopsGoAHundredTimesAsFar()
    {
        await using var app = await Start(("walk.anim", Travel(0.95f, 1.42f)));
        var walk = await Clip(app, "walk.anim");
        var player = app.World.Spawn(new RootMotion());
        AnimationCodec.Play(app.World, player, walk);
        // 95 seconds.
        Run(app, 5700);
        Assert.InRange(Vector3.Distance(app.World.Get<Transform>(player).Translation, new Vector3(0f, 0f, 142f)), 0f, 0.005f);
    }

    [Fact]
    public async Task MorePlayersThatMoveAllocateNoMoreInAStep()
    {
        async Task<long> Bytes(int players)
        {
            await using var app = await Start(("walk.anim", Travel(0.95f, 1.42f)));
            var walk = await Clip(app, "walk.anim");
            for (var i = 0; i < players; i++) AnimationCodec.Play(app.World, app.World.Spawn(new RootMotion()), walk);
            Run(app, 120);
            return Icicle.Tests.Allocations.Measure(() => app.Step(1.0 / 60.0), runs: 60);
        }

        Assert.Equal(await Bytes(1), await Bytes(64));
    }

    [Fact]
    public async Task WithoutRootMotionTheClipWalksOnTheSpot()
    {
        await using var app = await Start(("walk.anim", Travel(1f, 1.5f, 1f)));
        var walk = await Clip(app, "walk.anim");
        var player = app.World.Spawn(new Transform(new Vector3(1f, 2f, 3f)), new AnimationPlayer());
        AnimationCodec.Play(app.World, player, walk);
        Run(app, 30);
        Assert.Equal(new Transform(new Vector3(1f, 2f, 3f)), app.World.Get<Transform>(player));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(-1f)]
    public async Task AStepLongerThanTheClipCountsWholeCycles(float direction)
    {
        await using var app = await Start(("walk.anim", Travel(1f, 1.5f)));
        var walk = await Clip(app, "walk.anim");
        var player = app.World.Spawn(new RootMotion());
        AnimationCodec.Play(app.World, player, walk, speed: 37.25f * direction);
        app.Step(0.1);
        Assert.Equal(3.725f * 1.5f * direction, app.World.Get<Transform>(player).Translation.Z, 1e-3f);
        app.Step(0.1);
        Assert.Equal(7.45f * 1.5f * direction, app.World.Get<Transform>(player).Translation.Z, 1e-3f);
    }

    [Fact]
    public async Task FourQuarterTurnsWalkASquareBackToTheStart()
    {
        await using var app = await Start(("turn.anim", Travel(0.7f, 1.2f, MathF.PI / 2f)));
        var clip = await Clip(app, "turn.anim");
        var player = app.World.Spawn(new RootMotion());
        AnimationCodec.Play(app.World, player, clip);
        // 0.7 seconds is 42 steps: after two loops it is at the far corner, looking back.
        Run(app, 84);
        var half = app.World.Get<Transform>(player);
        Assert.InRange(half.Translation.Length(), 1f, 2f);
        Assert.InRange(MathF.Abs(half.Rotation.Y), 0.9999f, 1.0001f);
        Run(app, 84);
        var back = app.World.Get<Transform>(player);
        Assert.InRange(back.Translation.Length(), 0f, 0.005f);
        Assert.InRange(MathF.Abs(back.Rotation.W), 0.9999f, 1.0001f);
    }

    [Fact]
    public async Task AOnceClipStopsAtItsEndAndPlayingItBackwardsReturns()
    {
        await using var app = await Start(("lunge.anim", Travel(0.5f, 2f, 0.6f)));
        var lunge = await Clip(app, "lunge.anim");
        var player = app.World.Spawn(new RootMotion());
        AnimationCodec.Play(app.World, player, lunge, mode: "once");
        Run(app, 60);
        // Straight on in its own first direction, however far it turned on the way.
        Assert.InRange(Vector3.Distance(app.World.Get<Transform>(player).Translation, new Vector3(0f, 0f, 2f)), 0f, 1e-3f);
        Assert.Equal(default, app.World.Get<RootMotionStep>(player).Move);

        app.World.Set(player, app.World.Get<AnimationPlayer>(player) with { Speed = new PerSlot<float>(-1f) });
        Run(app, 60);
        Assert.InRange(app.World.Get<Transform>(player).Translation.Length(), 0f, 1e-3f);
    }

    [Fact]
    public async Task ThePlayersScaleAndDirectionApplyToTheTravel()
    {
        await using var app = await Start(("walk.anim", Travel(1f, 1.5f)));
        var walk = await Clip(app, "walk.anim");
        var player = app.World.Spawn(new RootMotion(), new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f), new Vector3(2f)));
        AnimationCodec.Play(app.World, player, walk);
        Run(app, 60);
        Assert.InRange(Vector3.Distance(app.World.Get<Transform>(player).Translation, new Vector3(3f, 0f, 0f)), 0f, 1e-3f);
    }

    [Fact]
    public async Task EquallyWeightedClipsGoAtTheMeanOfTheirSpeeds()
    {
        await using var app = await Start(("walk.anim", Travel(1f, 1.4f)), ("run.anim", Travel(0.6f, 2.7f)));
        var (walk, run) = (await Clip(app, "walk.anim"), await Clip(app, "run.anim"));
        var player = app.World.Spawn(new RootMotion());
        // 1.4 and 4.5 m/s; two equal weights that do not add up to 1.
        AnimationCodec.Play(app.World, player, walk, slot: 0, weight: 0.4f);
        AnimationCodec.Play(app.World, player, run, slot: 1, weight: 0.4f);
        Run(app, 180);
        Assert.InRange(app.World.Get<Transform>(player).Translation.Z / 3f, 2.95f * 0.99f, 2.95f * 1.01f);
        Assert.Equal(1f, app.World.Get<RootMotionStep>(player).Share);
    }

    [Fact]
    public async Task ACrossfadeFromAnInPlaceClipTakesOverByItsWeight()
    {
        await using var app = await Start(("idle.anim", InPlace()), ("walk.anim", Travel(1f, 1.5f)));
        var (idle, walk) = (await Clip(app, "idle.anim"), await Clip(app, "walk.anim"));
        var player = app.World.Spawn(new RootMotion());
        AnimationCodec.Play(app.World, player, idle);
        Run(app, 10);
        Assert.Equal(default, app.World.Get<RootMotionStep>(player));

        AnimationCodec.Crossfade(app.World, player, walk, 0.5f);
        for (var i = 1; i <= 40; i++)
        {
            app.Step(1.0 / 60.0);
            var step = app.World.Get<RootMotionStep>(player);
            var share = MathF.Min(1f, i / 30f);
            Assert.Equal(share, step.Share, 1e-4f);
            Assert.Equal(share * 1.5f / 60f, step.Move.Z, 1e-5f);
        }
    }

    [Theory]
    // A full layer replaces the travel, one at half its weight mixes it in.
    [InlineData("override", 1f, "", "strafe.anim", 0.5f, 1f)]
    [InlineData("override", 0.5f, "", "strafe.anim", 1f, 1f)]
    // An in-place clip that drives the hips takes the travel away, one that drives something else leaves it.
    [InlineData("override", 1f, "", "stand.anim", 0f, 0f)]
    [InlineData("override", 1f, "", "wave.anim", 1.5f, 1f)]
    // A mask that leaves the hips out keeps the layer out of the travel; additive layers never count.
    [InlineData("override", 1f, "mask = { exclude = [\"Hips\"] }", "strafe.anim", 1.5f, 1f)]
    [InlineData("additive", 1f, "", "strafe.anim", 1.5f, 1f)]
    public async Task ALayerCountsWhereItDrivesTheHips(string blend, float weight, string mask, string clip, float forward, float share)
    {
        var hips = AnimationCodec.TargetId("Hips");
        string OnHips(string text) => text.Replace("target = 7", $"target = {hips}") + $"\n[targetPaths]\n\"{hips}\" = \"Hips\"\n";
        await using var app = await Start(
            ("walk.anim", OnHips(Travel(1f, 1.5f))), ("strafe.anim", OnHips(Travel(1f, 0.5f))), ("stand.anim", InPlace(hips)), ("wave.anim", InPlace(8)),
            ("figure.animgraph", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
                format = "icicle.animationGraph@1"
                defaultState = "walk"
                states = [{"{"} name = "walk", clip = "walk.anim" {"}"}]

                [[layers]]
                name = "over"
                blendMode = "{blend}"
                weight = {weight:F2}
                defaultState = "it"
                states = [{"{"} name = "it", clip = "{clip}" {"}"}]
                {mask}
                """)));
        var graph = await Load(app, $"{AnimationGraphCodec.KindId}:figure.animgraph");
        var player = app.World.Spawn(new RootMotion(), new AnimationController { Graph = new AssetHandle(graph) });
        Run(app, 30);
        var step = app.World.Get<RootMotionStep>(player);
        Assert.Equal(forward / 60f, step.Move.Z, 1e-5f);
        Assert.Equal(share, step.Share, 1e-5f);
    }

    [Fact]
    public async Task ATransitionOfTheGraphBlendsTheTravel()
    {
        await using var app = await Start(
            ("idle.anim", InPlace()), ("walk.anim", Travel(1f, 1.5f)),
            ("figure.animgraph", """
                format = "icicle.animationGraph@1"
                defaultState = "idle"
                parameters = [{ name = "go", type = "bool" }]
                states = [{ name = "idle", clip = "idle.anim" }, { name = "walk", clip = "walk.anim" }]
                transitions = [
                  { from = "idle", to = "walk", duration = 0.25, conditions = [{ param = "go", op = "eq", value = true }] },
                  { from = "walk", to = "idle", duration = 0.25, conditions = [{ param = "go", op = "eq", value = false }] },
                ]
                """));
        var graph = await Load(app, $"{AnimationGraphCodec.KindId}:figure.animgraph");
        var player = app.World.Spawn(new RootMotion(), new AnimationController { Graph = new AssetHandle(graph) });
        void Go(float go) => app.World.Set(player, app.World.Get<AnimationController>(player).WithParam(0, go));
        Run(app, 5);
        Assert.Equal(0f, app.World.Get<RootMotionStep>(player).Share);
        Go(1f);
        var before = 0f;
        for (var i = 1; i <= 20; i++)
        {
            app.Step(1.0 / 60.0);
            var step = app.World.Get<RootMotionStep>(player);
            Assert.InRange(step.Share, before, 1f);
            Assert.Equal(step.Share * 1.5f / 60f, step.Move.Z, 1e-5f);
            before = step.Share;
        }
        Assert.Equal(1f, before);
        Go(0f);
        Run(app, 20);
        Assert.Equal(default, app.World.Get<RootMotionStep>(player));
    }

    [Fact]
    public async Task ACharacterNeedsThePluginThatMovesCharacters()
    {
        await using var app = await Start(("walk.anim", Travel(1f, 1.5f)));
        var player = app.World.Spawn(new RootMotion { Drive = RootMotionDrive.Character });
        var error = Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60.0));
        Assert.Contains("icicle.rootMotion", error.ToString());
        Assert.Contains(player.ToString(), error.ToString());
    }

    [Theory]
    [InlineData(1f, 1f, 1f)]
    [InlineData(-1f, 1f, 1f)]
    [InlineData(1f, 1f, -1f)]
    [InlineData(-2f, 2f, -2f)]
    public async Task AMirroredFigureTurnsTheWayItLooks(float x, float y, float z)
    {
        await using var app = await Start(("curve.anim", Travel(0.5f, 2f, 0.6f)));
        var curve = await Clip(app, "curve.anim");
        var start = new Transform(new Vector3(1f, 0f, 2f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f), new Vector3(x, y, z));
        var player = app.World.Spawn(new RootMotion(), start);
        AnimationCodec.Play(app.World, player, curve, mode: "once");
        Run(app, 60);

        // Where a point in front of the figure would be if the clip still moved the hips.
        static Matrix4x4 MatrixOf(Transform t) => Matrix4x4.CreateScale(t.Scale) * Matrix4x4.CreateFromQuaternion(t.Rotation) * Matrix4x4.CreateTranslation(t.Translation);
        var front = new Vector3(0.3f, 1f, 1f);
        var expected = Vector3.Transform(front, Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateTranslation(0f, 0f, 2f) * MatrixOf(start));
        Assert.InRange(Vector3.Distance(expected, Vector3.Transform(front, MatrixOf(app.World.Get<Transform>(player)))), 0f, 2e-3f);
    }

    [Fact]
    public void AFigureWithoutScaleGoesTheWayOfItsClipToTheLastBit()
    {
        var travel = new RootTravel(new Vector3(0.1f, 0.2f, 0.7f), 0.3f);
        var left = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        Assert.Equal(travel, travel.OutOf(new Transform(new Vector3(3f))));
        Assert.Equal(travel with { Move = Vector3.Transform(travel.Move, left) }, travel.OutOf(new Transform(default, left)));
    }
}
