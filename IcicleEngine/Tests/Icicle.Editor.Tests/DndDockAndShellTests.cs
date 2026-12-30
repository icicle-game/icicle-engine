using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class DndDockAndShellTests
{
    private sealed class StubLayoutStore : ILayoutStore
    {
        public string? Stored { get; set; }
        public TaskCompletionSource<string>? NextWrite { get; set; }
        public Task<string?> ReadAsync() => Task.FromResult(Stored);
        public Task WriteAsync(string text)
        {
            Stored = text;
            NextWrite?.TrySetResult(text);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingPanel(string id) : IEditorPanel
    {
        public int BuildCount { get; private set; }
        public int Version { get; set; }
        public string Label { get; set; } = $"panel-{id}";
        public List<string> Calls { get; } = [];
        public Task Pending { get; set; } = Task.CompletedTask;

        public void Register(EditorCommandRegistry registry) => Calls.Add("register");
        public void Configure(JsonObject settings) => Calls.Add($"configure {settings.ToJsonString()}");

        public Task OpenedAsync()
        {
            Calls.Add("opened");
            return Pending;
        }

        public void Frame(PanelFrame frame) => Calls.Add(FormattableString.Invariant($"frame {frame.Dt} {frame.Now} {frame.Visible}"));
        public void WorldChanged(AppSession app, IReadOnlySet<string>? components) =>
            Calls.Add($"world {app.Id} {(components is null ? "all" : string.Join(',', components))}");

        public Task CancelGesturesAsync()
        {
            Calls.Add("cancel");
            return Pending;
        }

        public void State(JsonObject state) => state[id] = Calls.Count;

        public UiNode Build(BuildContext ctx)
        {
            BuildCount++;
            return new UiNode
            {
                Key = $"content-{id}",
                Name = Label,
                Focusable = true,
                Style = new UiStyle { FlexGrow = 1.0 },
                Text = new UiText(Label, EditorControls.TextStyleOf(ctx.Tokens.Type.Body)),
            };
        }
    }

    private static DesignTokens DefaultTokens() => CorePanelTestHarness.DefaultTokens();

    private static CorePanelTestHarness.StubServices ServicesOf(ISelectionStore selection) =>
        new(selection, static (_, _, _) => Task.FromResult<JsonNode?>(null));

    private static BuildContext MakeCtx(IUiBuildContext? ui = null) =>
        new(DefaultTokens(), MessageCatalog.EnUs, id => new UiTooltip(id), ui);

    private static DockPanel[] MakePanels(out Dictionary<string, CountingPanel> map)
    {
        var dict = new Dictionary<string, CountingPanel>(StringComparer.Ordinal);
        var list = PanelCatalog.All.Select(spec =>
        {
            var content = new CountingPanel(spec.Id);
            dict[spec.Id] = content;
            return new DockPanel(spec, content);
        }).ToArray();
        map = dict;
        return list;
    }

    [Fact]
    public void DndPayloadsDropPointAndHierarchyDropAntiCycleWork()
    {
        var ent = DragPayloads.Entities(["a", "b"], "a");
        Assert.Equal(2, DragPayloads.CountOf(ent));
        Assert.Equal(["a", "b"], DragPayloads.EntitiesOf(ent)!.SceneIds.ToArray());

        var tab = DragPayloads.Tab("console", "Console");
        Assert.Equal("console", DragPayloads.TabOf(tab)!.Panel);

        // Ground intersection vs level ray fallback (10m)
        var hit = DropPoint.GroundPoint(new DropRay((0, 4, 0), (0, -1, 0)));
        Assert.Equal(0.0, hit.Y, 6);
        var level = DropPoint.GroundPoint(new DropRay((1, 2, 0), (0, 0, -1)));
        Assert.Equal(-10.0, level.Z, 4);

        DropRow[] rows =
        [
            new("root", 0, Expanded: true, Instance: false, Derived: false),
            new("child", 1, Expanded: false, Instance: false, Derived: false),
            new("inst", 0, Expanded: false, Instance: true, Derived: false),
            new("derived", 1, Expanded: false, Instance: false, Derived: true),
            new("sibling", 0, Expanded: false, Instance: false, Derived: false),
        ];

        // Top quarter -> line before sibling
        var before = HierarchyDrop.Compute(rows, ["child"], new DropPointer(4, 0.1, 0, 16));
        Assert.NotNull(before);
        Assert.Equal(HierarchyDropKind.Line, before!.Kind);
        Assert.Equal("sibling", before.Before);
        Assert.Null(before.Parent);
        var roundTripped = HierarchyDrop.FromJson(before.ToJson());
        Assert.Equal(before, roundTripped);

        // Middle -> into sibling
        var into = HierarchyDrop.Compute(rows, ["child"], new DropPointer(4, 0.5, 0, 16));
        Assert.Equal(HierarchyDropKind.Into, into?.Kind);
        Assert.Equal("sibling", into?.Parent);

        // Anti-cycle: dragging root into its own descendant fails
        Assert.Null(HierarchyDrop.Compute(rows, ["root"], new DropPointer(1, 0.5, 16, 16)));

        // Cannot drop into SceneInstance or onto derived row
        Assert.Null(HierarchyDrop.Compute(rows, ["sibling"], new DropPointer(2, 0.5, 0, 16)));
        Assert.Null(HierarchyDrop.Compute(rows, ["sibling"], new DropPointer(3, 0.5, 16, 16)));
    }

    private static Drops DropsOf(RealAppRig rig, Func<UiSurface?> surface) => new(new DropOptions(
        App: rig.Main,
        Assets: rig.Assets,
        Run: (_, _) => Task.FromResult(CommandOutcome.Success()),
        Group: (_, _) => Task.CompletedTask,
        Status: rig.Services.Status,
        Toast: rig.Services.Toast,
        Folder: () => "assets",
        Surface: surface,
        Tokens: DefaultTokens));

    [Fact]
    public async Task ImportingFilesTellsHowManyCameAndWhichFailed()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync();
        var drops = DropsOf(rig, () => null);
        rig.Faked["host.import_files"] = static _ => new JsonObject
        {
            ["imported"] = new JsonArray(new JsonObject { ["path"] = "assets/hero.glb" }),
            ["failed"] = new JsonArray(new JsonObject { ["source"] = "/tmp/bad.xyz", ["error"] = "unsupported" }),
        };
        Assert.Equal(["assets/hero.glb"], await drops.ImportFilesAsync(["/tmp/hero.glb", "/tmp/bad.xyz"]));
        Assert.Equal("unsupported", Assert.Single(rig.Toasts).Detail);
        Assert.Single(rig.Services.Statuses);

        rig.Faked["host.import_files"] = static _ => throw new IcicleError(IcicleErrorCodes.MethodNotFound, "nope");
        Assert.Empty(await drops.ImportFilesAsync(["/tmp/a.png"]));
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.DndImportUnsupported), rig.Toasts[^1].Text(MessageCatalog.EnUs));

        // Dragging several with the copy key held shows both.
        var preview = DragPreview.Build(MakeCtx(), DragPayloads.Entities(["e1", "e2", "e3"], "Hero"), rig.Assets, copying: true);
        Assert.Contains(preview.Children!, c => c.Key == "copy");
        Assert.Contains(preview.Children!, c => c.Key == "more");
    }

    [Fact]
    public async Task AnAssetIsPlacedAMaterialAppliedAndAnEntityMovedWithoutAPointer()
    {
        const string wood = "assets/wood.material";
        await using var rig = new RealAppRig(new Dictionary<string, string>
        {
            ["assets/hero.gltf"] = TestFiles.WavingModel,
            [wood] = "shadingModel = \"icicle.pbr@2\"\n",
        });
        await rig.StartAsync();
        await rig.SpawnAsync("room", new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 5, 0) } });
        await rig.SpawnAsync("cube", new JsonObject { ["icicle.Transform"] = new JsonObject(), ["icicle.MeshRenderer"] = new JsonObject() });
        DndCommands.Register(rig.Registry, new DndCommandOptions(rig.Main, rig.Assets, rig.Main.IndexAsync));
        async Task<string?> ParentAsync(string id)
        {
            var index = await rig.Main.IndexAsync();
            return index.ParentOf(index.EntityOf(id)!.Value) is { } parent ? index.IdOf(parent) : null;
        }
        async Task<string> TranslationAsync(string id) => (await rig.ComponentAsync(id, "icicle.Transform"))!["translation"]!.ToJsonString();

        var hero = new JsonObject { ["path"] = "assets/hero.gltf", ["at"] = new JsonArray(1, 2, 3), ["parent"] = "room" };
        Assert.Equal("hero", (await rig.RunAsync("assets.place", hero))!["sceneId"]!.GetValue<string>());
        Assert.Equal(["hero"], rig.Selection.Current.Ids.ToArray());
        Assert.Equal(("room", "[1,2,3]"), (await ParentAsync("hero"), await TranslationAsync("hero")));
        Assert.Equal("assets/hero.gltf#scene", rig.Assets.PathOf((await rig.ComponentAsync("hero", "icicle.SceneInstance"))!["scene"]!.GetValue<string>()));
        Assert.Equal("hero-2", (await rig.RunAsync("assets.place", new JsonObject { ["path"] = "assets/hero.gltf" }))!["sceneId"]!.GetValue<string>());
        Assert.Contains("icicle.material", (await rig.TryAsync("assets.place", new JsonObject { ["path"] = wood })).Message, StringComparison.Ordinal);

        await rig.RunAsync("assets.apply-material", new JsonObject { ["path"] = wood, ["entity"] = "cube" });
        Assert.Equal(["cube"], rig.Selection.Current.Ids.ToArray());
        Assert.Equal(wood, rig.Assets.PathOf((await rig.ComponentAsync("cube", "icicle.MeshRenderer"))!["material"]!.GetValue<string>()));
        Assert.False((await rig.TryAsync("assets.apply-material", new JsonObject { ["path"] = wood, ["entity"] = "room" })).Ok);

        // It stays where it is in the World, so its own place is told from the new parent.
        await rig.RunAsync("entity.move-to", new JsonObject { ["parent"] = "room" });
        Assert.Equal(("room", "[0,-5,0]"), (await ParentAsync("cube"), await TranslationAsync("cube")));
        await rig.DoAsync(() => rig.Undo.UndoAsync());
        Assert.Equal((null, "[0,0,0]"), (await ParentAsync("cube"), await TranslationAsync("cube")));
    }

    [Theory]
    [InlineData("entity.create-empty")]
    [InlineData("entity.create-child")]
    [InlineData("entity.create")]
    [InlineData("assets.place")]
    public async Task APlaceThatIsNotThreeNumbersIsRefusedAndNothingIsMade(string command)
    {
        await using var rig = new RealAppRig(new Dictionary<string, string> { ["assets/hero.gltf"] = TestFiles.WavingModel });
        await rig.StartAsync();
        await rig.SpawnAsync("room", new JsonObject { ["icicle.Transform"] = new JsonObject() });
        DndCommands.Register(rig.Registry, new DndCommandOptions(rig.Main, rig.Assets, rig.Main.IndexAsync));
        new EntityCommands(new EntityCommandOptions(
            () => rig.Main, () => rig.Surface, rig.Menus, static () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))))).Register(rig.Registry);
        rig.Selection.Set(["room"], "room");
        Task<CommandOutcome> AtAsync(params double[] at)
        {
            var args = new JsonObject { ["at"] = new JsonArray([.. at.Select(static v => (JsonNode)v)]) };
            if (command == "entity.create") args["kind"] = "point-light";
            if (command == "assets.place") args["path"] = "assets/hero.gltf";
            return rig.TryAsync(command, args);
        }

        foreach (var at in new double[][] { [], [5, 2], [5, 2, 1, 0] })
            Assert.Equal("editor.invalid_args", (await AtAsync(at)).Code);
        Assert.Single((await rig.Main.IndexAsync()).Order);

        Assert.True((await AtAsync(5, 2, 1)).Ok);
        var made = Assert.Single(rig.Selection.Current.Ids);
        Assert.Equal("[5,2,1]", (await rig.ComponentAsync(made, "icicle.Transform"))!["translation"]!.ToJsonString());
    }

    [Fact]
    public async Task ADropMarkerLeftBehindIsClearedAgainAfterATransientFailure()
    {
        var clears = 0;
        await using var rig = new RealAppRig();
        rig.Faked["render.debug_draw"] = asked => asked["shapes"] is JsonArray { Count: 0 } && Interlocked.Increment(ref clears) == 1
            ? throw new IcicleError(IcicleErrorCodes.Busy, "stepping")
            : new JsonObject();
        await rig.StartAsync();
        UiSurface? surface = null;
        var drops = DropsOf(rig, () => surface);
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "src",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 10, Top = 10, Width = 40, Height = 40, Background = UiColor.White },
                    Drag = new UiDrag(() => DragPayloads.Assets(["hero.glb"], ["icicle.mesh"], "hero.glb")),
                },
                new UiNode
                {
                    Key = "viewport-cell-0",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 100, Top = 0, Width = 100, Height = 100, Background = UiColor.White },
                    Drop = drops.Viewport(0, (_, _) => Task.FromResult((0.0, 0.0, 0.0)), () => { }),
                },
            ],
        }, 300, 200);
        tree.Layout();
        surface = new UiSurface(tree);
        void Frame() => drops.Frame(
            _ => "main",
            (_, _, _) => Task.FromResult((1.0, 2.0, 3.0)),
            (_, _, _) => Task.FromResult<ViewportDropHit?>(null));
        PointerInputEvent Ptr(PointerPhase phase, double x, double y, int buttons) => new("main", phase, 0, x, y, 0, buttons, InputModifier.None, null, null);

        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 1));
        surface.Dispatch(Ptr(PointerPhase.Move, 150, 50, 1));
        Frame();
        await Task.Delay(10);
        surface.Dispatch(Ptr(PointerPhase.Move, 250, 150, 1));
        for (var i = 0; i < 5; i++)
        {
            Frame();
            await Task.Delay(10);
        }

        Assert.Equal(2, Volatile.Read(ref clears));
    }

    [Fact]
    public async Task DockViewEnforcesBuildBoundariesDebouncesSaveAndTracksArrangement()
    {
        var panels = MakePanels(out var panelMap);
        var store = new StubLayoutStore();
        UiSurface? surface = null;
        var rebuilds = 0;
        var shared = 0;
        var play = PlayState.Stopped;
        var width = 1440.0;
        var dock = new DockView(new DockOptions(
            Panels: panels,
            Play: () => play,
            Surface: () => surface,
            Rebuild: () => rebuilds++,
            Toast: _ => { },
            RequestFrame: () => { },
            Menus: new CorePanelTestHarness.StubMenuController(),
            Store: () => store,
            SaveDelayMs: 30,
            Shared: () => shared));

        await dock.LoadAsync();

        var tokens = DefaultTokens();
        var messages = MessageCatalog.EnUs;
        var tree = new UiTree(
            ui =>
            {
                var res = dock.Build(new BuildContext(tokens, messages, id => new UiTooltip(id), ui));
                return new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = width, Height = 860, FlexDirection = FlexDirection.Column },
                    Children = [res.Dock, .. res.Overlay],
                };
            },
            width: 1440,
            height: 860);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        void FrameOnce()
        {
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }

        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "default"));
        FrameOnce();
        Assert.False(dock.Applied.Modified);
        var inspectorBuilds = panelMap[PanelIds.Inspector].BuildCount;
        Assert.Equal(1, inspectorBuilds);

        // Second frame with unchanged state passes boundary check cleanly
        FrameOnce();

        // Mutating panel output WITHOUT a version bump trips ICICLE_CHECK_BOUNDARIES!
        var inspector = panelMap[PanelIds.Inspector];
        inspector.Label = "mutated-without-invalidation";
        var ex = Assert.Throws<InvalidOperationException>(FrameOnce);
        Assert.Contains("Build Boundary \"panel:inspector\" is stale", ex.Message, StringComparison.Ordinal);

        // The panel's own version is the one counter it bumps.
        inspector.Version++;
        FrameOnce();

        // The dock tracks the rest itself: the shell's shared revision, the Play state, focus and the panel's laid-out box.
        void RebuildsWhen(CountingPanel panel, Action change)
        {
            panel.Label += "+";
            change();
            FrameOnce();
        }
        RebuildsWhen(inspector, () => shared++);
        RebuildsWhen(inspector, () => play = PlayState.Running);
        RebuildsWhen(inspector, () => surface.Focus(tree.FindKey($"content-{PanelIds.Inspector}")!.Id));
        // The center viewport's box takes the narrower window at the next layout.
        width = 1200.0;
        FrameOnce();
        RebuildsWhen(panelMap[PanelIds.Viewport], static () => { });

        // Switching active tab alone does NOT mark layout as modified
        var writeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.NextWrite = writeTcs;
        dock.Show(PanelIds.Console);
        Assert.False(dock.Applied.Modified);

        // Debounced save writes valid TOML v3
        var savedToml = await writeTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("version = 3", savedToml, StringComparison.Ordinal);

        // Commands work: dock.toggle-maximize, dock.close-tab, panel.focus.<id>
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = ServicesOf(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        dock.Register(registry);

        Assert.True((await registry.RunAsync("dock.toggle-maximize", new JsonObject { ["panel"] = PanelIds.Viewport })).Ok);
        Assert.NotNull(dock.Layout?.Maximized);
        Assert.True((await registry.RunAsync("dock.toggle-maximize", new JsonObject { ["panel"] = PanelIds.Viewport })).Ok);
        Assert.Null(dock.Layout?.Maximized);

        // Closing unclosable viewport fails; closing inspector succeeds and marks Modified
        Assert.False((await registry.RunAsync("dock.close-tab", new JsonObject { ["panel"] = PanelIds.Viewport })).Ok);
        Assert.True((await registry.RunAsync("dock.close-tab", new JsonObject { ["panel"] = PanelIds.Inspector })).Ok);
        Assert.True(dock.Applied.Modified);

        // Re-opening via panel.focus.inspector restores it
        Assert.True((await registry.RunAsync("panel.focus.inspector")).Ok);
        Assert.NotNull(DockModel.GroupOf(dock.Layout!, PanelIds.Inspector));

        // The middle mouse button closes the tab under it.
        FrameOnce();
        var tab = tree.FindKey($"tab-{PanelIds.Inspector}")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, tab.X + 4.0, tab.Y + 4.0, Button: 1, Buttons: 4));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, tab.X + 4.0, tab.Y + 4.0, Button: 1, Buttons: 0));
        Assert.Null(DockModel.GroupOf(dock.Layout!, PanelIds.Inspector));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task ASplitterBetweenPanelsWithLessRoomThanTheirMinimumsGivesTheMiddleItsRoomBack(int splitter, bool byKey)
    {
        UiSurface? surface = null;
        var dock = new DockView(new DockOptions(
            Panels: MakePanels(out _),
            Play: static () => PlayState.Stopped,
            Surface: () => surface,
            Rebuild: static () => { },
            Toast: static _ => { },
            RequestFrame: static () => { },
            Menus: new CorePanelTestHarness.StubMenuController(),
            Store: static () => new StubLayoutStore()));
        await dock.LoadAsync();
        // The middle of the Animate layout, with the Timeline in it, needs 480.
        const double width = 900.0;
        var tree = new UiTree(
            ui => new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = width, Height = 860, FlexDirection = FlexDirection.Column },
                Children = [dock.Build(MakeCtx(ui)).Dock],
            },
            width: width,
            height: 860);
        surface = new UiSurface(tree);
        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "animate"));
        void Frame()
        {
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }
        Frame();
        double WidthOf(string panel) => tree.FindKey($"island-{panel}")!.Width;
        Assert.True(WidthOf(PanelIds.Viewport) < 480.0);
        // Only the outer split has a second splitter.
        var bar = tree.FindLayout(tree.FindKey("splitter-1")!.Id.Replace("splitter-1", $"splitter-{splitter}", StringComparison.Ordinal))!;

        if (byKey)
        {
            surface.Focus(bar.Id);
            var key = splitter == 0 ? "ArrowLeft" : "ArrowRight";
            surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, key, key));
        }
        else
        {
            PointerInputEvent At(PointerPhase phase, double x) => new("main", phase, 0, x, bar.Y + 20.0, 0, phase == PointerPhase.Up ? 0 : 1, InputModifier.None, null, null);
            var x = bar.X + bar.Width / 2.0;
            surface.Dispatch(At(PointerPhase.Down, x));
            surface.Dispatch(At(PointerPhase.Move, x + (splitter == 0 ? -20.0 : 20.0)));
            surface.Dispatch(At(PointerPhase.Up, x + (splitter == 0 ? -20.0 : 20.0)));
        }
        Frame();

        Assert.Equal(
            splitter == 0 ? (104.0, 480.0, 300.0) : (240.0, 384.0, 260.0),
            (WidthOf(PanelIds.Hierarchy), WidthOf(PanelIds.Viewport), WidthOf(PanelIds.Inspector)));
    }

    [Fact]
    public async Task APanelJoinsEveryLifecycleEventByBeingListed()
    {
        // One panel the shell has never heard of, listed first and still opening, ahead of the twelve built-in ones.
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var added = new CountingPanel("added") { Pending = opening.Task };
        var addedSpec = new PanelSpec("added", "added", IconName.File, PanelHome.Center, Closable: true, MinWidth: 100, MinHeight: 100);
        var listed = new[] { new DockPanel(addedSpec, added) }.Concat(MakePanels(out var builtIn)).ToArray();
        var all = listed.Select(static p => (CountingPanel)p.Content).ToArray();
        var panels = new EditorPanels(listed, id => id is "added" or PanelIds.Viewport);

        var selection = new SelectionModel();
        panels.Register(new EditorCommandRegistry(
            () => ServicesOf(selection),
            () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection)));
        panels.Configure(new JsonObject { ["grid"] = true });

        // Every panel resets before the first one still loading is awaited.
        var opened = panels.OpenedAsync();
        Assert.False(opened.IsCompleted);
        Assert.All(all, p => Assert.Equal("opened", p.Calls[^1]));
        opening.SetResult();
        await opened;

        panels.Frame(0.5, 100.0);
        panels.WorldChanged(new AppSession(new AppSessionOptions("main", static _ => static (_, _) => Task.FromResult<string?>(null), selection, static () => 0.0)), new HashSet<string>(StringComparer.Ordinal) { "icicle.Transform" });
        await panels.CancelGesturesAsync();
        var state = new JsonObject();
        panels.State(state);

        string[] Expected(bool visible) =>
        [
            "register",
            "configure {\"grid\":true}",
            "opened",
            $"frame 0.5 100 {visible}",
            "world main icicle.Transform",
            "cancel",
        ];
        Assert.Equal(Expected(visible: true), added.Calls);
        Assert.Equal(Expected(visible: true), builtIn[PanelIds.Viewport].Calls);
        Assert.Equal(Expected(visible: false), builtIn[PanelIds.Console].Calls);
        Assert.Equal(["added", .. PanelCatalog.All.Select(static s => s.Id)], state.Select(static kv => kv.Key).ToArray());
    }

    [Fact]
    public void HeaderStatusBarAndStartScreenViewsBuildAndAdaptWidths()
    {
        var ctx = MakeCtx();

        // Header edges (8 grips) & yield thresholds
        var edges = HeaderView.WindowEdges(_ => { });
        Assert.Equal(8, edges.Count);
        var wide = HeaderView.Yield(1600, 40, 120, 120);
        Assert.False(wide.PaletteIcon);
        Assert.False(wide.LayoutIcon);
        var narrow = HeaderView.Yield(1100, 40, 120, 120);
        Assert.True(narrow.PaletteIcon);
        Assert.True(narrow.LayoutIcon);

        var menuHandlers = new MenuButtonHandlers(_ => { }, _ => { }, _ => { }, _ => { });
        var header = HeaderView.Build(ctx, new HeaderViewModel(
            Scene: new SceneHeaderSummary("Demo", _ => "main", ["assets/scenes/main.scene"], Dirty: true),
            Play: PlayState.Running,
            Clock: new PlayClock(12.3, 100),
            WindowMaximized: false,
            MainMenu: menuHandlers,
            ProjectMenu: menuHandlers,
            HasCommand: _ => true,
            Run: (_, _) => { },
            Layout: new HeaderLayoutBadge("Default", IsUser: false, Modified: true),
            OpenLayouts: _ => { },
            Control: _ => { }), new HeaderFit(1440));
        Assert.Equal("header", header.Key);

        // StatusBar responsive hide order: uiScale -> upscaler -> gpu -> jobs
        (StatusItemKey, double)[] items =
        [
            (StatusItemKey.Counts, 80),
            (StatusItemKey.Jobs, 100),
            (StatusItemKey.Gpu, 120),
            (StatusItemKey.Upscaler, 90),
            (StatusItemKey.UiScale, 60),
        ];
        var tight = StatusBarView.ShownItems(items, available: 210, gap: 16);
        Assert.DoesNotContain(StatusItemKey.UiScale, tight);
        Assert.DoesNotContain(StatusItemKey.Upscaler, tight);
        Assert.DoesNotContain(StatusItemKey.Gpu, tight);
        Assert.Contains(StatusItemKey.Counts, tight);

        var bar = StatusBarView.Build(ctx, new StatusBarViewModel(
            Play: PlayState.Paused,
            Receipt: new StatusReceipt(1, _ => "Saved"),
            Feed: new CorePanelTestHarness.StubFeed { Errors = 2, Warnings = 1, Problem = "err", Jobs = new(1, 4), Gpu = new("RTX 4080", "high", false), Upscaler = new("tsr", 0.67), Upscaling = new(true, "tsr", "quality", 0.67) },
            Selected: 2,
            Entities: 10,
            UiScale: 1.25,
            Run: (_, _) => { }));
        Assert.Equal("status", bar.Key);

        // StartScreen middle ellipsis & build
        var shortPath = StartScreenView.MiddleEllipsis("/home/developer/very/long/project/path/game", 140, s => s.Length * 7.0);
        Assert.Contains("…", shortPath, StringComparison.Ordinal);
        Assert.True(shortPath.Length * 7.0 <= 140.0);

        var start = StartScreenView.Build(ctx, new StartScreenViewModel(
            Projects: [new("3d", "3D", "Empty 3D scene", IconName.Mesh)],
            Picked: "3d",
            Examples: false,
            Name: "my-game",
            Location: "~/games",
            Problem: new StartProblem("Already exists", StartProblemLocation.Form),
            Recent: [new("/home/dev/old", "~/old", "old", "2d ago", Exists: false)],
            Hovered: "/home/dev/old",
            OpenKeys: "Ctrl+O",
            Pick: _ => { },
            ShowExamples: _ => { },
            SetName: _ => { },
            SetLocation: _ => { },
            Hover: _ => { },
            Browse: () => { },
            Create: () => { },
            Open: () => { },
            OpenRecent: _ => { },
            Remove: _ => { }));
        Assert.Equal("start", start.Key);
    }
}
