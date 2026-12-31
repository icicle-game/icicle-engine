using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Animation.Tests;

/// <summary>What a <c>.cutscene</c> file may say.</summary>
public sealed class CutsceneDataTests
{
    /// <summary>One of everything, in the form in which the Editor writes it.</summary>
    private const string Alarm = """
        format = "icicle.cutscene@1"
        duration = 6.5
        bars = 2.35
        cast = ["thief"]

        [[shots]]
        at = 0.0
        view = "view_guard"

        [[shots]]
        at = 2.4
        view = "view_relic"
        ease = "linear"

        [[shots]]
        at = 5.0
        blend = 1.5

        [[clips]]
        at = 0.0
        who = "guard"
        clip = "icicle.animationClip:nw5a1b2c4d"
        length = 2.4
        fadeOut = 0.3

        [[clips]]
        at = 0.5
        who = "thief"
        clip = "icicle.animationClip:nw5a1b2c4d"
        from = 0.25
        speed = 2.0
        loop = true
        fadeIn = 0.0
        mark = "door"

        [[sounds]]
        at = 0.3
        sound = "icicle.audio:nw3s9d1f2g"
        who = "guard"
        bus = "voice"
        gain = 0.8
        length = 1.0
        loop = true
        fadeIn = 0.1
        fadeOut = 0.2

        [[texts]]
        at = 0.6
        length = 1.8
        speaker = "guard.name"
        text = "alarm.heard"

        [[texts]]
        at = 2.4
        length = 1.0
        text = "alarm.answer"

        [[events]]
        at = 0.5
        name = "alarm"

        [[events]]
        at = 6.5
        name = "door"
        payload = "north"
        value = 2.0

        [[keys]]
        who = "relic_glow"
        path = "icicle.Transform.scale"
        interpolation = "linear"
        times = [2.4, 3.0]
        values = [1.0, 1.0, 1.0, 2.0, 2.0, 2.0]

        [fade]
        color = [1.0, 0.5, 0.0]
        times = [0.0, 0.3]
        values = [1.0, 0.0]

        """;

    private static readonly IRegistry NoSound = App.Create(new AppOptions([AnimationPlugin.Instance])).Registry;

    private static CutsceneData Parse(string text) => CutsceneData.Parse(TomlCodec.Parse(text));

    [Fact]
    public void AFileIsWrittenAsItWasRead()
    {
        var text = Alarm.ReplaceLineEndings("\n");
        Assert.Equal(text, System.Text.Encoding.UTF8.GetString(CutsceneData.Kind.Author!(TomlCodec.Parse(text), NoSound)));
        Assert.Equal("format = \"icicle.cutscene@1\"\nduration = 2.0\n", System.Text.Encoding.UTF8.GetString(CutsceneData.Kind.Author!(new CutsceneData { Duration = 2f }.ToJson(), NoSound)));
    }

    [Fact]
    public void WhatIsLeftOutHasTheUsualValue()
    {
        var cutscene = Parse("""
            format = "icicle.cutscene@1"
            duration = 2
            [[shots]]
            at = 1
            [[clips]]
            at = 0
            who = "a"
            clip = "icicle.animationClip:nw5a1b2c4d"
            [[sounds]]
            at = 0
            sound = "icicle.audio:nw3s9d1f2g"
            [fade]
            times = [1]
            values = [1]
            """);
        Assert.Equal(new CutsceneShot(1f, View: null, Blend: 0f, Linear: false), Assert.Single(cutscene.Shots));
        Assert.Equal(new CutsceneClip(0f, "a", "icicle.animationClip:nw5a1b2c4d", null, 0f, 1f, false, 0.2f, 0.2f, null), Assert.Single(cutscene.Clips));
        Assert.Equal(new CutsceneSound(0f, "icicle.audio:nw3s9d1f2g", null, "sfx", 1f, null, false, 0f, 0f), Assert.Single(cutscene.Sounds));
        Assert.Equal(default, cutscene.Fade!.Color);
        Assert.Null(cutscene.Bars);
    }

    [Theory]
    [InlineData("duration = 6.5", "duration = 0.0", "duration must be above 0")]
    [InlineData("duration = 6.5", "", "the cutscene: needs a duration")]
    [InlineData("duration = 6.5", "duration = 6.5\nlength = 2", "the cutscene: \"length\" is not one of")]
    [InlineData("icicle.cutscene@1", "icicle.cutscene@2", "format must be \"icicle.cutscene@1\"")]
    [InlineData("bars = 2.35", "bars = 0.0", "bars must be above 0")]
    [InlineData("[\"thief\"]", "[\"thief\", \"thief\"]", "cast has \"thief\" twice")]
    [InlineData("[\"thief\"]", "[\"1\", \"2\", \"3\", \"4\", \"5\", \"6\", \"7\", \"8\", \"9\"]", "cast has 9 names, and at most 8 fit")]
    [InlineData("at = 2.4\nview", "at = -1.0\nview", "shot 2: at must be from 0 to 6.5")]
    [InlineData("at = 2.4\nview", "at = 7.0\nview", "shot 2: at must be from 0 to 6.5")]
    [InlineData("at = 2.4\nview", "at = nan\nview", "shot 2: at must be a number")]
    [InlineData("at = 2.4\nview", "view", "shot 2: needs at")]
    [InlineData("at = 2.4\nview", "at = 5.5\nview", "shot 3: at must be after that of shot 2")]
    [InlineData("ease = \"linear\"", "blend = 2.7", "shot 2: its blend is not over when shot 3 begins")]
    [InlineData("ease = \"linear\"", "ease = \"bounce\"", "shot 2: ease is smooth or linear, not \"bounce\"")]
    [InlineData("blend = 1.5", "blend = 1.6", "shot 3: its blend is not over when the cutscene is")]
    [InlineData("blend = 1.5", "blend = -1.0", "shot 3: blend must not be negative")]
    [InlineData("who = \"guard\"\nclip = \"icicle.animationClip:", "who = \"guard\"\nclip = \"icicle.mesh:", "clip 1: clip must be a reference to an icicle.animationClip, not \"icicle.mesh:nw5a1b2c4d\"")]
    [InlineData("who = \"guard\"\nclip", "clip", "clip 1: needs who")]
    [InlineData("length = 2.4", "length = 0.0", "clip 1: length must be above 0")]
    [InlineData("speed = 2.0", "speed = -1.0", "clip 2: speed must be above 0")]
    [InlineData("from = 0.25", "from = -0.25", "clip 2: from must not be negative")]
    [InlineData("loop = true\nfadeIn = 0.0", "loop = \"yes\"", "clip 2: loop must be true or false")]
    [InlineData("bus = \"voice\"", "bus = \"radio\"", "sound 1: bus is one of master, music, sfx, voice, ui, not \"radio\"")]
    [InlineData("gain = 0.8", "gain = -0.8", "sound 1: gain must not be negative")]
    [InlineData("length = 1.8", "length = 1.9", "text 2: text 1 is not over yet, and one is shown at a time")]
    [InlineData("length = 1.8\n", "", "text 1: needs a length")]
    [InlineData("text = \"alarm.heard\"", "text = \"\"", "text 1: text must be a text that is not empty")]
    [InlineData("name = \"alarm\"", "name = \"0123456789012345678901234567890123456789012345678901234567890123x\"", "event 1: name is longer than 64 bytes")]
    [InlineData("times = [2.4, 3.0]", "times = [3.0, 2.4]", "keys 1 must have finite, strictly increasing keyframe times")]
    [InlineData("times = [2.4, 3.0]", "times = [2.4, 7.0]", "keys 1: the times must be from 0 to 6.5")]
    [InlineData("times = [2.4, 3.0]", "times = [2.4, 2.5, 2.6, 2.7]", "keys 1 value count 6 is not divisible by 4")]
    [InlineData("interpolation = \"linear\"", "interpolation = \"smooth\"", "keys 1: Unknown animation interpolation \"smooth\"")]
    [InlineData("values = [1.0, 0.0]", "values = [1.0, 2.0]", "fade: a value is from 0 to 1")]
    [InlineData("values = [1.0, 0.0]", "values = [1.0]", "fade: needs one value for each time")]
    [InlineData("color = [1.0, 0.5, 0.0]", "color = [1.0]", "fade: color is three numbers")]
    public void WhatCannotBePlayedIsRefusedByTheNameOfItsBlock(string good, string bad, string says)
    {
        var text = Alarm.ReplaceLineEndings("\n");
        Assert.Contains(good, text, StringComparison.Ordinal);
        var refused = Assert.ThrowsAny<FormatException>(() => Parse(text.Replace(good, bad, StringComparison.Ordinal)));
        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFigurePlaysTwoClipsAtOnceAndNotThree()
    {
        static CutsceneData Of(params float[] begins) => new()
        {
            Duration = 10f,
            Clips = [.. begins.Select(static at => new CutsceneClip(at, "a", "icicle.animationClip:nw5a1b2c4d", Length: 2f)), new CutsceneClip(0f, "b", "icicle.animationClip:nw5a1b2c4d", Length: 9f)],
        };
        Of(0f, 1f, 2f, 3f).Check();
        Assert.Equal("clip 3: \"a\" plays 2 others already, and that is as many as go together", Assert.Throws<FormatException>(() => Of(0f, 1f, 1.5f).Check()).Message);
    }

    private static async Task<(AssetState? State, string Error, App App)> LoadAsync(string text)
    {
        var app = App.Create(new AppOptions(
            [
                AnimationPlugin.Instance, new PluginDefinition("icicle.cutscene", register: [CutsceneData.Kind]),
                new PluginDefinition("game", register: [MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["Alarm.cutscene"] = text })]),
            ]));
        await app.StartAsync();
        var handle = app.Assets.Load("icicle.cutscene:Alarm.cutscene");
        await app.Assets.SettledAsync();
        app.Step(0);
        return (app.Assets.GetState(handle), string.Join("\n", app.Log.Read().Records.Where(static r => r.Level == LogLevel.Error).Select(static r => r.Message)), app);
    }

    [Theory]
    [InlineData("icicle.Transform.scale", "game.Glow.power", "Property Path \"game.Glow.power\" names no registered Component \"game.Glow\"")]
    [InlineData("icicle.Transform.scale", "icicle.ChildOf.parent", "names a field that is not animatable")]
    [InlineData("icicle.Transform.scale", "icicle.Transform.rotation", "drives a rotation, which takes 4 numbers per keyframe, not 3")]
    public async Task KeysOnWhatTheGameCannotAnimateFailToLoad(string good, string bad, string says)
    {
        var text = Alarm.ReplaceLineEndings("\n");
        text = text[..text.IndexOf("[[sounds]]", StringComparison.Ordinal)] + text[text.IndexOf("[[texts]]", StringComparison.Ordinal)..];
        var (state, _, app) = await LoadAsync(text);
        await using (app) Assert.Equal(AssetState.Ready, state);
        (state, var error, app) = await LoadAsync(text.Replace(good, bad, StringComparison.Ordinal));
        await using (app)
        {
            Assert.Equal(AssetState.Failed, state);
            Assert.Contains(says, error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ASoundInAGameWithoutSoundFailsToLoad()
    {
        var (state, error, app) = await LoadAsync(Alarm);
        await using (app)
        {
            Assert.Equal(AssetState.Failed, state);
            Assert.Contains("sound 1: the game has no sound", error, StringComparison.Ordinal);
        }
    }
}
