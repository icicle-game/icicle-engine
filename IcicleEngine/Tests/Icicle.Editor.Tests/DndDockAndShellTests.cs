using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class DndDockAndShellTests
{
    private sealed class StubMenuController : IMenuController
    {
        public string? Popup => null;
        public void Open(MenuSpec spec) { }
        public void Close() { }
        public void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false) { }
        public MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries) =>
            new(_ => { }, _ => { }, _ => { }, _ => { });
        public void Frame() { }
        public IReadOnlyList<UiNode> Nodes(BuildContext ctx) => [];
    }

    private sealed class StubLayoutStore : ILayoutStore
    {
        public string? Stored { get; set; }
        public Exception? ReadError { get; set; }
        public int WriteCount { get; private set; }
        public TaskCompletionSource<string>? NextWrite { get; set; }
        public Task<string?> ReadAsync() => ReadError is null ? Task.FromResult(Stored) : Task.FromException<string?>(ReadError);
        public Task WriteAsync(string text)
        {
            Stored = text;
            WriteCount++;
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

    private sealed class StubServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection => selection;
        public string World => "default";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(new JsonObject());
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }

    private sealed class StubCatalogue : IAssetCatalogue
    {
        private readonly Dictionary<string, AssetEntrySummary> _assets = new(StringComparer.Ordinal);
        public void Add(string path, string kind) => _assets[path] = new AssetEntrySummary(path, kind);
        public Task PullAsync() => Task.CompletedTask;
        public string? RefOf(string kind, string path) => $"{kind}:{path}";
        public string? PathOf(string reference) => reference;
        public string NameOf(string path) => Paths.BaseName(path);
        public string? IdOf(string path) => null;
        public (string Stem, string Extension) Split(string path)
        {
            var dot = path.LastIndexOf('.');
            return dot > 0 ? (path[..dot], path[dot..]) : (path, string.Empty);
        }
        public ShownAsset Shown(string reference) => new(Paths.BaseName(reference));
        public AssetEntrySummary? AssetOf(string path) => _assets.GetValueOrDefault(path);
        public AssetKindLook LookOf(string kind, DesignTokens? tokens = null) =>
            new(kind == "icicle.mesh" ? IconName.Mesh : IconName.File, UiColor.White, kind);
        public IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind) => [];
        public void OnChanged(Action listener) { }
    }

    private sealed class StubFeed : IStatusFeedSnapshot
    {
        public int Errors => 2;
        public int Warnings => 1;
        public string? Problem => "err";
        public JobProgress? Jobs => new(1, 4);
        public double? Fps => 120.0;
        public GpuStatusInfo? Gpu => new("RTX 4080", "high", false);
        public ActiveUpscalerInfo? Upscaler => new("tsr", 0.67);
        public WindowUpscalingInfo? Upscaling => new(true, "tsr", "quality", 0.67);
        public string? MissingUpscaler => null;
    }

    private static AppSession Answering(Func<string, JsonNode?> answer) => new(new AppSessionOptions(
        Id: "main",
        Connect: _ => (request, _) =>
        {
            var parsed = JsonNode.Parse(request)!.AsObject();
            var id = parsed["id"]?.DeepClone();
            try
            {
                CorePanelTestHarness.EngineSchemas.Check(parsed["method"]!.GetValue<string>(), parsed["params"] as JsonObject);
                var result = answer(parsed["method"]!.GetValue<string>());
                return Task.FromResult<string?>(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString());
            }
            catch (IcicleError err)
            {
                return Task.FromResult<string?>(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = err.Message, ["data"] = new JsonObject { ["kind"] = err.Code } },
                }.ToJsonString());
            }
        },
        Selection: new SelectionModel(),
        Now: () => 0.0));

    private static DesignTokens DefaultTokens() =>
        DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!, Density.Default);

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

    [Fact]
    public async Task DropsHandlesImportFilesPreviewAndDndCommands()
    {
        var catalogue = new StubCatalogue();
        catalogue.Add("assets/hero.glb", "icicle.mesh");
        var toasts = new List<EditorToast>();
        var statuses = new List<string>();

        var drops = new Drops(new DropOptions(
            App: Answering(method => method == "host.import_files"
                ? new JsonObject
                {
                    ["imported"] = new JsonArray((JsonNode)new JsonObject { ["path"] = "assets/hero.glb" }),
                    ["failed"] = new JsonArray((JsonNode)new JsonObject { ["source"] = "/tmp/bad.xyz", ["error"] = "unsupported" }),
                }
                : new JsonObject()),
            Assets: catalogue,
            Run: (_, _) => Task.FromResult(CommandOutcome.Success()),
            Group: (_, body) => body((_, _) => Task.FromResult(CommandOutcome.Success())),
            Status: fn => statuses.Add(fn(MessageCatalog.EnUs)),
            Toast: t => toasts.Add(t),
            Folder: () => "assets",
            Surface: () => null,
            Tokens: DefaultTokens));

        var imported = await drops.ImportFilesAsync(["/tmp/hero.glb", "/tmp/bad.xyz"]);
        Assert.Equal(["assets/hero.glb"], imported.ToArray());
        Assert.Single(toasts);

        // Unsupported import emits error toast
        var unsupported = new Drops(new DropOptions(
            App: Answering(_ => throw new IcicleError(IcicleErrorCodes.MethodNotFound, "nope")),
            Assets: catalogue,
            Run: (_, _) => Task.FromResult(CommandOutcome.Success()),
            Group: (_, _) => Task.CompletedTask,
            Status: _ => { },
            Toast: t => toasts.Add(t),
            Folder: () => "assets",
            Surface: () => null,
            Tokens: DefaultTokens));
        Assert.Empty(await unsupported.ImportFilesAsync(["/tmp/a.png"]));
        Assert.Equal(2, toasts.Count);

        // DragPreview shows copy icon and +N badge
        var preview = DragPreview.Build(MakeCtx(), DragPayloads.Entities(["e1", "e2", "e3"], "Hero"), catalogue, copying: true);
        Assert.Contains(preview.Children!, c => c.Key == "copy");
        Assert.Contains(preview.Children!, c => c.Key == "more");

        // DndCommands registers assets.place, assets.apply-material, entity.move-to
        var selection = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var services = new StubServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => (req, _) =>
            {
                var doc = JsonNode.Parse(req)!.AsObject();
                return Task.FromResult<string?>(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = doc["id"]?.DeepClone(), ["result"] = new JsonObject() }.ToJsonString());
            },
            Selection: selection,
            Now: () => 0.0));
        DndCommands.Register(registry, new DndCommandOptions(main, catalogue, () => Task.FromException<EntityIndex>(new InvalidOperationException())));
        Assert.NotNull(registry.Get("assets.place"));
        Assert.NotNull(registry.Get("assets.apply-material"));
        Assert.NotNull(registry.Get("entity.move-to"));
    }

    [Fact]
    public async Task ADropMarkerLeftBehindIsClearedAgainAfterATransientFailure()
    {
        var clears = 0;
        var app = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => (request, _) =>
            {
                var parsed = JsonNode.Parse(request)!.AsObject();
                var id = parsed["id"]?.DeepClone();
                var isClear = parsed["method"]!.GetValue<string>() == "render.debug_draw" && parsed["params"]?["shapes"] is JsonArray { Count: 0 };
                if (isClear && Interlocked.Increment(ref clears) == 1)
                {
                    return Task.FromResult<string?>(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "stepping", ["data"] = new JsonObject { ["kind"] = IcicleErrorCodes.Busy } },
                    }.ToJsonString());
                }
                return Task.FromResult<string?>(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() }.ToJsonString());
            },
            Selection: new SelectionModel(),
            Now: () => 0.0));
        UiSurface? surface = null;
        var drops = new Drops(new DropOptions(
            App: app,
            Assets: new StubCatalogue(),
            Run: (_, _) => Task.FromResult(CommandOutcome.Success()),
            Group: (_, _) => Task.CompletedTask,
            Status: _ => { },
            Toast: _ => { },
            Folder: () => "assets",
            Surface: () => surface,
            Tokens: DefaultTokens));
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
            Menus: new StubMenuController(),
            Store: () => store,
            SaveDelayMs: 30,
            Shared: () => shared));

        try
        {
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
            var services = new StubServices(selection);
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
        }
        finally
        {
            dock.Dispose();
        }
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
            () => new StubServices(selection),
            () => new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection)));
        panels.Configure(new JsonObject { ["grid"] = true });

        // Every panel resets before the first one still loading is awaited.
        var opened = panels.OpenedAsync();
        Assert.False(opened.IsCompleted);
        Assert.All(all, p => Assert.Equal("opened", p.Calls[^1]));
        opening.SetResult();
        await opened;

        panels.Frame(0.5, 100.0);
        panels.WorldChanged(Answering(_ => null), new HashSet<string>(StringComparer.Ordinal) { "icicle.Transform" });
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
    public async Task DockViewDebouncedSaveWritesToTheStoreCurrentWhenScheduled()
    {
        var first = new StubLayoutStore { NextWrite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var second = new StubLayoutStore();
        var current = first;
        using var dock = new DockView(new DockOptions(
            Panels: MakePanels(out _),
            Play: () => PlayState.Stopped,
            Surface: () => null,
            Rebuild: () => { },
            Toast: _ => { },
            RequestFrame: () => { },
            Menus: new StubMenuController(),
            Store: () => current,
            SaveDelayMs: 50));

        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "default"));
        current = second;

        var saved = await first.NextWrite.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("version = 3", saved, StringComparison.Ordinal);
        Assert.Equal(0, second.WriteCount);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("syntax")]
    [InlineData("version")]
    public async Task DockViewLeavesAnUnreadableLayoutFileAsItIsUntilALoadReadsItAndToastsOnceWhy(string failure)
    {
        var bad = failure == "version"
            ? DockModel.ToToml(DockModel.PresetLayout(LayoutPreset.Default, 1600, 900), new AppliedLayout(new LayoutBase(LayoutBaseKind.Preset, "default"), Modified: false))
                .Replace("version = 3", "version = 2", StringComparison.Ordinal)
            : "not = [valid";
        var store = new StubLayoutStore { Stored = bad };
        if (failure == "io") store.ReadError = new IOException("The file is locked by another process.");
        var toasts = new List<EditorToast>();
        using var dock = new DockView(new DockOptions(
            Panels: MakePanels(out _),
            Play: () => PlayState.Stopped,
            Surface: () => null,
            Rebuild: () => { },
            Toast: toasts.Add,
            RequestFrame: () => { },
            Menus: new StubMenuController(),
            Store: () => store,
            SaveDelayMs: 0));

        // The Default layout shows and can change for the session, but the file is never written.
        await dock.LoadAsync();
        Assert.Null(dock.Layout);
        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "vfx"));
        await Task.Delay(100);
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(bad, store.Stored);
        var toast = Assert.Single(toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal(MessageCatalog.EnUs.Format(I18nKeys.ShellFileUnreadable, ("file", "layout.toml")), toast.Text(MessageCatalog.EnUs));
        Assert.Equal(
            failure switch
            {
                "io" => store.ReadError!.Message,
                "syntax" => Assert.ThrowsAny<FormatException>(() => TomlCodec.Parse(bad)).Message,
                _ => "Its layout version is 2; this Editor reads version 3.",
            },
            toast.Detail);

        // The next load that reads the file saves again.
        store.ReadError = null;
        store.Stored = DockModel.ToToml(dock.Layout!, dock.Applied);
        store.NextWrite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await dock.LoadAsync();
        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "default"));
        Assert.Contains("id = \"default\"", await store.NextWrite.Task.WaitAsync(TimeSpan.FromSeconds(2)), StringComparison.Ordinal);
        Assert.Single(toasts);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t\n")]
    public async Task DockViewReadsAnEmptyLayoutFileAsNoSavedLayoutAndSavesOverIt(string empty)
    {
        var store = new StubLayoutStore
        {
            Stored = empty,
            NextWrite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var toasts = new List<EditorToast>();
        using var dock = new DockView(new DockOptions(
            Panels: MakePanels(out _),
            Play: () => PlayState.Stopped,
            Surface: () => null,
            Rebuild: () => { },
            Toast: toasts.Add,
            RequestFrame: () => { },
            Menus: new StubMenuController(),
            Store: () => store,
            SaveDelayMs: 0));

        await dock.LoadAsync();
        Assert.Null(dock.Layout);
        dock.Apply(new LayoutBase(LayoutBaseKind.Preset, "vfx"));
        Assert.Contains("version = 3", await store.NextWrite.Task.WaitAsync(TimeSpan.FromSeconds(2)), StringComparison.Ordinal);
        Assert.Empty(toasts);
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
            Feed: new StubFeed(),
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
            Templates: [new("3d", "3D", "Empty 3D scene", IconName.Mesh)],
            Template: "3d",
            Name: "my-game",
            Location: "~/games",
            Problem: new StartProblem("Already exists", StartProblemLocation.Form),
            Recent: [new("/home/dev/old", "~/old", "old", "2d ago", Exists: false)],
            Hovered: "/home/dev/old",
            OpenKeys: "Ctrl+O",
            Pick: _ => { },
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
