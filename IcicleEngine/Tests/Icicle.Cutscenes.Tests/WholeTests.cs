using System.Numerics;
using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Render;

namespace Icicle.Cutscenes.Tests;

/// <summary>One Cutscene with everything in it: played, skipped, saved and played again.</summary>
public sealed class WholeTests
{
    private const string Alarm = """
        duration = 6.0
        bars = 2.35
        cast = ["thief"]

        [[shots]]
        at = 0.0
        view = "view_guard"

        [[shots]]
        at = 2.5
        view = "view_relic"
        blend = 0.5

        [[shots]]
        at = 5.0
        blend = 1.0

        [[clips]]
        at = 0.5
        who = "guard"
        clip = "icicle.animationClip:Walk.anim"
        length = 3.0
        loop = true
        mark = "gate"

        [[clips]]
        at = 3.0
        who = "guard"
        clip = "icicle.animationClip:Look.anim"
        fadeIn = 0.5

        [[clips]]
        at = 1.0
        who = "thief"
        clip = "icicle.animationClip:Look.anim"
        mark = "corner"

        [[sounds]]
        at = 0.25
        sound = "icicle.audio:Bell.wav"
        who = "guard"
        fadeOut = 0.5

        [[sounds]]
        at = 3.0
        sound = "icicle.audio:Bell.wav"
        loop = true

        [[texts]]
        at = 0.5
        length = 2.0
        speaker = "guard.name"
        text = "alarm.heard"

        [[events]]
        at = 0.0
        name = "begins"

        [[events]]
        at = 1.75
        name = "alarm"
        value = 2.0

        [[events]]
        at = 6.0
        name = "gate"

        [[keys]]
        who = "lamp"
        path = "game.Lamp.power"
        times = [1.0, 2.0, 5.0]
        values = [0.0, 8.0, 3.0]

        [[keys]]
        who = "view_relic"
        path = "translation"
        times = [2.5, 5.0]
        values = [9.0, 2.0, 0.0, 5.0, 2.0, 0.0]

        [fade]
        times = [0.0, 0.5]
        values = [1.0, 0.0]
        """;

    private static uint Bone => AnimationCodec.TargetId("Rig/Bone");
    private static AnimationChannelData Track(float[] times, float[] values) => new(Bone, "translation", times, values);

    private static readonly Dictionary<string, string> Files = new()
    {
        ["Idle.anim"] = AnimationCodec.ToToml(new AnimationClipData([Track([0f, 1f, 2f], [0f, 1f, 0f, 0f, 1.1f, 0f, 0f, 1f, 0f])], 2f)),
        ["Look.anim"] = AnimationCodec.ToToml(new AnimationClipData([Track([0f, 2f], [0f, 1f, 0f, 1f, 1f, 0f])], 2f)),
        ["Walk.anim"] = AnimationCodec.ToToml(new AnimationClipData(
            [Track([0f, 1f], [0f, 1f, 0f, 0f, 1f, 1f])], 1f, Events: [new AnimationEventData(0.5f, "step")], Root: new AnimationRootTrack(Bone, [0f, 1f], [0f, 0f, 0f, 0f, 0f, -1.5f], [0f, 0.25f]))),
    };

    private static void Courtyard(World world)
    {
        var idle = AssetStore.Of(world)!.Load("icicle.animationClip:Idle.anim");
        void Person(string id, Vector3 place, params ComponentInit[] more)
        {
            var player = new AnimationPlayer();
            (player.Clip[0], player.Weight[0]) = (idle, 1f);
            var person = world.Spawn(Stage.Named(id, [new Transform(place), .. more]));
            var body = world.Spawn(Stage.Named($"{id}_body", player, new Transform(), new ChildOf(person)));
            world.Spawn(Stage.Named($"{id}_bone", new AnimationTarget { Id = Bone }, new Transform(new(0f, 1f, 0f)), new ChildOf(body)));
        }
        world.Spawn(Stage.Named("eye", new Camera(), new Projection(), new AudioListener(), new Transform(new(0f, 8f, 12f))));
        world.Spawn(Stage.Named("floor", new Transform(new(0f, -0.5f, 0f)), new RigidBody { Kind = RigidBodyKind.Static }, PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", new[] { 30f, 0.5f, 30f }))));
        world.Spawn(Stage.Named("crate", new Transform(new(6f, 5f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", new[] { 0.5f, 0.5f, 0.5f }))));
        Person("guard", new(-5f, 1f, 0f), new CharacterController());
        Person("thief", new(5f, 1f, 5f));
        world.Spawn(Stage.Named("gate", new Transform(new(-2f, 1f, 3f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f))));
        world.Spawn(Stage.Named("corner", new Transform(new(3f, 1f, -3f))));
        world.Spawn(Stage.Named("lamp", new Lamp { Power = 1f }));
        world.Spawn(Stage.Named("view_guard", new Shot { LookAt = world.FindBySceneId("guard")!.Value, LookOffset = new(0f, 1f, 0f), Shake = 0.01f }, new Transform(new(-2f, 2f, 9f))));
        world.Spawn(Stage.Named("view_relic", new Shot { FovY = 0.4f }, new Transform(new(9f, 2f, 0f))));
    }

    private static async Task<Stage> StartAsync()
    {
        var stage = await Stage.StartAsync(Alarm, Courtyard, Files, [JoltPhysicsPlugin.Instance]);
        var cutscene = stage.Now;
        cutscene.Cast[0] = stage.Find("thief");
        stage.World.Set(stage.Alarm, cutscene);
        return stage;
    }

    /// <summary>What a Cutscene leaves behind for good: where people are, and the values of its keys.</summary>
    private static (Vector3 Guard, Quaternion Turn, Transform Thief, float Lamp, Transform View, CutsceneState State) Left(Stage stage)
    {
        var guard = stage.World.Get<Transform>(stage.Find("guard"));
        return (guard.Translation with { Y = 0f }, guard.Rotation, stage.World.Get<Transform>(stage.Find("thief")), stage.World.Get<Lamp>(stage.Find("lamp")).Power,
            stage.World.Get<Transform>(stage.Find("view_relic")), stage.Now.State);
    }

    private static void NothingIsShown(Stage stage)
    {
        var (world, eye) = (stage.World, stage.Find("eye"));
        Assert.Equal(new Vector3(0f, 8f, 12f), world.Get<GlobalTransform>(eye).Translation);
        Assert.True(!world.TryGet(eye, out CameraShown shown) || shown with { Cut = 0 } == new CameraShown());
        Assert.Equal(new CutsceneNow(), world.Resource<CutsceneNow>());
        Assert.Empty(stage.Voices);
        Assert.False(world.Has<AnimationOverride>(stage.Find("guard_body")) || world.Has<AnimationOverride>(stage.Find("thief_body")));
        Assert.Equal(0, world.Archetypes.Sum(static a => a.Has(CutsceneSoundSource.Definition) ? a.Chunks.Sum(static c => c.Length) : 0));
    }

    [Fact]
    public async Task ItEndsTheSameWhereverItIsSkipped()
    {
        await using var played = await StartAsync();
        played.Play();
        played.Steps(48);
        NothingIsShown(played);
        Assert.Equal("begins alarm gate end", played.Told);
        var left = Left(played);

        foreach (var (step, told) in new[]
        {
            (0, "(begins) (alarm) (gate) (end)"), (1, "begins (alarm) (gate) (end)"), (5, "begins (alarm) (gate) (end)"), (14, "begins alarm (gate) (end)"),
            (22, "begins alarm (gate) (end)"), (30, "begins alarm (gate) (end)"), (47, "begins alarm (gate) (end)"),
        })
        {
            await using var skipped = await StartAsync();
            skipped.Play();
            skipped.Steps(step);
            skipped.World.Send(new SkipCutscene());
            skipped.Steps(1);
            NothingIsShown(skipped);
            Assert.Equal((step, told, left), (step, skipped.Told, Left(skipped)));
        }
    }

    [Fact]
    public async Task TwoRunsAreTheSameInEveryStep()
    {
        static async Task<List<string>> HashesAsync()
        {
            await using var stage = await StartAsync();
            stage.Play();
            var hashes = new List<string>();
            for (var i = 0; i < 60; i++)
            {
                stage.Steps(1);
                hashes.Add(WorldHasher.Compute(stage.World).Hash);
            }
            return hashes;
        }
        Assert.Equal(await HashesAsync(), await HashesAsync());
    }

    [Fact]
    public async Task ASaveInTheMiddleGoesOnAsIfNothingHadHappened()
    {
        foreach (var step in new[] { 3, 11, 26, 42 })
        {
            await using var stage = await StartAsync();
            stage.Play();
            stage.Steps(step);
            var saved = SceneCodec.SaveScene(stage.World).Scene;

            await using var later = await Stage.StartAsync(Alarm, files: Files, more: [JoltPhysicsPlugin.Instance]);
            later.World.Despawn(later.Alarm);
            SceneCodec.LoadScene(later.World, saved);
            later.Alarm = later.Find("alarm");
            var told = stage.Told;
            later.Steps(1);
            stage.Steps(1);
            Assert.Equal((step, Seen(stage)), (step, Seen(later)));
            stage.Steps(60);
            later.Steps(60);
            Assert.Equal((step, stage.Told), (step, $"{told} {later.Told}"));
            Assert.Equal(Left(stage), Left(later));
        }

        static (Vector3 Eye, CameraShown Shown, CutsceneNow Now, Vector3 Bone, int Voices) Seen(Stage stage) => (
            stage.World.Get<GlobalTransform>(stage.Find("eye")).Translation, stage.World.Get<CameraShown>(stage.Find("eye")) with { Cut = 0 }, stage.World.Resource<CutsceneNow>(),
            stage.World.Get<Transform>(stage.Find("guard_bone")).Translation, stage.Voices.Count);
    }
}
