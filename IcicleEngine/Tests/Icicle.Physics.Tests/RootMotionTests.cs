using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class RootMotionTests
{
    private const float Step = 1f / 60f;
    private const uint Foot = 9;

    /// <summary>
    /// A clip whose travel is <paramref name="way"/> of the part of the clip that has passed, with a foot that stays where it
    /// is on the ground: on the spot it goes back as fast as the figure goes on.
    /// </summary>
    private static string Travel(float seconds, Func<float, Vector3> way, float turn = 0f, int keys = 30)
    {
        List<float> times = [], move = [], turns = [], foot = [];
        for (var i = 0; i <= keys; i++)
        {
            var part = (float)i / keys;
            var at = way(part);
            times.Add(part * seconds);
            move.AddRange([at.X, at.Y, at.Z]);
            turns.Add(turn * part);
            foot.AddRange([-at.X, 0f, -at.Z]);
        }
        static string List(List<float> values) => $"[{string.Join(", ", values.Select(static v => v.ToString("F7", CultureInfo.InvariantCulture)))}]";
        return $"""
            [root]
            target = 7
            height = {(way(0.5f).Y != 0f ? "true" : "false")}
            times = {List(times)}
            move = {List(move)}
            turn = {List(turns)}

            [[channels]]
            target = {Foot}
            path = "translation"
            times = {List(times)}
            values = {List(foot)}
            """;
    }

    private static Func<float, Vector3> Forward(float meters) => part => new Vector3(0f, 0f, meters * part);

    private const string Idle = """
        duration = 1.0
        channels = [{ target = 9, path = "translation", times = [0.0], values = [0.0, 0.0, 0.0] }]
        """;

    private sealed record Rig(App App, Entity Character, Entity Figure, Entity Foot, List<Transform> Trail) : IAsyncDisposable
    {
        public World World => App.World;
        public Vector3 At => World.Get<Transform>(Character).Translation;
        public ValueTask DisposeAsync() => App.DisposeAsync();

        public uint Load(string path, string kind = "icicle.animationClip")
        {
            var handle = App.Assets.Load($"{kind}:{path}");
            App.Assets.SettledAsync().GetAwaiter().GetResult();
            App.Step(0.0);
            Assert.Equal(AssetState.Ready, App.Assets.GetInfo(handle)!.State);
            return handle;
        }

        public void Steps(int count)
        {
            for (var i = 0; i < count; i++) App.Step(1.0 / 60.0);
        }
    }

    /// <summary>A character on a floor whose top is at 0, with a figure at its soles that drives it.</summary>
    private static async Task<Rig> Start(bool interpolate, params (string Path, string Text)[] files)
    {
        var trail = new List<Transform>();
        var record = SystemDefinition.Define("test.record", on: CoreSchedules.FixedUpdate, after: [PhysicsPlugin.PhysicsSetId], run: (Query<Transform, With<CharacterController>> characters) =>
        {
            foreach (var (place, _) in characters) trail.Add(place);
        });
        var app = App.Create(new AppOptions(Plugins:
        [
            TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance,
            (JoltPhysicsPlugin.Instance, new JsonObject { ["interpolate"] = interpolate, ["workerThreads"] = 0 }), RootMotionPlugin.Plugin,
            new PluginDefinition("test.assets", register: [new MemoryAssetSource("test.mem", files.ToDictionary(static f => f.Path, static f => Encoding.UTF8.GetBytes(f.Text))), record]),
        ], Ambiguity: AmbiguityPolicy.Error));
        await app.StartAsync();
        var w = app.World;
        w.Spawn(new Transform(new Vector3(0f, -0.5f, 0f)), new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.Box, HalfExtents = new Vector3(200f, 0.5f, 200f) });
        var character = w.Spawn(new Transform(new Vector3(0f, 0.92f, 0f)), new CharacterController());
        var figure = w.Spawn(new Transform(new Vector3(0f, -0.92f, 0f)), new ChildOf(character), new RootMotion { Drive = RootMotionDrive.Character });
        var foot = w.Spawn(new Transform(Vector3.Zero), new ChildOf(figure), new AnimationTarget { Id = Foot });
        var rig = new Rig(app, character, figure, foot, trail);
        rig.Steps(30);
        trail.Clear();
        return rig;
    }

    [Fact]
    public async Task AWorldThatWentBackShowsTheFeetAsBefore()
    {
        await using var rig = await Start(true, ("walk.anim", Travel(0.95f, Forward(1.42f))), ("run.anim", Travel(0.6f, Forward(2.5f), 0.3f)));
        var (walk, run) = (rig.Load("walk.anim"), rig.Load("run.anim"));
        AnimationCodec.Play(rig.World, rig.Figure, walk);
        AnimationCodec.Crossfade(rig.World, rig.Figure, run, 0.8f);
        var test = new SyncTest(rig.App, 9);
        for (var step = 0; step < 200; step++)
        {
            test.BeforeStep();
            // Most Steps have no FixedUpdate, and show the figure between the last two that had.
            rig.App.Step(step % 5 == 0 ? 1.0 / 60 : 1.0 / 170);
            var different = test.AfterStep();
            Assert.True(different is null, $"Step {step}: {string.Join('\n', (different ?? []).Take(4))}");
        }
        Assert.Equal((200, 0), (test.Compared, test.Restarts));
    }

    [Fact]
    public async Task ACharacterGoesAsFarAsItsClipAndTurnsWithIt()
    {
        await using var rig = await Start(true, ("walk.anim", Travel(0.95f, Forward(1.42f))), ("turn.anim", Travel(1f, static _ => Vector3.Zero, MathF.PI / 2f)));
        var (walk, turn) = (rig.Load("walk.anim"), rig.Load("turn.anim"));
        AnimationCodec.Play(rig.World, rig.Figure, walk);
        // 9.5 seconds: ten times the clip.
        rig.Steps(570);
        Assert.Equal(14.2f, rig.At.Z, 0.01f);
        AnimationCodec.Play(rig.World, rig.Figure, turn);
        rig.Steps(60);
        Assert.Equal(14.2f, rig.At.Z, 0.01f);
        AnimationCodec.Play(rig.World, rig.Figure, walk);
        rig.Steps(57);
        // It looks to +X after a quarter turn to the left.
        Assert.Equal(1.42f, rig.At.X, 0.01f);
        Assert.Equal(14.2f, rig.At.Z, 0.01f);
        Assert.Equal(new Transform(new Vector3(0f, -0.92f, 0f)), rig.World.Get<Transform>(rig.Figure));
    }

    [Fact]
    public async Task TheCharacterGoesWhereItsFigureLooksInTheScaleOfTheFigure()
    {
        await using var rig = await Start(true, ("walk.anim", Travel(1f, Forward(1.5f))));
        rig.World.Set(rig.Figure, new Transform(new Vector3(0f, -0.92f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f), new Vector3(1.2f)));
        AnimationCodec.Play(rig.World, rig.Figure, rig.Load("walk.anim"));
        rig.Steps(60);
        Assert.Equal(1.8f, rig.At.X, 2e-3f);
        Assert.Equal(0f, rig.At.Z, 2e-3f);
    }

    // 1.5 m/s in the mean, from half of it to one and a half times as fast.
    private static Vector3 Uneven(float part) => new(0f, 0f, 1.5f * part + 0.12f * MathF.Sin(2f * MathF.PI * part));

    private static IEnumerable<double> Frames(string pattern)
    {
        var random = new Random(4);
        for (var i = 0; ; i++)
        {
            yield return pattern switch
            {
                "30" => 1.0 / 30.0,
                "60" => 1.0 / 60.0,
                "144" => 1.0 / 144.0,
                "uneven" => 0.010 + 0.014 * random.NextDouble(),
                "hitch" => i == 40 ? 0.1 : 1.0 / 90.0,
                _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
            };
        }
    }

    [Fact]
    public async Task TheFrameRateDoesNotChangeWhereTheCharacterGoes()
    {
        var trails = new List<Transform[]>();
        foreach (var pattern in (string[])["30", "60", "144", "uneven", "hitch"])
        {
            await using var rig = await Start(true, ("walk.anim", Travel(1f, Uneven, 0.7f)));
            AnimationCodec.Play(rig.World, rig.Figure, rig.Load("walk.anim"));
            foreach (var dt in Frames(pattern))
            {
                rig.App.Step(dt);
                if (rig.Trail.Count >= 120) break;
            }
            trails.Add([.. rig.Trail.Take(120)]);
        }
        // Two seconds of physics steps, the same to the last bit in each.
        Assert.All(trails, trail => Assert.Equal(trails[0], trail));
        Assert.True(trails[0][^1].Translation.Z > 1f);
    }

    [Theory]
    [InlineData("30", true)]
    [InlineData("60", true)]
    [InlineData("144", true)]
    [InlineData("uneven", true)]
    [InlineData("hitch", true)]
    // Without interpolation the body is drawn where the last physics step left it, and so is the pose.
    [InlineData("144", false)]
    public async Task TheFootOnTheGroundDoesNotSlide(string pattern, bool interpolate)
    {
        await using var rig = await Start(interpolate, ("walk.anim", Travel(1f, Uneven, keys: 23)));
        AnimationCodec.Play(rig.World, rig.Figure, rig.Load("walk.anim"));
        var worst = 0f;
        var frames = 0;
        foreach (var dt in Frames(pattern).Take(500))
        {
            rig.App.Step(dt);
            if (rig.World.Get<AnimationPlayer>(rig.Figure).Time[0] == 0f) continue;
            var foot = rig.World.Get<GlobalTransform>(rig.Foot).Translation.Z;
            // The foot is put down again 1.5 m further on in every cycle.
            worst = MathF.Max(worst, MathF.Abs(foot - MathF.Round(foot / 1.5f) * 1.5f));
            frames++;
        }
        Assert.True(frames > 400);
        Assert.True(worst <= 0.002f, $"the foot slides {worst * 1000f:F2} mm");
    }

    [Fact]
    public async Task ACrossfadeHandsTheCharacterOverFromTheStickToTheClip()
    {
        await using var rig = await Start(true, ("idle.anim", Idle), ("walk.anim", Travel(1f, Forward(1.5f))));
        var (idle, walk) = (rig.Load("idle.anim"), rig.Load("walk.anim"));
        AnimationCodec.Play(rig.World, rig.Figure, idle);
        var asked = new CharacterMove { Velocity = new Vector3(2f, 0f, 0.5f) };
        rig.World.Set(rig.Character, asked);
        rig.Steps(2);
        Assert.Equal(2f, rig.World.Get<CharacterState>(rig.Character).Velocity.X, 1e-4f);

        AnimationCodec.Crossfade(rig.World, rig.Figure, walk, 0.25f);
        for (var i = 1; i <= 20; i++)
        {
            rig.Steps(1);
            var share = MathF.Min(1f, i / 15f);
            var velocity = rig.World.Get<CharacterState>(rig.Character).Velocity;
            Assert.Equal(2f * (1f - share), velocity.X, 2e-3f);
            Assert.Equal(0.5f * (1f - share) + 1.5f * share, velocity.Z, 2e-3f);
            // What the Game asked for stays what it was.
            Assert.Equal(asked, rig.World.Get<CharacterMove>(rig.Character));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFadeGoesOnBetweenThePhysicsSteps(bool byGraph)
    {
        const string graph = """
            format = "icicle.animationGraph@1"
            defaultState = "back"
            parameters = [{ name = "go", type = "bool" }]
            states = [{ name = "back", clip = "back.anim" }, { name = "front", clip = "front.anim" }]
            transitions = [{ from = "back", to = "front", duration = 0.25, conditions = [{ param = "go", op = "eq", value = true }] }]
            """;
        await using var rig = await Start(true, ("back.anim", Idle), ("front.anim", Idle.Replace("[0.0, 0.0, 0.0]", "[0.0, 0.0, 0.3]")), ("fade.animgraph", graph));
        var (back, front) = (rig.Load("back.anim"), rig.Load("front.anim"));
        if (byGraph) rig.World.Insert(rig.Figure, new AnimationController { Graph = new AssetHandle(rig.Load("fade.animgraph", AnimationGraphCodec.KindId)) });
        else AnimationCodec.Play(rig.World, rig.Figure, back);
        rig.Steps(5);
        if (byGraph) rig.World.Set(rig.Figure, rig.World.Get<AnimationController>(rig.Figure).WithParam(0, 1f));
        else AnimationCodec.Crossfade(rig.World, rig.Figure, front, 0.25f);

        var (last, frames) = (0f, 0);
        for (var i = 0; i < 60; i++)
        {
            rig.App.Step(1.0 / 144.0);
            var foot = rig.World.Get<GlobalTransform>(rig.Foot).Translation.Z;
            // 0.3 m in 36 pictures, each as far as the one before.
            if (last > 0.03f && foot < 0.27f)
            {
                Assert.Equal(0.3f / 36f, foot - last, 5e-4f);
                frames++;
            }
            last = foot;
        }
        Assert.InRange(frames, 24, 32);
        Assert.Equal(0.3f, last, 1e-4f);
    }

    [Fact]
    public async Task AWallKeepsNothingBackForLater()
    {
        await using var rig = await Start(true, ("walk.anim", Travel(1f, Forward(1.5f))));
        var wall = rig.World.Spawn(new Transform(new Vector3(0f, 1f, 1f)), new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.Box, HalfExtents = new Vector3(2f, 1f, 0.1f) });
        AnimationCodec.Play(rig.World, rig.Figure, rig.Load("walk.anim"));
        rig.Steps(120);
        var held = rig.At.Z;
        Assert.InRange(held, 0.4f, 0.6f);
        rig.World.Despawn(wall);
        for (var i = 0; i < 60; i++)
        {
            var before = rig.At.Z;
            rig.Steps(1);
            Assert.InRange(rig.At.Z - before, 0f, 1.5f * Step + 1e-4f);
        }
        Assert.Equal(held + 1.5f, rig.At.Z, 0.03f);
    }

    [Fact]
    public async Task AClipWithHeightLiftsTheCharacterAndGravityReturnsAfterIt()
    {
        // Up 1.2 m and on 2 m over a second, and down again by the half.
        await using var rig = await Start(true, ("vault.anim", Travel(1f, static part => new Vector3(0f, part < 0.5f ? 2.4f * part : 1.8f - 1.2f * part, 2f * part))));
        var vault = rig.Load("vault.anim");
        var ground = rig.At.Y;
        AnimationCodec.Play(rig.World, rig.Figure, vault, mode: "once");
        var peak = 0f;
        for (var i = 0; i < 60; i++)
        {
            rig.Steps(1);
            peak = MathF.Max(peak, rig.At.Y - ground);
        }
        Assert.Equal(1.2f, peak, 0.005f);
        Assert.Equal(0.6f, rig.At.Y - ground, 0.005f);
        Assert.Equal(2f, rig.At.Z, 0.005f);
        rig.Steps(60);
        Assert.Equal(ground, rig.At.Y, 0.03f);
    }

    [Fact]
    public async Task AClipWithoutHeightLeavesTheJumpToTheGame()
    {
        await using var rig = await Start(true, ("walk.anim", Travel(1f, Forward(1.5f))));
        AnimationCodec.Play(rig.World, rig.Figure, rig.Load("walk.anim"));
        rig.Steps(10);
        rig.World.Set(rig.Character, new CharacterMove { Velocity = new Vector3(0f, 5f, 0f), Flags = CharacterMoveFlags.Jump });
        var peak = 0f;
        for (var i = 0; i < 40; i++)
        {
            rig.Steps(1);
            peak = MathF.Max(peak, rig.At.Y);
        }
        // v²/2g is 1.27 m.
        Assert.InRange(peak - 0.92f, 1.1f, 1.4f);
    }

    [Fact]
    public async Task AFigureWithoutACharacterAndACharacterWithTwoFiguresAreRefused()
    {
        await using (var rig = await Start(true, ("idle.anim", Idle)))
        {
            var lost = rig.World.Spawn(new RootMotion { Drive = RootMotionDrive.Character });
            var error = Assert.ThrowsAny<Exception>(() => rig.Steps(1));
            Assert.Contains($"RootMotion on {lost} drives a character, but neither it nor an Entity above it has a CharacterController", error.ToString());
        }
        await using (var rig = await Start(true, ("idle.anim", Idle)))
        {
            rig.World.Spawn(new RootMotion { Drive = RootMotionDrive.Character }, new ChildOf(rig.Character));
            Assert.Contains("another figure drives already", Assert.ThrowsAny<Exception>(() => rig.Steps(1)).ToString());
        }
    }

    [Fact]
    public async Task ACharacterWithAMirroredFigureTurnsTheWayTheFigureLooks()
    {
        await using var rig = await Start(true, ("turn.anim", Travel(1f, static _ => Vector3.Zero, MathF.PI / 2f)), ("walk.anim", Travel(1f, Forward(1.5f))));
        rig.World.Set(rig.Figure, new Transform(new Vector3(0f, -0.92f, 0f)) { Scale = new Vector3(-1f, 1f, 1f) });
        var (turn, walk) = (rig.Load("turn.anim"), rig.Load("walk.anim"));
        AnimationCodec.Play(rig.World, rig.Figure, turn);
        rig.Steps(60);
        AnimationCodec.Play(rig.World, rig.Figure, walk);
        rig.Steps(60);
        // The turn to the left is one to the right in the mirror.
        Assert.Equal(-1.5f, rig.At.X, 0.01f);
    }
}
