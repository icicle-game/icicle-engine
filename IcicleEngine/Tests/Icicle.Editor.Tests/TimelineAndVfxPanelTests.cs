using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Vfx;
using Icicle.Particles;
using Icicle.UI;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class TimelineAndVfxPanelTests
{
    private const string Walk = "anims/walk.anim";
    private const string Model = "models/hero.gltf";
    private const string Run = $"{TimelinePanel.ClipKind}:{Model}#animation/Wave";
    private const string Sparks = "fx/sparks.vfx";
    private const string Fire = "fx/fire.vfx";

    private const string WalkText = """
        duration = 1.0

        [targetPaths]
        "0" = "Root/Hips"

        [[channels]]
        target = 0
        path = "translation"
        interpolation = "linear"
        times = [0.0, 0.5, 1.0]
        values = [0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 2.0, 0.0]
        """;

    /// <summary>The Timeline of an App whose Entity <c>hero</c>, the selected one, is a model that plays <paramref name="clips"/>.</summary>
    private static async Task<(RealAppRig Rig, TimelinePanel Panel)> ShowTimelineAsync(string walk, params string[] clips)
    {
        var rig = new RealAppRig(new Dictionary<string, string> { [Walk] = walk, [Model] = TestFiles.WavingModel });
        var panel = new TimelinePanel(new TimelineOptions(
            rig.Main, rig.Assets, rig.Play, rig.Cutscenes, rig.Menus, static () => null, () => rig.Selection.Current, () => rig.Surface, rig.Services.Toast, static () => { }, static () => { }));
        await rig.StartAsync();
        await rig.SpawnAsync("hero", new JsonObject
        {
            ["icicle.Transform"] = new JsonObject(),
            ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray([.. Enumerable.Range(0, 4).Select(i => (JsonNode)(i < clips.Length ? clips[i] : ""))]) },
            ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{Model}#scene" },
        });
        rig.Show((PanelIds.Timeline, panel));
        rig.Selection.Set(["hero"], "hero");
        return (rig, panel);
    }

    private static JsonArray Channels(RealAppRig rig, string path) => TomlParser.Parse(rig.Text(path))["channels"]!.AsArray();

    [Fact]
    public async Task AddingAPlayerInTheTimelineCanBeUndoneAndRebuildsThePanelOnTheFrameThread()
    {
        await using var rig = new RealAppRig();
        var (rebuilds, strays) = (0, 0);
        var panel = new TimelinePanel(new TimelineOptions(
            rig.Main, rig.Assets, rig.Play, rig.Cutscenes, rig.Menus, static () => null, () => rig.Selection.Current, () => rig.Surface, rig.Services.Toast,
            Rebuild: () =>
            {
                Interlocked.Increment(ref rebuilds);
                if (EditorTaskPump.Current is null) Interlocked.Increment(ref strays);
            },
            RequestFrame: static () => { }));
        await rig.StartAsync(static world => world.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init()));
        rig.Show((PanelIds.Timeline, panel));
        rig.Selection.Set(["hero"], "hero");
        await rig.UntilAsync(() => rig.Tree.FindKey("timeline.add-player") is not null);
        (rebuilds, strays) = (0, 0);

        rig.Click("timeline.add-player");
        await rig.UntilAsync(() => rig.Tree.FindKey("timeline.add-player") is null);

        Assert.True(rebuilds > 0);
        Assert.Equal(0, strays);

        Assert.NotNull(await rig.Undo.UndoAsync());
        await rig.UntilAsync(() => rig.Tree.FindKey("timeline.add-player") is not null);
    }

    [Fact]
    public void TimelineTimeAndKeysMathMatchesSpec()
    {
        var view = TimelineTime.FrameAll(2.0, 432.0);
        Assert.Equal(200.0, view.Scale, 6);
        Assert.Equal(16.0, TimelineTime.TimeToX(view, 0.0), 6);
        Assert.Equal(416.0, TimelineTime.TimeToX(view, 2.0), 6);

        var zoomed = TimelineTime.ZoomAt(view, 116.0, 2.0);
        Assert.Equal(TimelineTime.XToTime(view, 116.0), TimelineTime.XToTime(zoomed, 116.0), 6);
        Assert.Equal(0.0, TimelineTime.Snap(-0.5));
        Assert.Equal(1.0 / 30.0, TimelineTime.Snap(0.03), 6);

        var ticks = TimelineTime.RulerTicks(view, 432.0);
        Assert.NotEmpty(ticks);
        Assert.Contains(ticks, static tk => tk.Frame == 0 && tk.Major);

        // Two hours fit as well, with numbers that do not touch.
        var whole = TimelineTime.FrameAll(7200.0, 432.0);
        Assert.Equal(416.0, TimelineTime.TimeToX(whole, 7200.0), 6);
        var numbers = TimelineTime.RulerTicks(whole, 432.0).Where(static tick => tick.Major).Select(tick => TimelineTime.TimeToX(whole, tick.Frame / 30.0)).ToArray();
        Assert.InRange(numbers.Length, 3, 9);
        Assert.All(numbers.Skip(1).Zip(numbers), static pair => Assert.True(pair.First - pair.Second >= 48.0));

        var clip = new ClipData(
            Duration: 1.0,
            TargetPaths: new Dictionary<string, string> { ["0"] = "Root/Arm" },
            Channels:
            [
                new ClipChannel(0, "translation", "linear", [0.0, 0.5], [0, 0, 0, 1, 2, 3]),
                new ClipChannel(0, "scale", "cubicSpline", [0.0], [0, 0, 0, 1, 1, 1, 0, 0, 0]),
            ]);

        // Move overwrites destination key and extends clip duration when moved past end.
        var moved = TimelineKeys.MoveKeys(clip, [new KeyRef(0, 0)], 0.5);
        Assert.Single(moved.Clip.Channels[0].Times);
        Assert.Equal(0.5, moved.Clip.Channels[0].Times[0], 6);
        Assert.Equal([0.0, 0.0, 0.0], moved.Clip.Channels[0].Values.ToArray());

        var extended = TimelineKeys.MoveKeys(clip, [new KeyRef(0, 1)], 1.0);
        Assert.Equal(1.5, extended.Clip.Duration, 6);

        // Insert into cubicSpline pads flat in/out tangents.
        var inserted = TimelineKeys.InsertKeys(clip, [1], 0.5, [[2.0, 3.0, 4.0]]);
        Assert.Equal(2, inserted.Channels[1].Times.Length);
        Assert.Equal([0.0, 0.0, 0.0, 2.0, 3.0, 4.0, 0.0, 0.0, 0.0], inserted.Channels[1].Values.Skip(9).ToArray());

        // Delete removes channel when its last key is deleted.
        var deleted = TimelineKeys.DeleteKeys(clip, [new KeyRef(1, 0)]);
        Assert.Single(deleted.Channels);
    }

    [Fact]
    public void SavingAClipKeepsItsRootMotion()
    {
        var root = new JsonObject { ["target"] = 7, ["times"] = new JsonArray(0.0, 1.0), ["move"] = new JsonArray(0.0, 0.0, 0.0, 0.0, 0.0, 1.5), ["turn"] = new JsonArray(0.0, 0.0) };
        var clip = new ClipData(1.0, null, [new ClipChannel(0, "translation", "linear", [0.0, 1.0], [0, 0, 0, 1, 2, 3])], Root: root);
        var saved = TimelinePanel.EncodeClip(TimelineKeys.MoveKeys(clip, [new KeyRef(0, 1)], -0.5).Clip);
        Assert.True(JsonNode.DeepEquals(root, saved["root"]));
    }

    [Fact]
    public async Task TheTimelineShowsThePlayersClipWhileTheModelsOthersAreStillRead()
    {
        var (rig, panel) = await ShowTimelineAsync(WalkText, [$"{TimelinePanel.ClipKind}:{Walk}"]);
        await using var _ = rig;
        var file = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = ("asset.file", file.Task);

        IReadOnlyList<string> offered = [];
        rig.Services.OnQuickPick = spec =>
        {
            offered = [.. ((QuickPickSpec<JsonObject>)spec).Items.Select(i => rig.Assets.PathOf(i.Id)!)];
            return (false, null);
        };
        Task OfferAsync() => rig.TryAsync("timeline.pick-clip", source: CommandSource.Button, interactive: true);

        await rig.UntilAsync(() => rig.Tree.FindKey("timeline-tracks") is not null);
        Assert.Equal(Walk, rig.Assets.PathOf(panel.State().Clip!));
        await OfferAsync();
        Assert.Equal([Walk], offered);

        file.SetResult();
        await rig.SettleAsync();
        Assert.Equal(Walk, rig.Assets.PathOf(panel.State().Clip!));
        await OfferAsync();
        Assert.Equal([Walk, $"{Model}#animation/Wave"], offered);
        // The selection's Player and Scene Instance come from one animation.find_player call.
        Assert.Equal("hero", Assert.Single(rig.Sent("animation.find_player"))["entity"]!.GetValue<string>());
        Assert.Empty(rig.Sent("world.get_components"));
    }

    [Fact]
    public async Task TheTimelineStepsThroughKeysPlaysPreviewsThePoseAndAddsAKey()
    {
        var (rig, panel) = await ShowTimelineAsync(WalkText, [$"{TimelinePanel.ClipKind}:{Walk}"]);
        await using var _ = rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("timeline-tracks") is not null && rig.Offers("timeline.add-key"));

        await rig.RunAsync("timeline.next-key");
        Assert.Equal(0.5, panel.State().Time, 6);
        await rig.RunAsync("timeline.previous-key");
        Assert.Equal(0.0, panel.State().Time, 6);
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 0.25 });
        Assert.Equal(0.25, panel.State().Time, 6);
        Assert.False((await rig.TryAsync("timeline.seek", new JsonObject { ["time"] = -1.0 })).Ok);

        await rig.RunAsync("timeline.add-key");
        var walk = Assert.Single(Channels(rig, Walk))!;
        // On the nearest frame, the eighth of 30, with what the clip has there.
        Assert.Equal([0.0, 8.0 / 30.0, 0.5, 1.0], walk["times"]!.AsArray().Select(static t => Math.Round(t!.GetValue<double>() * 30.0) / 30.0));
        Assert.Equal(16.0 / 30.0, walk["values"]![4]!.GetValue<double>(), 5);

        // Playback loops past the end of the clip, and the App shows the pose.
        await rig.RunAsync("timeline.toggle-playback");
        Assert.True(panel.State().Playing);
        panel.Frame(default(PanelFrame) with { Dt = 0.9 });
        Assert.True(panel.State() is { Playing: true, Time: >= 0.0 and < 1.0 });
        await rig.RunAsync("timeline.toggle-loop");
        Assert.False(panel.State().Loop);
        await rig.UntilAsync(() => rig.Sent("animation.preview").Count > 0);
        Assert.Equal("Invalid timeline time: -1.", Assert.Single(rig.Toasts).Detail);
    }

    [Fact]
    public async Task TheTracksLeaveTheKeysThatMoveThePlayheadToTheShortcuts()
    {
        var (rig, _) = await ShowTimelineAsync(WalkText, [$"{TimelinePanel.ClipKind}:{Walk}"]);
        await using var __ = rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("track-0") is not null);
        var chords = new List<string>();
        rig.Surface!.KeyRouting = new UiKeyRouting(Panel: (chord, _, _) =>
        {
            chords.Add(chord);
            return true;
        });

        rig.Click("track-0");
        foreach (var key in new[] { "ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End" }) rig.Key(key);

        Assert.Equal(["Left", "Right", "Up", "Down", "Home", "End"], chords);
    }

    [Fact]
    public async Task TheTimelineShowsAModelsKeysAndEditsACopyThatHoldsThemAll()
    {
        var (rig, panel) = await ShowTimelineAsync(WalkText, Run);
        await using var _ = rig;
        var world = rig.World();
        var hero = world.FindBySceneId("hero")!.Value;
        int Keys(int track) => rig.Tree.FindKey($"track-{track}")?.Node.Children?.FirstOrDefault(static c => c.Key == "lane")?.Children?.Count ?? 0;
        float[] Bone() => (float[])world.Get(world.Children(world.Children(hero)[0])[0], CoreComponents.Transform)!["translation"]!;

        await rig.UntilAsync(() => Keys(0) == 2 && Keys(1) == 3);
        await rig.RunAsync("timeline.seek", new() { ["time"] = 0.25 });
        await rig.UntilAsync(() => world.Children(hero).Count > 0 && Bone() is [.5f, 1f, 1.5f]);

        await rig.RunAsync("timeline.make-editable");
        var path = rig.Assets.PathOf(panel.State().Clip!)!;
        Assert.Equal("models/hero-Wave.anim", path);
        string Move() => $"{Channels(rig, path)[1]!["times"]!.ToJsonString()} {Channels(rig, path)[1]!["values"]!.ToJsonString()}";
        var bone = AnimationCodec.TargetId("Rig/Bone").ToString(CultureInfo.InvariantCulture);
        Assert.Equal(["scale", "translation"], Channels(rig, path).Select(static c => c!["path"]!.GetValue<string>()));
        Assert.All(Channels(rig, path), c => Assert.Equal(bone, c!["target"]!.ToJsonString()));
        Assert.Equal("[0,0.5,1] [0,0,0,1,2,3,4,5,6]", Move());

        // The AnimationPlayer plays the copy now, and the Timeline shows it.
        await rig.UntilAsync(() => rig.Offers("timeline.add-key"));
        Assert.Equal(path, rig.Assets.PathOf((await rig.ComponentAsync("hero", "icicle.AnimationPlayer"))!["clip"]![0]!.GetValue<string>()));
        await rig.RunAsync("timeline.seek", new() { ["time"] = 0.2 });
        await rig.RunAsync("timeline.add-key");
        Assert.Equal("[0,0.2,0.5,1] [0,0,0,0.4,0.8,1.2,1,2,3,4,5,6]", Move());
        Assert.Equal("[0,0.2,1]", Channels(rig, path)[0]!["times"]!.ToJsonString());
        await rig.UntilAsync(() => Keys(0) == 3 && Keys(1) == 4);

        await rig.DoAsync(() => rig.Undo.UndoAsync());
        Assert.Equal("[0,0.5,1] [0,0,0,1,2,3,4,5,6]", Move());
    }

    [Fact]
    public async Task MakingAModelsClipEditableAgainLeavesTheFirstCopy()
    {
        var (rig, panel) = await ShowTimelineAsync(WalkText, [Run]);
        await using var _ = rig;
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 0.25 });
        await rig.UntilAsync(() => rig.Sent("animation.preview").Count > 0);

        Assert.Equal("models/hero-Wave.anim", (await rig.RunAsync("timeline.make-editable"))!["path"]!.GetValue<string>());
        var first = rig.Text("models/hero-Wave.anim");

        await rig.RunAsync("timeline.pick-clip", new JsonObject { ["clip"] = Run });
        Assert.Single(rig.Sent("animation.clear_preview"));
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));
        Assert.Equal("models/hero-Wave-2.anim", (await rig.RunAsync("timeline.make-editable"))!["path"]!.GetValue<string>());
        Assert.Equal(first, rig.Text("models/hero-Wave.anim"));
    }

    [Fact]
    public async Task TheEditableCopyOfAClipThePlayerDoesNotPlayStaysShown()
    {
        var (rig, panel) = await ShowTimelineAsync(WalkText, [$"{TimelinePanel.ClipKind}:{Walk}"]);
        await using var _ = rig;
        await rig.UntilAsync(() => rig.Offers("timeline.pick-clip"));
        await rig.RunAsync("timeline.pick-clip", new JsonObject { ["clip"] = Run });
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));

        await rig.RunAsync("timeline.make-editable");
        await rig.SettleAsync();
        Assert.Equal("models/hero-Wave.anim", rig.Assets.PathOf(panel.State().Clip!));
        await rig.UntilAsync(() => rig.Offers("timeline.add-key"));

        // Another Entity shows its own clip, and coming back shows what the Player plays.
        await rig.SpawnAsync("other", new JsonObject { ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray($"{TimelinePanel.ClipKind}:{Walk}", "", "", "") } });
        rig.Selection.Set(["other"], "other");
        await rig.UntilAsync(() => rig.Assets.PathOf(panel.State().Clip!) == Walk);
        rig.Selection.Set(["hero"], "hero");
        await rig.SettleAsync();
        Assert.Equal(Walk, rig.Assets.PathOf(panel.State().Clip!));
    }

    [Fact]
    public async Task AssigningAClipFillsTheNextSlotAndIsOneUndoStep()
    {
        var (rig, _) = await ShowTimelineAsync(WalkText, [$"{TimelinePanel.ClipKind}:{Walk}"]);
        await using var __ = rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("timeline-tracks") is not null);
        async Task<string[]> SlotsAsync() =>
            [.. (await rig.ComponentAsync("hero", "icicle.AnimationPlayer"))!["clip"]!.AsArray().OfType<JsonNode>().Select(static c => c.GetValue<string>())];
        var before = await SlotsAsync();
        var depth = rig.Undo.Depth;

        await rig.RunAsync("timeline.assign-clip", new JsonObject { ["clip"] = Run });

        var after = await SlotsAsync();
        Assert.Equal(before, after[..1]);
        Assert.EndsWith("#animation/Wave", after[1], StringComparison.Ordinal);
        Assert.Equal(depth + 1, rig.Undo.Depth);
        Assert.NotNull(await rig.Undo.UndoAsync());
        Assert.Equal(before, await SlotsAsync());
    }

    [Fact]
    public async Task AKeyAddedInTheTimelineKeepsTheEventsOfTheClip()
    {
        const string events = """

            [[events]]
            time = 0.25
            name = "footstep"
            payload = "left"
            value = 1.5

            [[events]]
            time = 0.75
            name = "hit"
            """;
        var (rig, _) = await ShowTimelineAsync(WalkText + "\n" + events, $"{TimelinePanel.ClipKind}:{Walk}");
        await using var __ = rig;
        await rig.UntilAsync(() => rig.Offers("timeline.add-key"));
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 0.3 });

        await rig.RunAsync("timeline.add-key");

        Assert.Equal(4, Channels(rig, Walk)[0]!["times"]!.AsArray().Count);
        var kept = TomlParser.Parse(rig.Text(Walk))["events"];
        Assert.True(JsonNode.DeepEquals(TomlParser.Parse(events)["events"], kept), $"The clip holds {kept}.");
    }

    /// <summary>The VFX Graph over <paramref name="files"/>, following Entities whose Particle System has the effect named with them.</summary>
    private static async Task<(RealAppRig Rig, VfxGraphPanel Panel, CorePanelTestHarness.MemoryLayoutStore Places)> ShowVfxAsync(
        IEnumerable<(string Path, JsonObject Effect)> files, params (string Entity, string Effect)[] particles)
    {
        var rig = new RealAppRig(files.ToDictionary(static f => f.Path, static f => VfxGraphModel.ToToml(f.Effect)));
        var store = new CorePanelTestHarness.MemoryLayoutStore();
        VfxGraphPanel panel = null!;
        panel = new VfxGraphPanel(new VfxGraphOptions(
            rig.Main, rig.Assets, new EditorFields(new FieldsOptions(() => panel.Invalidate(), () => rig.Surface)), rig.Menus, () => rig.Surface,
            (id, source) => rig.Run(() => _ = rig.Registry.RunAsync(id, null, source, interactive: true)),
            rig.Services.Status, rig.Services.Toast, static () => { }, () => rig.Now, () => store,
            Selection: () => rig.Selection.Current, Play: rig.Play, AssetsDir: static () => "fx"));
        await rig.StartAsync();
        foreach (var (entity, effect) in particles)
            await rig.SpawnAsync(entity, new JsonObject { ["icicle.ParticleSystem"] = new JsonObject { ["effect"] = effect } });
        rig.Show((PanelIds.VfxGraph, panel));
        await rig.SettleAsync();
        return (rig, panel, store);
    }

    private static string? Message(RealAppRig rig) => rig.Tree.FindKey("message")?.Node.Text?.Text;

    [Fact]
    public async Task TheVfxGraphEditsNodesAndWiresOfItsFileAndUndoesThem()
    {
        var effect = new JsonObject
        {
            ["format"] = VfxAsset.FormatV1,
            ["emitters"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "main_spark",
                    ["spawn"] = new JsonObject { ["rate"] = 25.0 },
                    ["shape"] = new JsonObject { ["kind"] = "cone", ["radius"] = 0.5 },
                    ["update"] = new JsonObject
                    {
                        ["gravity"] = new JsonArray(0.0, -9.8, 0.0),
                        ["localForce"] = new JsonObject { ["kind"] = "vortex" },
                    },
                    ["render"] = new JsonObject { ["mode"] = "ribbon", ["blend"] = "additive" },
                }),
        };
        var (rig, panel, places) = await ShowVfxAsync([(Sparks, effect)]);
        await using var _ = rig;
        JsonNode? Saved(int emitter, string part, string name) =>
            VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(VfxGraphModel.ParseToml(rig.Text(Sparks)))[emitter], part, name);
        await rig.RunAsync("vfx.open", new JsonObject { ["path"] = Sparks });
        await rig.UntilAsync(() => rig.Tree.FindKey("node:0:spawn") is not null);
        Assert.Equal(Sparks, panel.State().Path);
        Assert.Equal(4, panel.State().Nodes.Length);
        // A card says its choices by name.
        await rig.RunAsync("vfx.frame-all");
        await rig.SettleAsync();
        foreach (var said in new[] { "Cone", "Ribbon · Additive" })
            Assert.Contains(rig.Tree.PaintList, n => n.Node.Text?.PlainText == said);

        await rig.RunAsync("vfx.add-node", new JsonObject { ["node"] = "collision", ["emitter"] = 0 });
        Assert.Contains("0:collision", panel.State().Nodes);
        await rig.RunAsync("vfx.add-node", new JsonObject { ["node"] = "emitter" });
        Assert.Contains("1:spawn", panel.State().Nodes);

        // The wire back would make a cycle.
        await rig.RunAsync("vfx.connect", new JsonObject { ["from"] = "0:collision.collision", ["to"] = "1:spawn.trigger" });
        Assert.NotNull(Saved(1, "spawn", "subEmitter"));
        var cycle = await rig.TryAsync("vfx.connect", new JsonObject { ["from"] = "1:forces.death", ["to"] = "0:spawn.trigger" });
        Assert.False(cycle.Ok);
        Assert.Contains("cycle", cycle.Message, StringComparison.OrdinalIgnoreCase);
        await rig.RunAsync("vfx.disconnect", new JsonObject { ["emitter"] = 1 });
        Assert.Null(Saved(1, "spawn", "subEmitter"));

        await rig.RunAsync("vfx.move-node", new JsonObject { ["node"] = "0:spawn", ["x"] = 123.4, ["y"] = 246.6 });
        Assert.Equal(new VfxVec2(123.0, 247.0), panel.GetNodePosition("0:spawn"));
        await rig.UntilAsync(() => places.Text?.Contains("123", StringComparison.Ordinal) == true);

        await rig.RunAsync("vfx.frame-all");
        await rig.SettleAsync();
        var node = rig.Tree.FindKey("node:0:spawn")!;
        rig.Pointer(PointerPhase.Down, node.X + 20.0, node.Y + 12.0);
        rig.Pointer(PointerPhase.Up, node.X + 20.0, node.Y + 12.0);
        await rig.UntilAsync(() => rig.Tree.FindKey("vfx-node") is not null);

        await rig.RunAsync("vfx.delete", new JsonObject { ["nodes"] = JsonUtil.StringArray(["1:spawn"]) });
        Assert.DoesNotContain("1:spawn", panel.State().Nodes);
        Assert.NotNull(await rig.Undo.UndoAsync());
        await rig.UntilAsync(() => panel.State().Nodes.Contains("1:spawn"));

        Assert.False((await rig.TryAsync("vfx.delete", new JsonObject { ["nodes"] = JsonUtil.StringArray(["0:shape"]) })).Ok);
    }

    [Fact]
    public async Task AnAssetFieldOfTheVfxGraphTakesAPastedPath()
    {
        var (rig, _, _) = await ShowVfxAsync([(Sparks, VfxGraphModel.DefaultDocument())]);
        await using var _ = rig;
        rig.Files.SetText("fx/dot.png", "");
        rig.Files.NotifyChanged("fx/dot.png");
        await rig.RunAsync("vfx.open", new JsonObject { ["path"] = Sparks });
        await rig.UntilAsync(() => rig.Tree.FindKey("node:0:output") is not null);
        await rig.RunAsync("vfx.move-node", new JsonObject { ["node"] = "0:output", ["x"] = 100, ["y"] = 300 });
        await rig.SettleAsync();
        var node = rig.Tree.FindKey("node:0:output")!;
        rig.Pointer(PointerPhase.Down, node.X + 20.0, node.Y + 12.0);
        rig.Pointer(PointerPhase.Up, node.X + 20.0, node.Y + 12.0);
        LaidOutUiNode? Field() => rig.Tree.PaintList.FirstOrDefault(static n => n.Id.Contains("texture", StringComparison.Ordinal) && n.Id.EndsWith("/asset", StringComparison.Ordinal));
        await rig.UntilAsync(() => Field() is not null);

        rig.Run(() =>
        {
            rig.Surface!.Copy("fx/dot.png");
            rig.Surface.Focus(Field()!.Id);
        });
        rig.Key("v", InputModifier.Control);
        await rig.UntilAsync(() => rig.Text(Sparks).Contains(rig.Assets.RefOf("icicle.texture", "fx/dot.png"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheEmptyVfxGraphOffersTheEffectsOfTheProjectAsTheyArrive()
    {
        var (rig, panel, _) = await ShowVfxAsync([]);
        await using var _ = rig;
        Assert.NotNull(rig.Tree.FindKey("vfx-empty"));

        foreach (var path in new[] { Sparks, Fire })
            await rig.Main.CallAsync("asset.write", new JsonObject { ["path"] = path, ["text"] = VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument()) });
        await rig.UntilAsync(() => rig.Tree.FindKey($"vfx-project:{Sparks}") is not null && rig.Tree.FindKey($"vfx-project:{Fire}") is not null);

        rig.Click($"vfx-project:{Sparks}");
        await rig.UntilAsync(() => panel.State().Path == Sparks);
    }

    [Fact]
    public async Task VfxGraphFollowsTheEffectOfTheActiveEntitysParticleSystem()
    {
        var (rig, panel, _) = await ShowVfxAsync(
            [(Sparks, VfxGraphModel.DefaultDocument()), (Fire, VfxGraphModel.DefaultDocument())],
            ("empty", ""), ("sparks", $"icicle.vfx:{Sparks}"), ("fire", $"icicle.vfx:{Fire}"));
        await using var _ = rig;
        var unassigned = MessageCatalog.EnUs.Get(I18nKeys.VfxNoEffectAssigned);

        rig.Selection.Set(SelectionOps.Of(["empty"]));
        await rig.UntilAsync(() => Message(rig) == unassigned);
        Assert.Null(panel.State().Path);

        rig.Selection.Set(SelectionOps.Of(["sparks"]));
        await rig.UntilAsync(() => panel.State().Path == Sparks && rig.Tree.FindKey("node:0:spawn") is not null);

        // A graph opened by hand stays, and the toolbar offers the selected Entity's own.
        await rig.RunAsync("vfx.open", new JsonObject { ["path"] = Sparks });
        rig.Selection.Set(SelectionOps.Of(["fire"]));
        await rig.UntilAsync(() => rig.Tree.FindKey("entity-effect") is not null);
        Assert.Equal(Sparks, panel.State().Path);
        rig.Click("entity-effect");
        await rig.UntilAsync(() => panel.State().Path == Fire);

        // An effect another client assigns is followed too.
        await panel.OpenedAsync();
        rig.Selection.Set(SelectionOps.Of(["empty"]));
        await rig.UntilAsync(() => Message(rig) == unassigned);
        await rig.Main.CallAsync("world.mutate_components", new JsonObject
        {
            ["entity"] = "empty",
            ["components"] = new JsonObject { ["icicle.ParticleSystem"] = new JsonObject { ["effect"] = $"icicle.vfx:{Sparks}" } },
        });
        await rig.UntilAsync(() => panel.State().Path == Sparks);
    }

    [Fact]
    public async Task ANewVfxIsAssignedToTheEntityWithoutOneAndListedAsRecent()
    {
        var (rig, panel, _) = await ShowVfxAsync([(Fire, VfxGraphModel.DefaultDocument())], ("empty", ""));
        await using var _ = rig;
        rig.Selection.Set(SelectionOps.Of(["empty"]));
        await rig.UntilAsync(() => rig.Tree.FindKey("vfx.new")?.Node.Name == MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign));
        async Task<string> EffectAsync() => (await rig.ComponentAsync("empty", "icicle.ParticleSystem"))!["effect"]!.GetValue<string>();

        Assert.Equal("fx/new-vfx.vfx", (await rig.RunAsync("vfx.new"))!["path"]!.GetValue<string>());
        Assert.Equal("fx/new-vfx.vfx", panel.State().Path);
        Assert.True(Assert.Single(rig.Sent("asset.write"))["create"]!.GetValue<bool>());
        var assigned = await EffectAsync();
        Assert.Equal("fx/new-vfx.vfx", rig.Assets.PathOf(assigned));
        await rig.UntilAsync(() => panel.State().Nodes.Length == 4);

        // The next one leaves the effect the Entity has now.
        Assert.Equal("fx/new-vfx-2.vfx", (await rig.RunAsync("vfx.new"))!["path"]!.GetValue<string>());
        Assert.Equal("fx/new-vfx-2.vfx", panel.State().Path);
        Assert.Equal(assigned, await EffectAsync());
        await rig.UntilAsync(() => panel.State().Nodes.Length == 4);

        rig.Selection.Set(SelectionOps.Empty);
        await panel.OpenedAsync();
        await rig.UntilAsync(() => rig.Tree.FindKey("vfx-recent:fx/new-vfx-2.vfx") is not null);
        Assert.NotNull(rig.Tree.FindKey("vfx-recent:fx/new-vfx.vfx"));
        Assert.Null(rig.Tree.FindKey("vfx-project:fx/new-vfx.vfx"));
        Assert.NotNull(rig.Tree.FindKey($"vfx-project:{Fire}"));
        rig.Click("vfx-recent:fx/new-vfx-2.vfx");
        await rig.UntilAsync(() => panel.State().Path == "fx/new-vfx-2.vfx");
    }

    [Fact]
    public async Task ANewVfxIsNotAssignedWhilePlaying()
    {
        var (rig, panel, _) = await ShowVfxAsync([], ("empty", ""));
        await using var __ = rig;
        await RealAppRig.SpawnAsync(rig.Game, "empty", new JsonObject { ["icicle.ParticleSystem"] = new JsonObject() });
        string? Label() => rig.Tree.FindKey("vfx.new")?.Node.Name;
        rig.Selection.Set(SelectionOps.Of(["empty"]));
        await rig.UntilAsync(() => Label() == MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign));

        await rig.PlayAsync();
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.VfxNew), Label());
        await rig.RunAsync("vfx.new");
        await rig.UntilAsync(() => panel.State().Path == "fx/new-vfx.vfx");
        foreach (var app in new[] { rig.Main, rig.Game })
        {
            var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = "empty" });
            Assert.Null(read!["components"]!["icicle.ParticleSystem"]!["effect"]);
        }
        await panel.OpenedAsync();

        await rig.PlayAsync();
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign), Label());
    }

    [Fact]
    public async Task VfxGraphCancelGesturesPutsADraggedNodeBackAndCommitsNothing()
    {
        var (rig, panel, _) = await ShowVfxAsync([(Sparks, VfxGraphModel.DefaultDocument())]);
        await using var _ = rig;
        await rig.RunAsync("vfx.open", new JsonObject { ["path"] = Sparks });
        await rig.UntilAsync(() => rig.Tree.FindKey("node:0:spawn") is not null);
        var before = panel.GetNodePosition("0:spawn");
        var node = rig.Tree.FindKey("node:0:spawn")!;
        var (x, y) = (node.X + 20.0, node.Y + 12.0);

        rig.Pointer(PointerPhase.Down, x, y);
        rig.Pointer(PointerPhase.Move, x + 80.0, y, 80.0);
        Assert.NotEqual(before, panel.GetNodePosition("0:spawn"));
        await panel.CancelGesturesAsync();
        Assert.Equal(before, panel.GetNodePosition("0:spawn"));
        rig.Pointer(PointerPhase.Up, x + 80.0, y);

        Assert.Equal(before, panel.GetNodePosition("0:spawn"));
        Assert.False(rig.Undo.CanUndo);
    }

    [Fact]
    public async Task ToolPanelsRegisterEveryCommandDescribedInEnUsCatalog()
    {
        await using var rig = new RealAppRig();
        var registry = rig.Registry;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));
        new Console.ConsolePanel(new Console.ConsoleOptions(_ => rig.Main.Cache, () => false, () => null, rig.Menus, () => { }, () => { })).Register(registry);
        new Profiler.ProfilerPanel(new Profiler.ProfilerOptions(() => rig.Main, () => { })).Register(registry);
        new TimelinePanel(new TimelineOptions(rig.Main, rig.Assets, rig.Play, rig.Cutscenes, rig.Menus, static () => null, () => rig.Selection.Current, () => null, _ => { }, () => { }, () => { })).Register(registry);
        new VfxGraphPanel(new VfxGraphOptions(rig.Main, rig.Assets, fields, rig.Menus, () => null, (_, _) => { }, _ => { }, _ => { }, () => { }, () => 0.0)).Register(registry);
        new AnimGraphPanel(new AnimGraphOptions(rig.Main, rig.Assets, fields, rig.Menus, () => null, (_, _) => { }, _ => { }, _ => { }, () => { }, () => 0.0)).Register(registry);

        var registered = registry.List().Select(static c => c.Id).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(55, registered.Length);

        var prefixes = new[] { "console.", "profiler.", "timeline.", "vfx.", "animgraph." };
        foreach (var id in registered)
            Assert.True(MessageCatalog.EnUs.TryGet("descriptions", id, out var desc) && !string.IsNullOrWhiteSpace(desc), $"Missing description for {id}");

        var described = MessageCatalog.EnUs.KeyOrder("descriptions")
            .Where(k => prefixes.Any(p => k.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(described, registered);
    }
}
