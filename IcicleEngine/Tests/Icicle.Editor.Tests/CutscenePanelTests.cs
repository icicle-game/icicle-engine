using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Cutscenes;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Timeline;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>What the Timeline and the Viewport show of a Cutscene, and what they do to it.</summary>
public sealed class CutscenePanelTests
{
    private const string Path = "cuts/alarm.cutscene";
    private const string Model = "models/hero.gltf";
    private const string Wave = $"icicle.animationClip:{Model}#animation/Wave";

    // Four seconds: two shots, a clip of one second, a text, an event and a lamp that rises.
    private const string Alarm = $$"""
        format = "icicle.cutscene@1"
        duration = 4.0

        [[shots]]
        at = 0.0
        view = "near"

        [[shots]]
        at = 2.0
        view = "far"
        blend = 0.5

        [[clips]]
        at = 1.0
        who = "hero"
        clip = "{{Wave}}"

        [[texts]]
        at = 0.5
        length = 1.0
        text = "alarm.heard"

        [[events]]
        at = 3.0
        name = "alarm"

        [[keys]]
        who = "lamp"
        path = "icicle.Transform.translation"
        interpolation = "linear"
        times = [0.0, 2.0]
        values = [0.0, 0.0, 0.0, 0.0, 3.0, 0.0]
        """;

    private sealed record Shown(RealAppRig Rig, TimelinePanel Timeline, ViewportPanel Viewport) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Rig.DisposeAsync();
        public CutsceneData File => Read(Rig.Text(Path));
        public LaidOutUiNode Node(string key) => Rig.Tree.FindKey(key) ?? throw new InvalidOperationException($"There is no \"{key}\".");
        public Task SaysAsync(string text) => Rig.UntilAsync(() => Texts().Contains(text));
        public IEnumerable<string?> Texts() => Rig.Tree.PaintList.Select(static n => n.Node.Text?.PlainText);

        /// <summary>The first node with a key in a row of the Inspector.</summary>
        public string? InRow(string row, string key) =>
            Rig.Tree.PaintList.FirstOrDefault(n => n.Id.Contains($"/{row}/", StringComparison.Ordinal) && n.Id.EndsWith($"/{key}", StringComparison.Ordinal))?.Id;

        public async Task TypeAsync(string field, string text)
        {
            var row = $"{Path}/{field}";
            Rig.Click(InRow(row, "input") ?? InRow(row, row) ?? throw new InvalidOperationException($"There is no box for \"{field}\"."));
            await Rig.FrameAsync();
            Rig.Key("a", InputModifier.Control);
            if (text.Length == 0) Rig.Key("Delete");
            else Rig.Type(text);
            Rig.Key("Enter");
            await Rig.SettleAsync();
        }

        /// <summary>Clicks a field of an Entity and picks who has <paramref name="id"/>. Gives everybody who was offered.</summary>
        public async Task<string[]> PickAsync(string row, string id)
        {
            string[] offered = [];
            Rig.Services.OnQuickPick = spec =>
            {
                var items = ((QuickPickSpec<string?>)spec).Items;
                offered = [.. items.Select(static i => i.Id)];
                return (true, items.Single(i => i.Id == id).Value);
            };
            Rig.Click(InRow(row, "entity") ?? throw new InvalidOperationException($"\"{row}\" is not for an Entity."));
            await Rig.SettleAsync();
            return offered;
        }

        public async Task DragAsync(string node, double from, double by)
        {
            var at = Node(node);
            var (x, y) = (at.X + (from < 0.0 ? at.Width + from : from), at.Y + at.Height / 2.0);
            Rig.Pointer(PointerPhase.Down, x, y);
            Rig.Pointer(PointerPhase.Move, x + by / 2.0, y, by / 2.0);
            Rig.Pointer(PointerPhase.Move, x + by, y, by / 2.0);
            Rig.Pointer(PointerPhase.Up, x + by, y);
            await Rig.SettleAsync();
        }

        /// <summary>Pixels for a second.</summary>
        public double Second => (Node("shot-1").X - Node("shot-0").X) / 2.0;
    }

    private static CutsceneData Read(string text)
    {
        // The App gives each file its Asset Id.
        return CutsceneData.Parse(TomlParser.Parse(AssetId.WithoutAssetId(text)));
    }

    private static JsonObject At(double x, double y, double z) => new() { ["translation"] = new JsonArray(x, y, z) };

    private static async Task<Shown> ShowAsync(string? file = Alarm, string? asset = $"icicle.cutscene:{Path}", string? select = "alarm", Dictionary<string, string>? more = null, string? inspected = null)
    {
        var files = new Dictionary<string, string>(more ?? []) { [Model] = TestFiles.WavingModel };
        if (file is not null) files[Path] = file;
        var rig = new RealAppRig(files, CutscenePlugin.Instance) { Window = (1600, 640) };
        rig.Faked["render.set_view_override"] = static _ => new JsonObject();
        var viewport = new ViewportPanel(new ViewportPanelOptions(
            rig.Play, rig.Selection, () => rig.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed(), Cutscenes: rig.Cutscenes));
        var timeline = new TimelinePanel(new TimelineOptions(
            rig.Main, rig.Assets, rig.Play, rig.Cutscenes, rig.Menus, viewport.FocusedCamera, () => rig.Selection.Current, () => rig.Surface, rig.Services.Toast, static () => { }, static () => { }));
        rig.Selection.RegisterCommands(rig.Registry, () => Task.FromResult<IReadOnlyList<string>>([]));
        await rig.StartAsync();
        await rig.SpawnAsync("near", new JsonObject { ["icicle.Transform"] = At(0, 1, 3), ["icicle.Shot"] = new JsonObject() });
        await rig.SpawnAsync("far", new JsonObject { ["icicle.Transform"] = At(0, 2, 9), ["icicle.Shot"] = new JsonObject() });
        await rig.SpawnAsync("lamp", new JsonObject { ["icicle.Transform"] = At(0, 0, 0) });
        await rig.SpawnAsync("hero", new JsonObject
        {
            ["icicle.Transform"] = new JsonObject(),
            ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray(Wave, "", "", "") },
            ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{Model}#scene" },
        });
        await rig.SpawnAsync("alarm", new JsonObject { ["icicle.Cutscene"] = asset is null ? [] : new JsonObject { ["asset"] = asset } });
        InspectorPanel inspector = null!;
        inspector = new InspectorPanel(new InspectorPanelOptions(
            rig.Main, rig.Assets, () => rig.Play.Shown, () => rig.Selection.Current, () => inspected,
            new EditorFields(new FieldsOptions(() => inspector.Invalidate(), () => rig.Surface)), rig.Menus, () => rig.Surface, static () => { }, () => rig.Now, Cutscenes: rig.Cutscenes));
        rig.Show((PanelIds.Viewport, viewport), (PanelIds.Timeline, timeline), (PanelIds.Inspector, inspector));
        if (select is not null) rig.Selection.Set([select], select);
        await rig.SettleAsync();
        return new Shown(rig, timeline, viewport);
    }

    [Fact]
    public async Task ACutsceneShowsWhoDoesWhatUnderTheRulerAndScrubbingShowsItInTheScene()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("clip-0") is { Width: > 0 });

        string[] names = ["Shots", "hero", "Clips", "lamp", "Position", "Text", "Events", "near", "far", "Wave", "alarm.heard", "alarm"];
        foreach (var name in names) Assert.Contains(name, shown.Texts());
        Assert.DoesNotContain("Sounds", shown.Texts());
        // The clip takes the second that its file says.
        await rig.UntilAsync(() => Math.Abs(shown.Node("clip-0").Width + 1.0 - shown.Second) < 1.5);
        Assert.Empty(rig.Sent("cutscene.preview"));

        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 2.5 });
        await rig.UntilAsync(() => rig.Cutscenes.IsPreviewed);
        Assert.Equal(2.5, rig.Sent("cutscene.preview")[^1]["time"]!.GetValue<double>());
        await rig.UntilAsync(() => rig.Cutscenes.Shot == 1);

        await rig.RunAsync("timeline.stop");
        await rig.SettleAsync();
        Assert.Single(rig.Sent("cutscene.clear_preview"));
        Assert.False(rig.Cutscenes.IsPreviewed);
        Assert.False(rig.Offers("timeline.stop"));
    }

    [Fact]
    public async Task ThePreviewEndsWithWhatShowsIt()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        async Task EndsAsync(Func<Task> what)
        {
            await rig.UntilAsync(() => rig.Offers("timeline.look-through"));
            var ended = rig.Sent("cutscene.clear_preview").Count;
            await rig.RunAsync("timeline.look-through");
            await rig.UntilAsync(() => rig.Cutscenes is { IsPreviewed: true, Through: true });
            await what();
            await rig.UntilAsync(() => rig.Cutscenes is { IsPreviewed: false, Through: false });
            await rig.SettleAsync();
            Assert.Equal(ended + 1, rig.Sent("cutscene.clear_preview").Count);
        }

        await EndsAsync(() =>
        {
            rig.Shown = false;
            return Task.CompletedTask;
        });
        rig.Shown = true;
        await EndsAsync(rig.PlayAsync);
        await rig.PlayAsync();
        await rig.UntilAsync(() => !rig.Play.Playing);
        await EndsAsync(() =>
        {
            rig.Selection.Set(["hero"], "hero");
            return Task.CompletedTask;
        });
        // The figure has clips of its own, which the Timeline shows as ever.
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));
        rig.Selection.Set(["alarm"], "alarm");
        await EndsAsync(() => rig.Main.CallAsync("world.apply", new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["op"] = "despawn", ["entity"] = "alarm" }) }));
        Assert.False(rig.Cutscenes.IsOpen);
    }

    [Fact]
    public async Task APreviewThatIsStoppedWhileItsAnswerIsOnTheWayStaysOver()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Offers("timeline.look-through"));
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 1.0 });
        await rig.UntilAsync(() => rig.Cutscenes.IsPreviewed);
        var comes = new TaskCompletionSource();
        rig.Hold = ("cutscene.preview", comes.Task);
        var asked = rig.Sent("cutscene.preview").Count;
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 2.0 });
        await rig.UntilAsync(() => rig.Sent("cutscene.preview").Count > asked);
        await rig.RunAsync("timeline.stop");
        comes.SetResult();
        await rig.UntilAsync(() => rig.Late.Count > 0);
        for (var i = 0; i < 5; i++) await rig.FrameAsync();
        Assert.False(rig.Cutscenes.IsPreviewed);
    }

    /// <summary>Two rooms may stand in one Scene, and each plays the Cutscene with who is in it.</summary>
    [Fact]
    public async Task InASceneInstanceTheNamesAreOfThoseBesideWhoPlaysIt()
    {
        await using var shown = await ShowAsync(more: new()
        {
            ["room.scene"] = $$"""
                format = "icicle.scene@1"

                [components]
                "icicle.Cutscene" = 1
                "icicle.Shot" = 1
                "icicle.Transform" = 1

                [[entities]]
                id = "bell"
                [entities.components."icicle.Cutscene"]
                asset = "icicle.cutscene:{{Path}}"

                [[entities]]
                id = "near"
                [entities.components."icicle.Transform"]
                [entities.components."icicle.Shot"]
                """,
        });
        var rig = shown.Rig;
        await rig.SpawnAsync("room", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.SceneInstance"] = new JsonObject { ["scene"] = "icicle.scene:room.scene" } });
        await rig.UntilAsync(() => rig.Main.LastIndex?.EntityOf("room/near") is not null);
        rig.Selection.Set(["room/bell"], "room/bell");
        await rig.UntilAsync(() => rig.Cutscenes.Player == "room/bell" && rig.Cutscenes.Find("near") is not null);

        var index = rig.Main.LastIndex!;
        Assert.Equal(index.EntityOf("room/near"), rig.Cutscenes.Find("near"));
        // Who is not beside it is looked for in the whole Scene.
        Assert.Equal(index.EntityOf("far"), rig.Cutscenes.Find("far"));
        Assert.Equal("near", rig.Cutscenes.NameOf("room/near"));
        Assert.Equal(1, rig.Cutscenes.Names(CutsceneSession.ShotComponent).Count(static name => name == "near"));
        // Somebody who can be looked from since now is offered too.
        Assert.DoesNotContain("lamp", rig.Cutscenes.Names(CutsceneSession.ShotComponent));
        await rig.Main.CallAsync("world.apply", new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["entity"] = "lamp", ["components"] = new JsonObject { ["icicle.Shot"] = new JsonObject() } }) });
        await rig.UntilAsync(() => rig.Cutscenes.Names(CutsceneSession.ShotComponent).Contains("lamp"));
    }

    [Fact]
    public async Task LookingThroughAShotGivesTheOwnViewBackAsItWas()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        JsonNode? Override() => rig.Sent("render.set_view_override").LastOrDefault(static sent => sent["window"]!.GetValue<string>() == "main")?["override"];
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(1, 2, 3), ["rotation"] = new JsonArray(0, 0, 0, 1) });
        await rig.UntilAsync(() => Override() is not null);
        var own = Override()!.DeepClone();

        await rig.RunAsync("timeline.look-through");
        await rig.UntilAsync(() => Override() is null);
        await rig.RunAsync("timeline.look-through");
        await rig.UntilAsync(() => Override() is not null);
        Assert.True(JsonNode.DeepEquals(own, Override()));

        // Whoever moves the own camera is done with looking through the shot.
        await rig.RunAsync("timeline.look-through");
        await rig.UntilAsync(() => Override() is null);
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(1, 2, 4), ["rotation"] = new JsonArray(0, 0, 0, 1) });
        await rig.UntilAsync(() => Override() is not null);
        Assert.False(rig.Cutscenes.Through);
    }

    [Fact]
    public async Task ShotsAreOutlinedInTheViewportOnlyWhileTheirCutsceneIsLookedAt()
    {
        await using var shown = await ShowAsync(select: null);
        var rig = shown.Rig;
        int Lines() => (rig.Sent("render.debug_draw").LastOrDefault(static sent => sent["layer"]!.GetValue<string>() == "editor.volumes:main")?["shapes"] as JsonArray)?.Count ?? 0;
        Assert.Equal(0, Lines());
        rig.Selection.Set(["alarm"], "alarm");
        // Each of the two is a picture, its four edges in two lines, and which side is up.
        await rig.UntilAsync(() => Lines() == 8);
        // The picture is in front of the place that it is seen from.
        double[] PictureOf(int shot) => [.. rig.Sent("render.debug_draw").Last(static sent => sent["layer"]!.GetValue<string>() == "editor.volumes:main")["shapes"]![shot * 4]!["points"]!.AsArray()
            .Aggregate(new double[3], static (sum, point) => [.. sum.Select((of, axis) => of + point![axis]!.GetValue<double>() / 4.0)]).Select(static of => Math.Round(of, 4))];
        Assert.Equal([0.0, 1.0, 2.4], PictureOf(0));
        // Of one that looks at somebody it is on the way there.
        await rig.Main.CallAsync("world.apply", new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["op"] = "mutate", ["entity"] = "near", ["components"] = new JsonObject { ["icicle.Shot"] = new JsonObject { ["lookAt"] = "far", ["lookOffset"] = new JsonArray(0, -1, 0) } } }) });
        await rig.UntilAsync(() => PictureOf(0) is [0.0, 1.0, 3.6]);
        rig.Selection.Set(["hero"], "hero");
        await rig.UntilAsync(() => !rig.Cutscenes.IsOpen);
        await rig.UntilAsync(() => rig.Sent("render.clear_debug_draw").Any(static sent => sent["layer"]?.GetValue<string>() == "editor.volumes:main") || Lines() == 0);
    }

    [Fact]
    public async Task TheShotsOfTheSceneAreNotDrawnInTheGame()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        bool Outlines(string app, string window) => rig.Sent("render.debug_draw", app).Any(sent => sent["layer"]!.GetValue<string>() == $"editor.volumes:{window}" && sent["shapes"]!.AsArray().Count > 0);
        await rig.UntilAsync(() => Outlines("main", "main"));
        var read = new TaskCompletionSource();
        rig.Hold = ("volume.list", read.Task);
        await rig.PlayAsync();
        Assert.False(Outlines("play", ViewportPanel.PlayWindow));
        rig.Hold = null;
        read.SetResult();
        await rig.SettleAsync();
        Assert.False(Outlines("play", ViewportPanel.PlayWindow));
    }

    [Fact]
    public async Task WhatIsSelectedToBePutInItsPlaceLeavesTheCutsceneOpen()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Offers("timeline.add-shot"));
        rig.Selection.Set(["near"], "near");
        await rig.SettleAsync();
        Assert.True(rig.Offers("timeline.add-shot"));
        rig.Selection.Set([]);
        await rig.SettleAsync();
        Assert.True(rig.Offers("timeline.add-shot"));

        // A press on a block shows its fields again.
        rig.Click("shot-1");
        await rig.UntilAsync(() => rig.Selection.ActiveEntity == "alarm");
        Assert.Equal(new CutscenePart(CutsceneList.Shots, 1), Assert.Single(rig.Cutscenes.Selected));
    }

    [Fact]
    public async Task DraggingABlockOrItsEdgeIsOneStepThatUndoTakesBack()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("text-0") is { Width: > 40 });
        var second = shown.Second;

        await shown.DragAsync("text-0", from: 20.0, by: second);
        await rig.UntilAsync(() => shown.File.Texts[0].At == 1.5f);
        Assert.Equal(1f, shown.File.Texts[0].Length);
        Assert.NotNull(await rig.Undo.UndoAsync());
        await rig.UntilAsync(() => shown.File.Texts[0].At == 0.5f);

        await shown.DragAsync("text-0", from: -2.0, by: second);
        await rig.UntilAsync(() => shown.File.Texts[0].Length == 2f);
        Assert.Equal(0.5f, shown.File.Texts[0].At);

        // The end of the last shot is that of the Cutscene.
        await shown.DragAsync("shot-1", from: -2.0, by: -second / 2.0);
        await rig.UntilAsync(() => shown.File.Duration == 3.5f);
    }

    [Fact]
    public async Task AShortBlockCanStillBeTakenByItsMiddle()
    {
        await using var shown = await ShowAsync(Alarm.Replace("length = 1.0", "length = 0.1"));
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("text-0") is { Width: > 0 });
        Assert.InRange(shown.Node("text-0").Width, 6.0, 16.0);
        await shown.DragAsync("text-0", from: shown.Node("text-0").Width * 0.35, by: shown.Second);
        await rig.UntilAsync(() => shown.File.Texts[0].At == 1.5f);
        Assert.Equal(0.1f, shown.File.Texts[0].Length);
    }

    [Fact]
    public async Task AnyPartCanBeAddedWhereThePlayheadIsAndDeletedAndCopied()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        async Task<CutsceneData> RunAsync(string command, JsonObject? args = null)
        {
            await rig.UntilAsync(() => rig.Reason(command) is null);
            await rig.RunAsync(command, args);
            await rig.SettleAsync();
            return shown.File;
        }
        await RunAsync("timeline.seek", new JsonObject { ["time"] = 3.0 });

        Assert.Equal((3f, null), (await RunAsync("timeline.add-shot")).Shots[2] is var shot ? (shot.At, shot.View) : default);
        // A second one from the same moment on comes after it.
        Assert.Equal((5f, "near", 7f), (await RunAsync("timeline.add-shot", new JsonObject { ["view"] = "near" })) is var more ? (more.Shots[3].At, more.Shots[3].View, more.Duration) : default);
        Assert.Equal((3f, "hero"), (await RunAsync("timeline.add-clip", new JsonObject { ["who"] = "hero", ["clip"] = Wave })).Clips[1] is var clip ? (clip.At, clip.Who) : default);
        Assert.Equal((3f, 2f, "gone"), (await RunAsync("timeline.add-text", new JsonObject { ["text"] = "gone" })).Texts[1] is var text ? (text.At, text.Length, text.Text) : default);
        Assert.Equal((3f, "bell"), (await RunAsync("timeline.add-event", new JsonObject { ["name"] = "bell" })).Events[1] is var bell ? (bell.At, bell.Name) : default);
        var fade = (await RunAsync("timeline.add-fade")).Fade!;
        Assert.Equal([3f, 3.5f, 4f], fade.Times);
        Assert.False(rig.Offers("timeline.add-fade"));

        // Keys begin with what the field is in the Scene.
        var keys = (await RunAsync("timeline.add-keys", new JsonObject { ["who"] = "far", ["path"] = "icicle.Transform.translation" })).Keys[1];
        Assert.Equal([0f, 2f, 9f], keys.Values);
        Assert.Equal("Invalid params: \"path\" names no field of \"far\" that can have keys: \"icicle.Transform.nothing\".",
            (await rig.TryAsync("timeline.add-keys", new JsonObject { ["who"] = "far", ["path"] = "icicle.Transform.nothing" })).Message);

        Assert.Equal(new CutscenePart(CutsceneList.Keys, 1), Assert.Single(rig.Cutscenes.Selected));
        Assert.Single((await RunAsync("timeline.delete")).Keys);
        rig.Click("event-1-0");
        Assert.Equal(["alarm", "bell", "bell"], (await RunAsync("timeline.duplicate")).Events.Select(static e => e.Name));
        for (var steps = 9; steps > 0; steps--) Assert.NotNull(await rig.Undo.UndoAsync());
        // The App writes the clip by its Asset Id, so that is not what it was.
        static string WithoutClips(CutsceneData cutscene) => (cutscene with { Clips = [] }).ToJson().ToJsonString();
        Assert.Equal(WithoutClips(Read(Alarm)), WithoutClips(shown.File));
        Assert.Single(shown.File.Clips);
    }

    [Fact]
    public async Task ANewShotLooksAsTheViewportDoes()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(1, 2, 3), ["rotation"] = new JsonArray(0, 1, 0, 0) });
        await rig.RunAsync("timeline.add-shot", new JsonObject { ["new"] = true, ["at"] = 1.0 });
        await rig.SettleAsync();
        Assert.Equal("shot", shown.File.Shots[1].View);
        var place = await rig.ComponentAsync("shot", "icicle.Transform");
        Assert.Equal([1.0, 2.0, 3.0], place!["translation"]!.AsArray().Select(static n => Math.Round(n!.GetValue<double>(), 4)));
        Assert.Equal(1.0, Math.Abs(place["rotation"]![1]!.GetValue<double>()), 0.01);

        // One step takes both back, the shot and who it is.
        Assert.NotNull(await rig.Undo.UndoAsync());
        await rig.SettleAsync();
        Assert.Equal(2, shown.File.Shots.Count);
        Assert.Null((await rig.Main.CurrentAsync()).EntityOf("shot"));
    }

    [Fact]
    public async Task AnEntityGoesWhereTheViewportLooksFromAlsoInsideAnother()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.SpawnAsync("crane", new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(10, 0, 0), ["scale"] = new JsonArray(2, 2, 2) } });
        await rig.SpawnAsync("cam", new JsonObject { ["icicle.Transform"] = new JsonObject { ["scale"] = new JsonArray(3, 3, 3) } }, parent: "crane");
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(4, 6, 8), ["rotation"] = new JsonArray(0, 0, 0, 1) });
        rig.Selection.Set(["cam"], "cam");
        await rig.UntilAsync(() => rig.Offers("entity.move-to-view"));
        await rig.RunAsync("entity.move-to-view");
        async Task<double[]> ReadAsync(string field) => [.. (await rig.ComponentAsync("cam", "icicle.Transform"))![field]!.AsArray().Select(static n => Math.Round(n!.GetValue<double>(), 4))];
        // Half of what lies between, for the crane doubles it.
        var (at, scale) = (await ReadAsync("translation"), await ReadAsync("scale"));
        Assert.Equal([-3.0, 3.0, 4.0], at);
        Assert.Equal([3.0, 3.0, 3.0], scale);
        Assert.NotNull(await rig.Undo.UndoAsync());
        at = await ReadAsync("translation");
        Assert.Equal([0.0, 0.0, 0.0], at);

        rig.Selection.Set(["alarm"], "alarm");
        await rig.UntilAsync(() => !rig.Offers("entity.move-to-view"));
    }

    [Fact]
    public async Task ANameThatNobodyHasIsAProblemOfItsBlock()
    {
        await using var shown = await ShowAsync(Alarm.Replace("view = \"far\"", "view = \"nowhere\"").Replace("who = \"lamp\"", "who = \"ghost\""));
        var rig = shown.Rig;
        var cutscenes = rig.Cutscenes;
        await rig.UntilAsync(() => cutscenes.Problem is not null && cutscenes.Data is not null);
        string? ProblemOf(CutsceneList list, int index) => cutscenes.ProblemOf(MessageCatalog.EnUs, new(list, index));

        // The App tells of the first one that it finds, and the Editor of the others.
        Assert.Equal("nobody is called \"nowhere\"", cutscenes.Problem);
        Assert.Equal("nobody is called \"nowhere\"", ProblemOf(CutsceneList.Shots, 1));
        Assert.Equal("Nobody is called “ghost”.", ProblemOf(CutsceneList.Keys, 0));
        Assert.Null(ProblemOf(CutsceneList.Shots, 0));
        Assert.Null(ProblemOf(CutsceneList.Clips, 0));
        Assert.Contains("nobody is called \"nowhere\"", shown.Texts());
        Assert.False(rig.Offers("timeline.look-through"));

        await rig.SpawnAsync("nowhere", new JsonObject { ["icicle.Transform"] = At(0, 0, 0) });
        // Somebody has the name now, but cannot be looked from.
        await rig.UntilAsync(() => ProblemOf(CutsceneList.Shots, 1) == "shot 2 is seen from \"nowhere\", which has no icicle.Shot" || cutscenes.Problem == "nobody is called \"ghost\"");
    }

    [Theory]
    // A clip whose name begins as that of another.
    [InlineData("[[texts]]", $"[[clips]]\nat = 2.5\nwho = \"hero\"\nclip = \"{Wave}Back\"\n\n[[texts]]", CutsceneList.Clips)]
    // Somebody who is called as a block is.
    [InlineData("view = \"far\"", "view = \"clip 1\"", CutsceneList.Shots)]
    public async Task AProblemIsOnlyOfTheBlockThatHasIt(string good, string bad, CutsceneList list)
    {
        await using var shown = await ShowAsync(Alarm.Replace(good, bad));
        var cutscenes = shown.Rig.Cutscenes;
        await shown.Rig.UntilAsync(() => cutscenes.Problem is not null && cutscenes.Data is not null);
        Assert.Equal(cutscenes.Problem, cutscenes.ProblemOf(MessageCatalog.EnUs, new(list, 1)));
        Assert.Null(cutscenes.ProblemOf(MessageCatalog.EnUs, new(CutsceneList.Clips, 0)));
    }

    [Fact]
    public async Task AFileThatCannotBeReadSaysWhyAndIsLeftAlone()
    {
        const string wrong = "format = \"icicle.cutscene@1\"\nduration = -1.0\n";
        await using var shown = await ShowAsync(wrong);
        await shown.SaysAsync("duration must be above 0");
        foreach (var command in new[] { "timeline.add-shot", "timeline.add-key", "timeline.delete", "timeline.duplicate", "timeline.look-through" }) Assert.False(shown.Rig.Offers(command));
        Assert.EndsWith(wrong, shown.Rig.Text(Path));
    }

    [Fact]
    public async Task WhatStandsAtTheRightEdgeIsNotCutOff()
    {
        // The end is at 120 frames, so the ruler has a number there, and something happens there.
        await using var shown = await ShowAsync(Alarm.Replace("at = 3.0", "at = 4.0"));
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("label-120") is { Width: > 0.0 });
        var (ruler, number) = (shown.Node("timeline-ruler"), shown.Node("label-120"));
        Assert.InRange(number.X + number.Width, shown.Node("tick-120").X, ruler.X + ruler.Width);
        // Not even one letter of its name would fit.
        Assert.NotNull(rig.Tree.FindKey("event-0-0"));
        Assert.Null(rig.Tree.FindKey("event-0-0-label"));

        // With numbers this long there is no room for the last one beside the one before.
        await using var hours = await ShowAsync(Alarm.Replace("duration = 4.0", "duration = 7200.0"));
        await hours.Rig.UntilAsync(() => hours.Rig.Tree.FindKey("tick-216000") is not null);
        var numbers = hours.Rig.Tree.PaintList.Where(static n => n.Node.Key?.StartsWith("label-", StringComparison.Ordinal) == true).OrderBy(static n => n.X).ToArray();
        Assert.InRange(numbers.Length, 3, 6);
        Assert.All(numbers.Skip(1).Zip(numbers), static pair => Assert.True(pair.Second.X + pair.Second.Width < pair.First.X));
    }

    [Theory]
    [InlineData(1600)]
    [InlineData(1100)]
    [InlineData(900)]
    public async Task InANarrowPanelTheToolbarDoesNotRunOverItself(double width)
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("cutscene-picker") is not null);
        rig.Window = (width, 640);
        await rig.SettleAsync();
        for (var i = 0; i < 3; i++) await rig.FrameAsync();
        var toolbar = shown.Node("timeline-toolbar");
        var inside = rig.Tree.PaintList.Where(n => n.Id.StartsWith(toolbar.Id + "/", StringComparison.Ordinal) && n.Width > 0.0 && (n.Node.Text is not null || n.Node.Key is "icon" or "chevron")).OrderBy(static n => n.X).ToArray();
        Assert.True(inside.Length > 9);
        Assert.All(inside.Skip(1).Zip(inside), static pair => Assert.True(pair.Second.X + pair.Second.Width <= pair.First.X + 1.0, $"{pair.Second.Id} runs over {pair.First.Id}"));
        Assert.True(inside[^1].X + inside[^1].Width <= toolbar.X + toolbar.Width);
    }

    [Fact]
    public async Task AFileThatIsGoneIsSaidToBeAndNoOtherIsOffered()
    {
        // The Editor writes the Asset Id, which nothing has any more.
        await using var shown = await ShowAsync(file: null, asset: "icicle.cutscene:gone5c1p7x");
        await shown.SaysAsync("The Cutscene cannot be read.");
        await shown.SaysAsync("Missing Cutscene.");
        Assert.DoesNotContain("This entity has no Cutscene yet.", shown.Texts());
    }

    [Fact]
    public async Task ANewCutsceneIsForTheEntityThatHasNoneYet()
    {
        await using var shown = await ShowAsync(file: null, asset: null);
        var rig = shown.Rig;
        await shown.SaysAsync("This entity has no Cutscene yet.");
        var assets = new AssetsPanel(new AssetsPanelOptions(
            rig.Main, rig.Assets, static () => MessageCatalog.EnUs, () => rig.Surface, rig.Menus, static () => { }, static () => { }, rig.Services.Toast));
        assets.Register(rig.Registry);

        var made = (await rig.RunAsync("assets.new-cutscene"))!["path"]!.GetValue<string>();
        Assert.EndsWith("alarm.cutscene", made);
        Assert.Equal(5f, Read(rig.Text(made)).Duration);
        await shown.SaysAsync("Nothing happens yet. Start with where it is seen from.");
        Assert.NotEqual("", (await rig.ComponentAsync("alarm", "icicle.Cutscene"))!["asset"]!.GetValue<string>());
        await rig.RunAsync("timeline.add-shot", new JsonObject { ["view"] = "near" });
        await shown.SaysAsync("near");
    }

    [Fact]
    public async Task AFileThatNobodyPlaysHereCanBeEditedToo()
    {
        await using var shown = await ShowAsync(asset: null, select: "hero");
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Offers("timeline.make-editable"));
        await rig.RunAsync("timeline.open", new JsonObject { ["path"] = Path });
        await shown.SaysAsync("near");
        Assert.Equal("No entity in this Scene plays the Cutscene", rig.Reason("timeline.look-through"));
        // It is not the file's fault that this is another Scene.
        await rig.RunAsync("timeline.add-event", new JsonObject { ["name"] = "bell", ["at"] = 1.0 });
        await rig.SettleAsync();
        Assert.Equal(2, shown.File.Events.Count);
        await shown.SaysAsync("near");

        // Until somebody else who has something for the Timeline is selected.
        await rig.SpawnAsync("dancer", new JsonObject { ["icicle.AnimationPlayer"] = new JsonObject() });
        rig.Selection.Set(["dancer"], "dancer");
        await rig.UntilAsync(() => !rig.Cutscenes.IsOpen);
    }

    [Fact]
    public async Task WhatIsDroppedComesWhereItIsDroppedAndIsForWhoCanPlayIt()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("shot-1") is { Width: > 0 });
        var asked = 0;
        rig.Services.OnQuickPick = spec =>
        {
            asked++;
            return (true, ((QuickPickSpec<JsonObject>)spec).Items.Single(static i => i.Id == "hero").Value);
        };
        async Task DropAsync(string row, double second)
        {
            var (tracks, on, from) = (shown.Node("timeline-tracks"), shown.Node(row), shown.Node("shot-0").X);
            rig.Run(() => tracks.Node.Drop!.OnDrop!(DragPayloads.Assets([$"{Model}#animation/Wave"], ["icicle.animationClip"], "Wave"), (from + second * shown.Second, on.Y + on.Height / 2.0), UiDropEffect.Link));
            await rig.SettleAsync();
        }

        await DropAsync("track-1", 2.5);
        await rig.UntilAsync(() => shown.File.Clips.Count == 2);
        Assert.Equal((2.5f, "hero", 0), (shown.File.Clips[1].At, shown.File.Clips[1].Who, asked));
        // The lamp of this row has nothing to play a clip with.
        await DropAsync("track-2", 0.0);
        await rig.UntilAsync(() => shown.File.Clips.Count == 3);
        Assert.Equal((0f, "hero", 1), (shown.File.Clips[2].At, shown.File.Clips[2].Who, asked));
    }

    [Fact]
    public async Task AFileThatIsRenamedStaysOpenWithWhatIsSelectedInIt()
    {
        await using var shown = await ShowAsync("id = \"ct5a1a1r1x\"\n" + Alarm, asset: "icicle.cutscene:ct5a1a1r1x");
        var rig = shown.Rig;
        new AssetsPanel(new AssetsPanelOptions(
            rig.Main, rig.Assets, static () => MessageCatalog.EnUs, () => rig.Surface, rig.Menus, static () => { }, static () => { }, rig.Services.Toast)).Register(rig.Registry);
        await rig.UntilAsync(() => rig.Tree.FindKey("text-0") is { Width: > 0 });
        rig.Click("text-0");
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 1.0 });
        await rig.RunAsync("assets.rename", new JsonObject { ["path"] = Path, ["name"] = "bell" });
        await rig.UntilAsync(() => rig.Cutscenes.Open?.Path == "cuts/bell.cutscene" && rig.Cutscenes.Data is not null);
        await rig.SettleAsync();
        Assert.Equal(new CutscenePart(CutsceneList.Texts, 0), Assert.Single(rig.Cutscenes.Selected));
        // The Scene still shows that second.
        Assert.Equal((1.0, true), (shown.Timeline.State().Time, rig.Cutscenes.IsPreviewed));

        // What somebody else takes out of it is selected no more.
        await rig.Main.CallAsync("asset.write", new JsonObject { ["path"] = "cuts/bell.cutscene", ["json"] = (Read(Alarm) with { Texts = [] }).ToJson() });
        await rig.UntilAsync(() => rig.Cutscenes.Selected.IsEmpty);
    }

    [Fact]
    public async Task AllOfItStaysInViewUntilTheAuthorLooksCloser()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("shot-1") is { Width: > 0 });
        var second = shown.Second;
        rig.Window = (1000, 640);
        await rig.UntilAsync(() => shown.Second < second * 0.6);

        // A shot after its end makes it six seconds long, and they have the room that the four had.
        second = shown.Second;
        await rig.RunAsync("timeline.seek", new JsonObject { ["time"] = 4.0 });
        await rig.RunAsync("timeline.add-shot", new JsonObject { ["view"] = "near" });
        await rig.UntilAsync(() => shown.File.Duration == 6f && Math.Abs(shown.Second - second * 4.0 / 6.0) < 1.5);

        var closer = shown.Second * 1.25;
        var shot = shown.Node("shot-0");
        rig.Dispatch(new WheelInputEvent("main", shot.X + 10.0, shot.Y + 5.0, 0.0, 1.0, InputModifier.Control));
        await rig.UntilAsync(() => Math.Abs(shown.Second - closer) < 1.5);
        rig.Window = (1600, 640);
        await rig.SettleAsync();
        await rig.FrameAsync();
        Assert.Equal(closer, shown.Second, 1.5);
    }

    [Fact]
    public async Task TheInspectorHasTheFieldsOfWhatIsSelected()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("clip-0") is { Width: > 0 } && rig.Tree.FindKey("card-cutscene:file") is not null);
        Assert.Null(rig.Tree.FindKey("card-cutscene:part"));

        rig.Click("clip-0");
        await rig.SettleAsync();
        Assert.True(shown.Node("card-icicle.Cutscene").Y < shown.Node("card-cutscene:part").Y && shown.Node("card-cutscene:part").Y < shown.Node("card-cutscene:file").Y);
        await shown.TypeAsync("clips/0/fadeIn", "0.5");
        Assert.Equal(0.5f, shown.File.Clips[0].FadeIn);
        // What it has anyway does not go into the file.
        await shown.TypeAsync("clips/0/fadeIn", "0.2");
        Assert.DoesNotContain("fadeIn", rig.Text(Path));
        Assert.NotNull(await rig.Undo.UndoAsync());
        await rig.UntilAsync(() => shown.File.Clips[0].FadeIn == 0.5f);

        // Only who can play a clip is offered.
        Assert.Equal(["hero"], await shown.PickAsync($"{Path}/clips/0/who", "hero"));

        rig.Click("shot-0");
        await rig.SettleAsync();
        Assert.Equal(["", "near", "far"], await shown.PickAsync($"{Path}/shots/0/view", "far"));
        Assert.Equal("far", shown.File.Shots[0].View);
        await shown.PickAsync($"{Path}/shots/0/view", "");
        Assert.Null(shown.File.Shots[0].View);

        // What the file cannot have is refused, with the reason.
        await shown.TypeAsync("shots/0/at", "3");
        Assert.Equal(0f, shown.File.Shots[0].At);
        Assert.Contains("shot 2: at must be after that of shot 1", Assert.Single(rig.Toasts).Detail);

        // A key has the value of its field.
        rig.Click("keys-0-1");
        await rig.SettleAsync();
        Assert.Contains("Position", shown.Texts());
        await shown.TypeAsync("keys/0/times/1", "1.5");
        Assert.Equal([0f, 1.5f], shown.File.Keys[0].Times);
    }

    [Fact]
    public async Task TheNamesOfACutsceneAreCopiedAndPasted()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("shot-0") is { Width: > 0 } && rig.Tree.FindKey("card-cutscene:file") is not null);
        rig.Click("shot-0");
        await rig.SettleAsync();
        async Task PasteAsync(string field, string text)
        {
            await rig.RunAsync("inspector.paste-value", new JsonObject { ["field"] = $"{Path}/{field}", ["text"] = text });
            await rig.SettleAsync();
            Assert.Equal(text, (await rig.RunAsync("inspector.copy-value", new JsonObject { ["field"] = $"{Path}/{field}" }))!["text"]!.GetValue<string>());
        }

        await PasteAsync("shots/0/view", "far");
        Assert.Equal("far", shown.File.Shots[0].View);
        await PasteAsync("shots/0/view", "");
        Assert.Null(shown.File.Shots[0].View);
        await PasteAsync("cast", "hero, thief");
        Assert.Equal(["hero", "thief"], shown.File.Cast);
    }

    [Fact]
    public async Task AKeyOfASplineIsShownWithoutItsTangents()
    {
        await using var shown = await ShowAsync(Alarm.Replace("\"linear\"", "\"cubicSpline\"")
            .Replace("values = [0.0, 0.0, 0.0, 0.0, 3.0, 0.0]", "values = [0, 0, 0, 1.5, 0, 0, 0, 0, 0, 0, 77.0, 0, 0, 2.5, 0, 0, 88.0, 0]"));
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("keys-0-1") is not null);
        rig.Click("keys-0-1");
        await shown.SaysAsync("2.5");
        Assert.DoesNotContain("77.0", shown.Texts());
        Assert.DoesNotContain("88.0", shown.Texts());
        Assert.Null(rig.Tree.PaintList.FirstOrDefault(static n => n.Id.Contains("/keys/0/interpolation/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheCastIsGivenByTheNamesInTheFile()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("card-cutscene:file") is not null);
        await shown.TypeAsync("cast", "hero, thief");
        Assert.Equal(["hero", "thief"], shown.File.Cast);

        await shown.PickAsync("icicle.Cutscene/cast/1", "lamp");
        Assert.Equal(rig.World().FindBySceneId("lamp"), Cast(await rig.ComponentAsync("alarm", "icicle.Cutscene"), 1));
        await rig.UntilAsync(() => rig.Cutscenes.Find("thief") is not null);
        Assert.Contains("lamp", shown.Texts());
        await shown.PickAsync("icicle.Cutscene/cast/1", "");
        Assert.Null(Cast(await rig.ComponentAsync("alarm", "icicle.Cutscene"), 1));

        static Entity? Cast(JsonNode? cutscene, int which) => ValueCodec.TryDecodeEntityId(cutscene!["cast"]![which], out var who) && !who.IsNone ? who : null;
    }

    [Fact]
    public async Task ANameThatNobodyHasIsAProblemWhereItIsUsed()
    {
        await using var shown = await ShowAsync(Alarm.Replace("who = \"hero\"", "who = \"ghost\"", StringComparison.Ordinal));
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Cutscenes.Problem is not null && rig.Tree.FindKey("clip-0") is { Width: > 0 });
        rig.Click("clip-0");
        await rig.SettleAsync();
        Assert.Contains("ghost", rig.Cutscenes.Problem);
        Assert.Equal(rig.Cutscenes.Problem, shown.Node("cutscene-part-problem").Node.Text!.PlainText);
        Assert.Null(rig.Tree.FindKey("cutscene-problem"));
        rig.Click("shot-0");
        await rig.SettleAsync();
        Assert.Null(rig.Tree.FindKey("cutscene-part-problem"));
        Assert.Equal(rig.Cutscenes.Problem, shown.Node("cutscene-problem").Node.Text!.PlainText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhyAFileCannotBeLoadedStandsOnceInTheInspector(bool played)
    {
        var file = Alarm.Replace("[[texts]]", "[[sounds]]\nat = 1.0\nsound = \"icicle.audio:bell.wav\"\n\n[[texts]]", StringComparison.Ordinal);
        await using var shown = played ? await ShowAsync(file) : await ShowAsync(file, asset: null, select: null, inspected: Path);
        var rig = shown.Rig;
        if (!played) await rig.RunAsync("timeline.open", new JsonObject { ["path"] = Path });
        await rig.UntilAsync(() => rig.Cutscenes.Problem is not null && rig.Tree.FindKey("file-error") is not null && rig.Tree.FindKey("card-cutscene:file") is not null);
        Assert.StartsWith("sound 1: the game has no sound", shown.Node("file-error").Node.Text!.PlainText);
        rig.Run(() => rig.Cutscenes.Select(new CutscenePart(CutsceneList.Sounds, 0)));
        await rig.UntilAsync(() => rig.Tree.FindKey("card-cutscene:part") is not null);
        Assert.Null(rig.Tree.FindKey("cutscene-problem"));
        Assert.Null(rig.Tree.FindKey("cutscene-part-problem"));
    }

    [Fact]
    public async Task AFileFromOutsideTheEditorIsCheckedInTheSameWay()
    {
        await using var shown = await ShowAsync();
        var rig = shown.Rig;
        await rig.UntilAsync(() => rig.Tree.FindKey("shot-1") is { Width: > 0 });
        var before = rig.Text(Path);
        async Task WriteAsync(double at)
        {
            var json = shown.File.ToJson();
            json["shots"]![1]!["at"] = at;
            await rig.Main.CallAsync("asset.write", new JsonObject { ["path"] = Path, ["json"] = json });
        }

        Assert.Contains("shot 2: at must be from 0 to 4, the end", (await Assert.ThrowsAsync<IcicleError>(() => WriteAsync(9.0))).Message);
        Assert.Equal(before, rig.Text(Path));
        await WriteAsync(3.0);
        await rig.UntilAsync(() => rig.Cutscenes.Data!.Shots[1].At == 3f);
    }
}
