using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;

namespace Icicle.Cutscenes.Tests;

/// <summary>Looking at a second of a Cutscene in Edit Mode: it is in the picture, and nowhere else.</summary>
public sealed class PreviewTests
{
    private const string Text = """
        duration = 5.0
        bars = 2.0

        [[shots]]
        at = 1.0
        view = "far"

        [[shots]]
        at = 3.0
        blend = 1.0

        [[clips]]
        at = 1.0
        who = "guard"
        clip = "icicle.animationClip:Look.anim"
        length = 2.0
        fadeIn = 1.0
        mark = "door"

        [[sounds]]
        at = 1.0
        sound = "icicle.audio:Bell.wav"

        [[texts]]
        at = 0.0
        length = 1.5
        text = "hello"

        [[events]]
        at = 1.0
        name = "ring"

        [[keys]]
        who = "lamp"
        path = "game.Lamp.power"
        times = [0.0, 4.0]
        values = [0.0, 8.0]
        """;

    private static uint Bone => AnimationCodec.TargetId("Rig/Bone");

    /// <summary>What the picture was made of in the last Step, and what is there for the author between two.</summary>
    private sealed record Look(Vector3 Eye, Vector3 Guard, Vector3 GuardSeen, Vector3 Bone, float Power)
    {
        public static Look At(World world)
        {
            Entity Find(string id) => world.FindBySceneId(id)!.Value;
            var eye = CameraShown.EyeOf(world, Find("eye"));
            return new(
                new(eye[3], eye[7], eye[11]), world.Get<Transform>(Find("guard")).Translation, world.Get<GlobalTransform>(Find("guard")).Translation,
                world.Get<Transform>(Find("bone")).Translation, world.Get<Lamp>(Find("lamp")).Power);
        }
    }

    private static readonly Look Authored = new(new(1f, 2f, 3f), new(0f, 0f, 7f), new(0f, 0f, 7f), new(0f, 1f, 0f), 5f);

    /// <param name="fail">Sets where a System fails, if anywhere.</param>
    private sealed class Set(Stage stage, ProtocolClient client, Func<Look?> drawn, Func<string, string> fail) : IAsyncDisposable
    {
        public Stage Stage => stage;
        public World World => stage.World;
        public Look Drawn => drawn()!;
        public string FailsIn { set => fail(value); }
        public async Task<JsonObject?> Call(string method, params (string Name, JsonNode Value)[] given) =>
            (JsonObject?)await client.CallAsync(method, new JsonObject(given.Select(static g => KeyValuePair.Create(g.Name, (JsonNode?)g.Value))));
        public Task Preview(double time) => Call("cutscene.preview", ("entity", "alarm"), ("time", time));

        public ValueTask DisposeAsync() => stage.DisposeAsync();
    }

    private static async Task<Set> StartAsync(string text = Text, AppMode mode = AppMode.Edit)
    {
        (Look? drawn, var fails) = (null, "");
        var stage = await Stage.StartAsync(
            text,
            static world =>
            {
                world.Spawn(Stage.Named("eye", new Camera(), new Projection(), new Transform(new(1f, 2f, 3f))));
                world.Spawn(Stage.Named("far", new Shot { FovY = 0.5f }, new Transform(new(101f, 2f, 3f))));
                world.Spawn(Stage.Named("lamp", new Lamp { Power = 5f }));
                world.Spawn(Stage.Named("door", new Transform(new(0f, 0f, 20f))));
                var guard = world.Spawn(Stage.Named("guard", new Transform(new(0f, 0f, 7f)), new AnimationPlayer()));
                world.Spawn(Stage.Named("bone", new Transform(new(0f, 1f, 0f)), new AnimationTarget { Id = Bone }, new ChildOf(guard)));
            },
            new Dictionary<string, string> { ["Look.anim"] = AnimationCodec.ToToml(new AnimationClipData([new AnimationChannelData(Bone, "translation", [0f], [0f, 9f, 0f])], 9f)) },
            [
                InspectionPlugin.Instance,
                new PluginDefinition("draws", register:
                [
                    SystemDefinition.Define("draws.look", on: CoreSchedules.Extract, edit: EditPolicy.Run, run: (World world) =>
                    {
                        if (world.FindBySceneId("eye") is not null) drawn = Look.At(world);
                        if (fails == "picture") throw new InvalidOperationException("The picture failed.");
                    }),
                    SystemDefinition.Define(
                        "draws.between", on: CoreSchedules.PostUpdate, after: [CutscenePlugin.FiguresSystemId], before: [CutscenePlugin.KeysSystemId], edit: EditPolicy.Run,
                        run: (World _) =>
                        {
                            if (fails == "pose") throw new InvalidOperationException("The pose failed.");
                        }),
                ]),
            ],
            mode);
        stage.App.Step(0);
        return new Set(stage, new ProtocolClient(stage.App.Inspection.CreateHandler(new InspectionServeOptions())), () => drawn, value => fails = value);
    }

    private static void Same(Look expected, Look actual)
    {
        foreach (var (e, a) in new[] { (expected.Eye, actual.Eye), (expected.Guard, actual.Guard), (expected.GuardSeen, actual.GuardSeen), (expected.Bone, actual.Bone), (new(expected.Power), new(actual.Power)) })
            Assert.True(Vector3.Distance(e, a) < 1e-3f, $"Expected {expected}, not {actual}.");
    }

    [Fact]
    public async Task ThePictureShowsTheSecondAndTheWorldStaysAsItIs()
    {
        await using var set = await StartAsync();
        var hash = WorldHasher.Compute(set.World).Hash;
        var scene = SceneCodec.SaveScene(set.World).Scene.ToJson().ToJsonString();
        Same(Authored, set.Drawn);

        foreach (var (time, look) in new[]
        {
            (0.5, Authored with { Power = 1f }),
            (1.5, new Look(new(101f, 2f, 3f), new(0f, 0f, 20f), new(0f, 0f, 20f), new(0f, 5f, 0f), 3f)),
            (2.5, new Look(new(101f, 2f, 3f), new(0f, 0f, 20f), new(0f, 0f, 20f), new(0f, 9f, 0f), 5f)),
            (3.5, new Look(new(51f, 2f, 3f), new(0f, 0f, 20f), new(0f, 0f, 20f), new(0f, 1f, 0f), 7f)),
            (0.0, Authored with { Power = 0f }),
        })
        {
            await set.Preview(time);
            for (var i = 0; i < 2; i++)
            {
                set.Stage.App.Step(0);
                Same(look, set.Drawn);
                Same(Authored, Look.At(set.World) with { Eye = set.World.Get<GlobalTransform>(set.Stage.Find("eye")).Translation, GuardSeen = Authored.GuardSeen });
                Assert.Equal(hash, WorldHasher.Compute(set.World).Hash);
                Assert.Equal(scene, SceneCodec.SaveScene(set.World).Scene.ToJson().ToJsonString());
            }
        }
        Assert.Equal(new CameraShown { Bars = 2f }, set.World.Get<CameraShown>(set.Stage.Find("eye")) with { Cut = 0 });

        await set.Preview(2.5);
        set.Stage.App.Step(0);
        await set.Call("cutscene.clear_preview");
        set.Stage.App.Step(0);
        Same(Authored, set.Drawn);
        Assert.Equal(new CameraShown(), set.World.Get<CameraShown>(set.Stage.Find("eye")) with { Cut = 0 });
        Assert.Empty(set.Stage.Voices);
        Assert.Equal("", set.Stage.Told);
        Assert.Equal(hash, WorldHasher.Compute(set.World).Hash);
    }

    [Fact]
    public async Task ASecondThatStandsStillIsNoChange()
    {
        await using var set = await StartAsync();
        string Changed(uint since) => string.Join(" ", set.World.Archetypes.SelectMany(a => a.Chunks.SelectMany(c =>
            a.Components.Where((_, slot) => slot < c.Ticks.Length && unchecked((int)(c.Ticks[slot] - since)) > 0).Select(static component => component.Id))));
        await set.Preview(3.5);
        set.Stage.App.Step(0);
        // The Camera has got its CameraShown in that one, which is a change of its own.
        set.Stage.App.Step(0);
        var (tick, revision) = (set.World.Tick, set.World.Revision);
        for (var i = 0; i < 5; i++) set.Stage.App.Step(0);
        Assert.Equal(("", revision), (Changed(tick), set.World.Revision));

        tick = set.World.Tick;
        await set.Preview(3.75);
        set.Stage.App.Step(0);
        Assert.NotEqual("", Changed(tick));
        Assert.NotEqual(revision, set.World.Revision);
    }

    [Fact]
    public async Task WhatIsEditedMeanwhileIsKept()
    {
        await using var set = await StartAsync();
        await set.Preview(2.0);
        set.Stage.App.Step(0);
        var (lamp, guard) = (set.Stage.Find("lamp"), set.Stage.Find("guard"));
        set.World.Set(lamp, new Lamp { Power = 6f });
        set.World.Set(guard, new Transform(new(8f, 8f, 8f)) with { Scale = new(2f) });
        set.World.Set(set.Stage.Find("door"), new Transform(new(0f, 0f, 30f)));
        set.Stage.App.Step(0);
        Assert.Equal((4f, new Vector3(0f, 0f, 30f), new Vector3(0f, 0f, 30f)), (set.Drawn.Power, set.Drawn.Guard, set.Drawn.GuardSeen));
        Assert.Equal((6f, new Vector3(8f), new Vector3(2f)), (set.World.Get<Lamp>(lamp).Power, set.World.Get<Transform>(guard).Translation, set.World.Get<Transform>(guard).Scale));

        await set.Call("cutscene.clear_preview");
        set.Stage.App.Step(0);
        Assert.Equal((6f, new Vector3(8f), new Vector3(8f)), (set.Drawn.Power, set.Drawn.Guard, set.Drawn.GuardSeen));
    }

    [Fact]
    public async Task AnotherTextOfTheFileIsInThePictureAtOnce()
    {
        await using var set = await StartAsync();
        await set.Preview(2.0);
        set.Stage.App.Step(0);
        Assert.Equal(4f, set.Drawn.Power);
        await set.Stage.RewriteAsync(Text.Replace("values = [0.0, 8.0]", "values = [0.0, 2.0]"));
        set.Stage.App.Step(0);
        Assert.Equal(1f, set.Drawn.Power);
        Assert.Equal(5f, set.World.Get<Lamp>(set.Stage.Find("lamp")).Power);
    }

    [Fact]
    public async Task EveryMethodGivesOneAnswerForEveryFormOfANumber()
    {
        int alarm;
        await using (var set = await StartAsync()) alarm = (int)set.Stage.Alarm.Raw;
        await ParamForms.AssertOneAnswerAsync(async () => (await StartAsync()).Stage.App, new Dictionary<string, JsonObject>
        {
            ["cutscene.preview"] = new() { ["entity"] = alarm, ["time"] = 2 },
            ["cutscene.state"] = new() { ["entity"] = alarm },
        }, "cutscene");
    }

    [Fact]
    public async Task APictureThatFailsLeavesNothingBehind()
    {
        await using var set = await StartAsync();
        var hash = WorldHasher.Compute(set.World).Hash;
        await set.Preview(2.0);
        set.FailsIn = "picture";
        Assert.Throws<InvalidOperationException>(() => set.Stage.App.Step(0));
        Assert.Equal(4f, set.Drawn.Power);
        Assert.Equal(hash, WorldHasher.Compute(set.World).Hash);
        Assert.Throws<InvalidOperationException>(() => set.Stage.App.Redraw());
        Assert.Equal(hash, WorldHasher.Compute(set.World).Hash);

        // What is edited after a Step that came only halfway is not lost to what that one had lent.
        await set.Preview(1.5);
        set.FailsIn = "pose";
        Assert.Throws<InvalidOperationException>(() => set.Stage.App.Step(0));
        Assert.Equal(hash, WorldHasher.Compute(set.World).Hash);
        set.World.Set(set.Stage.Find("bone"), new Transform(new(0f, 2f, 0f)));
        set.FailsIn = "";
        set.Stage.App.Step(0);
        Assert.Equal(new Vector3(0f, 2f, 0f), set.World.Get<Transform>(set.Stage.Find("bone")).Translation);
        set.World.Set(set.Stage.Find("bone"), new Transform(Authored.Bone));
        set.World.Despawn(set.Stage.Alarm);
        set.Stage.App.Step(0);
        Same(Authored, set.Drawn);
    }

    [Fact]
    public async Task ACutsceneThatSaysItPlaysDoesNotInEditMode()
    {
        await using var set = await StartAsync();
        set.World.Set(set.Stage.Alarm, set.Stage.Now with { State = CutsceneState.Playing, Time = 2f });
        set.Stage.App.Step(0.5);
        Same(Authored, set.Drawn);
        Assert.Equal(2f, set.Stage.Now.Time);
    }

    [Fact]
    public async Task ItTellsWhatIsOnAndWhatIsWrong()
    {
        await using var set = await StartAsync();
        async Task<string> State() => ((JsonArray)(await set.Call("cutscene.state", ("entity", "alarm")))!["updates"]!)[0]!.ToJsonString();
        Assert.Equal("""{"state":"stopped","preview":false,"time":0,"duration":5,"shot":null,"clips":[],"sounds":[],"texts":[],"problem":null,"blocks":[]}""", await State());
        await set.Preview(1.25);
        Assert.Equal("""{"state":"stopped","preview":true,"time":1.25,"duration":5,"shot":0,"clips":[0],"sounds":[0],"texts":[0],"problem":null,"blocks":[]}""", await State());
        await set.Preview(99.0);
        Assert.Equal("""{"state":"stopped","preview":true,"time":5,"duration":5,"shot":1,"clips":[],"sounds":[],"texts":[],"problem":null,"blocks":[]}""", await State());
        var cursor = (await set.Call("cutscene.state", ("entity", "alarm")))!["cursor"]!.GetValue<string>();
        Assert.Empty((JsonArray)(await set.Call("cutscene.state", ("entity", "alarm"), ("since", cursor)))!["updates"]!);

        set.World.Despawn(set.Stage.Find("far"));
        Assert.Contains("nobody is called", await State());
        var error = await Assert.ThrowsAsync<IcicleError>(() => set.Preview(1.0));
        Assert.Contains("cannot be played: nobody is called \"far\"", error.Message);
        await Assert.ThrowsAsync<IcicleError>(() => set.Call("cutscene.preview", ("entity", "lamp"), ("time", 1.0)));

        await using var playing = await StartAsync(mode: AppMode.Play);
        await Assert.ThrowsAsync<IcicleError>(() => playing.Preview(1.0));
        playing.Stage.Play();
        playing.Stage.Steps(9);
        var state = ((JsonArray)(await playing.Call("cutscene.state", ("entity", "alarm")))!["updates"]!)[0]!;
        Assert.Equal(("playing", 0, 1), (state["state"]!.GetValue<string>(), state["shot"]!.GetValue<int>(), ((JsonArray)state["sounds"]!).Count));
    }

    private const string LookClip = "\"icicle.animationClip:Look.anim\"", Bell = "\"icicle.audio:Bell.wav\"";
    private const string MoreClips = $"""
        [[clips]]
        at = 1.5
        who = "guard"
        clip = {LookClip}
        [[clips]]
        at = 2.0
        who = "guard"
        clip = {LookClip}
        [[sounds]]
        """;

    [Theory]
    [InlineData("view = \"far\"", "view = \"gone\"", "nobody is called \"gone\"", "shots 0")]
    [InlineData("view = \"far\"", "view = \"door\"", "shot 1 is seen from \"door\", which has no icicle.Shot", "shots 0")]
    [InlineData("who = \"guard\"", "who = \"door\"", "clip 1 is for \"door\", and has no Animation Player, nor has anything below it", "clips 0")]
    [InlineData("mark = \"door\"", "mark = \"gone\"", "nobody is called \"gone\"", "clips 0")]
    [InlineData("mark = \"door\"", "mark = \"lamp\"", "clip 1 is for \"guard\", and its mark has no Transform", "clips 0")]
    [InlineData("length = 2.0", "from = 9.5", "clip 1 begins after the end of its Animation Clip", "clips 0")]
    [InlineData("[[sounds]]", MoreClips, "clip 3: \"guard\" plays 2 others already, and that is as many as go together", "clips 2")]
    [InlineData(LookClip, "\"icicle.animationClip:Lookout.anim\"", "\"icicle.animationClip:Lookout.anim\" could not be loaded", "clips 0")]
    [InlineData(Bell, "\"icicle.audio:Bells.wav\"", "\"icicle.audio:Bells.wav\" could not be loaded", "sounds 0")]
    [InlineData(Bell, $"{Bell}\nwho = \"gone\"", "nobody is called \"gone\"", "sounds 0")]
    [InlineData("who = \"lamp\"", "who = \"door\"", "keys 1 drive game.Lamp.power, and \"door\" has no game.Lamp", "keys 0")]
    // The guard and the lamp are both somebody who is not there.
    [InlineData("who =", "who = \"gone\" #", "nobody is called \"gone\"", "clips 0, keys 0")]
    public async Task EveryProblemNamesTheBlocksItIsIn(string good, string bad, string says, string blocks)
    {
        await using var set = await StartAsync(Text.Replace(good, bad, StringComparison.Ordinal));
        var state = ((JsonArray)(await set.Call("cutscene.state", ("entity", "alarm")))!["updates"]!)[0]!;
        Assert.Equal((says, blocks), (state["problem"]!.GetValue<string>(), string.Join(", ", ((JsonArray)state["blocks"]!).Select(static b => $"{b!["list"]} {b["index"]}"))));
    }

    [Fact]
    public async Task AProblemOfTheWholeCutsceneIsInNoBlock()
    {
        await using var set = await StartAsync();
        async Task<string> State() => ((JsonArray)(await set.Call("cutscene.state", ("entity", "alarm")))!["updates"]!)[0]!.ToJsonString();
        set.World.Set(set.Stage.Alarm, set.Stage.Now with { Camera = set.Stage.Find("lamp") });
        Assert.EndsWith("""has no icicle.Camera","blocks":[]}""", await State());
        set.World.Set(set.Stage.Alarm, new Cutscene());
        Assert.EndsWith("""it has no Asset","blocks":[]}""", await State());
    }
}
