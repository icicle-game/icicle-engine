using System.Text.Json.Nodes;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Inspector;
using Icicle.Editor.Viewport;

namespace Icicle.Editor.Tests;

/// <summary>What the Editor shows and lets hear of the sounds of a Scene.</summary>
public sealed class SoundEditorTests
{
    private const string Horn = "icicle.audio:sounds/horn.wav";
    private static readonly byte[] Second = Wav(seconds: 1.0);

    /// <summary>A quiet clip with one channel at 8 kHz.</summary>
    private static byte[] Wav(double seconds)
    {
        var data = new byte[(int)(8000 * seconds) * 2];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + data.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(data.Length);
        writer.Write(data);
        return stream.ToArray();
    }

    private static PluginDefinition Clips { get; } = new("test.clips", register:
        [new MemoryAssetSource("test.clips", new Dictionary<string, byte[]> { ["sounds/horn.wav"] = Second })]);

    private static JsonObject Source(AudioSourceFlags flags, double x = 0.0, double end = 8.0) => new()
    {
        ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(x, 0, 0), ["scale"] = new JsonArray(3, 3, 3) },
        ["icicle.AudioSource"] = new JsonObject { ["clip"] = Horn, ["flags"] = (uint)flags, ["refDistance"] = 2, ["maxDistance"] = end },
    };

    private static async Task<RealAppRig> ViewAsync(bool sound, params (string Id, JsonObject Components)[] entities)
    {
        var rig = sound ? new RealAppRig(AudioPlugin.Instance, Clips) : new RealAppRig();
        var panel = new ViewportPanel(new ViewportPanelOptions(
            rig.Play, rig.Selection, () => rig.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
        await rig.StartAsync();
        foreach (var (id, components) in entities) await rig.SpawnAsync(id, components);
        rig.Show((PanelIds.Viewport, panel));
        await rig.UntilAsync(() => panel.State().Viewports[0].Camera is not null);
        await rig.SettleAsync();
        return rig;
    }

    private static IEnumerable<string?> Texts(RealAppRig rig) => rig.Tree.PaintList.Select(static n => n.Node.Text?.PlainText);

    private static async Task<JsonArray> VoicesAsync(RealAppRig rig) => (await rig.Main.CallAsync("audio.status"))!["activeVoices"]!.AsArray();

    [Fact]
    public async Task ASelectedSourceWithAPlaceShowsWhereItIsLoudAndWhereItEnds()
    {
        await using var rig = await ViewAsync(true, ("horn", Source(AudioSourceFlags.Spatial, x: 10)), ("music", Source(AudioSourceFlags.Loop)));
        async Task<JsonObject[]> DrawnAsync(string id)
        {
            rig.Selection.Set([id], id);
            await rig.SettleAsync();
            var last = rig.Sent("render.debug_draw").LastOrDefault(static p => p["layer"]!.GetValue<string>() == "editor.volumes:main");
            return [.. (last?["shapes"] as JsonArray ?? []).Select(static s => s!.AsObject())];
        }

        var circles = await DrawnAsync("horn");

        // Three circles for each distance, in metres however large the Entity is.
        static double Length(JsonNode? v) => Math.Sqrt(v!.AsArray().Sum(static c => c!.GetValue<double>() * c.GetValue<double>()));
        Assert.Equal([2.0, 2.0, 2.0, 8.0, 8.0, 8.0], circles.Select(static c => Length(c["x"])));
        Assert.All(circles, static c => Assert.Equal((10.0, 0.0, 0.0), (c["center"]![0]!.GetValue<double>(), c["center"]![1]!.GetValue<double>(), c["center"]![2]!.GetValue<double>())));
        Assert.True(circles[3]["color"]![3]!.GetValue<double>() < circles[0]["color"]![3]!.GetValue<double>());

        Assert.Empty(await DrawnAsync("music"));
    }

    [Fact]
    public async Task ListeningLetsTheSceneBeHeardFromTheCameraOfTheViewportUntilItIsSwitchedOff()
    {
        await using var rig = await ViewAsync(true, ("horn", Source(AudioSourceFlags.Spatial | AudioSourceFlags.Autoplay | AudioSourceFlags.Loop, x: 2, end: 50)));
        Assert.Empty(rig.Sent("audio.listen"));
        Assert.Empty(await VoicesAsync(rig));

        rig.Click("listen");
        await rig.UntilAsync(() => rig.Sent("audio.listen").Count > 0);

        // The camera is 10 m in front of the origin and looks at it, so the horn is ahead, to the right of the middle.
        var ears = rig.Sent("audio.listen")[0];
        Assert.Equal([0.0, 0.0, 10.0], ears["position"]!.AsArray().Select(static v => Math.Round(v!.GetValue<double>(), 4)));
        Assert.Equal([0.0, 0.0, 0.0, 1.0], ears["rotation"]!.AsArray().Select(static v => Math.Round(Math.Abs(v!.GetValue<double>()), 4)));
        JsonNode? heard = null;
        for (var i = 0; heard is null && i < 200; i++)
        {
            await rig.FrameAsync();
            heard = (await VoicesAsync(rig)).SingleOrDefault()?["heard"];
        }
        Assert.True(heard!["right"]!.GetValue<double>() > heard["left"]!.GetValue<double>());
        Assert.True(rig.Registry.Get("viewport.listen")!.Checked!(rig.Registry.CreateContext(CommandSource.Protocol, false)));

        rig.Click("listen");
        await rig.UntilAsync(() => rig.Sent("audio.listen")[^1].Count == 0);
        Assert.Empty(await VoicesAsync(rig));
        var sent = rig.Sent("audio.listen").Count;
        await rig.SettleAsync();
        Assert.Equal(sent, rig.Sent("audio.listen").Count);
    }

    [Fact]
    public async Task WhileTheGamePlaysItIsHeardInstead()
    {
        await using var rig = await ViewAsync(true);
        await rig.RunAsync("viewport.listen", new JsonObject { ["on"] = true });
        await rig.UntilAsync(() => rig.Sent("audio.listen").Count > 0);

        await rig.PlayAsync();
        await rig.UntilAsync(() => rig.Sent("audio.listen")[^1].Count == 0);
        Assert.Equal("Available while not playing", rig.Reason("viewport.listen"));
        Assert.Null(rig.Tree.FindKey("listen"));

        await rig.PlayAsync();
        await rig.UntilAsync(() => rig.Sent("audio.listen")[^1].Count == 2);
        Assert.Empty(rig.Sent("audio.listen", "play"));
    }

    [Fact]
    public async Task AProjectWithoutSoundHasNoButtonForIt()
    {
        await using var rig = await ViewAsync(false);
        Assert.NotNull(rig.Tree.FindKey("cells"));
        Assert.Null(rig.Tree.FindKey("listen"));
        Assert.Equal("Requires audio in this project", rig.Reason("viewport.listen"));
    }

    private static async Task<(RealAppRig Rig, Action<string?> Inspect)> InspectAsync()
    {
        var rig = new RealAppRig(AudioPlugin.Instance, Clips);
        string? asset = null;
        InspectorPanel panel = null!;
        panel = new InspectorPanel(new InspectorPanelOptions(
            rig.Main, rig.Assets, () => rig.Play.Shown, () => rig.Selection.Current, () => asset,
            new EditorFields(new FieldsOptions(() => panel.Invalidate(), () => rig.Surface)), rig.Menus, () => rig.Surface, () => { }, () => rig.Now));
        await rig.StartAsync();
        await rig.SpawnAsync("horn", Source(AudioSourceFlags.Spatial));
        rig.Show((PanelIds.Inspector, panel));
        return (rig, path => asset = path);
    }

    [Fact]
    public async Task TheClipOfASourceIsPlayedAndStoppedFromItsField()
    {
        var (rig, _) = await InspectAsync();
        await using var __ = rig;
        rig.Selection.Set(["horn"], "horn");
        await rig.UntilAsync(() => rig.Tree.FindKey("play") is not null);

        rig.Click("play");
        await rig.UntilAsync(() => rig.Tree.FindKey("stop") is not null);
        var clip = (await rig.ComponentAsync("horn", "icicle.AudioSource"))!["clip"]!.GetValue<string>();
        Assert.Equal(clip, Assert.Single(rig.Sent("audio.play"))["clip"]!.GetValue<string>());
        Assert.Equal(clip, Assert.Single(await VoicesAsync(rig))!["clip"]!.GetValue<string>());

        rig.Click("stop");
        await rig.UntilAsync(() => rig.Sent("audio.stop").Count == 1 && rig.Tree.FindKey("play") is not null);
        Assert.Empty(await VoicesAsync(rig));
    }

    [Fact]
    public async Task ASoundFileSaysHowLongItIsAndIsPlayedToItsEndOrUntilAnotherThingIsShown()
    {
        var (rig, inspect) = await InspectAsync();
        await using var __ = rig;
        inspect("sounds/horn.wav");
        await rig.UntilAsync(() => Texts(rig).Contains("00:01.0 · 8 kHz · Mono"));

        rig.Click("play");
        await rig.UntilAsync(() => rig.Tree.FindKey("stop") is not null);
        // The clip is a second long.
        await rig.UntilAsync(() => rig.Tree.FindKey("play") is not null);
        Assert.Empty(rig.Sent("audio.stop"));

        rig.Click("play");
        await rig.UntilAsync(() => rig.Sent("audio.play").Count == 2 && rig.Tree.FindKey("stop") is not null);
        inspect(null);
        await rig.UntilAsync(() => rig.Sent("audio.stop").Count == 1);
    }
}
