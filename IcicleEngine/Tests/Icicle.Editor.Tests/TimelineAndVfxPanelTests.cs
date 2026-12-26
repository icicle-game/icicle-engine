using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.AnimGraph;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Editor.Vfx;
using Icicle.Render.Particles;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class TimelineAndVfxPanelTests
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

    internal sealed class MemoryLayoutStore : ILayoutStore
    {
        public string? Text { get; set; }
        public Task<string?> ReadAsync() => Task.FromResult(Text);
        public Task WriteAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeAssetCatalogue : IAssetCatalogue
    {
        private readonly Dictionary<string, string> _kindByPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pathByRef = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _idByPath = new(StringComparer.Ordinal);
        private readonly List<Action> _listeners = [];

        public void Add(string kind, string path, string? id = null)
        {
            _kindByPath[path] = kind;
            var reference = $"{kind}:{path}";
            _pathByRef[reference] = path;
            if (id is not null)
            {
                _idByPath[path] = id;
                _pathByRef[$"{kind}:{id}"] = path;
            }
        }

        public void Move(string kind, string oldPath, string newPath)
        {
            _kindByPath.Remove(oldPath);
            _kindByPath[newPath] = kind;
            if (_idByPath.Remove(oldPath, out var id))
            {
                _idByPath[newPath] = id;
                _pathByRef[$"{kind}:{id}"] = newPath;
            }
            _pathByRef[$"{kind}:{oldPath}"] = newPath;
            _pathByRef[$"{kind}:{newPath}"] = newPath;
            NotifyChanged();
        }

        public void Remove(string path)
        {
            if (_kindByPath.Remove(path, out var kind))
            {
                _pathByRef.Remove($"{kind}:{path}");
                if (_idByPath.Remove(path, out var id))
                    _pathByRef.Remove($"{kind}:{id}");
            }
            NotifyChanged();
        }

        public void NotifyChanged()
        {
            foreach (var fn in _listeners) fn();
        }

        public Task PullAsync() => Task.CompletedTask;

        public string? RefOf(string kind, string path) =>
            _idByPath.TryGetValue(path, out var id) ? $"{kind}:{id}" : $"{kind}:{path}";

        public string? PathOf(string reference)
        {
            if (_pathByRef.TryGetValue(reference, out var p)) return p;
            var colon = reference.IndexOf(':', StringComparison.Ordinal);
            return colon >= 0 ? reference[(colon + 1)..] : reference;
        }

        public string NameOf(string path) => Paths.BaseName(path);

        public string? IdOf(string path) => _idByPath.TryGetValue(path, out var id) ? id : null;

        public (string Stem, string Extension) Split(string path)
        {
            var dot = path.LastIndexOf('.');
            return dot <= 0 ? (path, string.Empty) : (path[..dot], path[dot..]);
        }

        public ShownAsset Shown(string reference) => new(Paths.BaseName(PathOf(reference) ?? reference));

        public AssetEntrySummary? AssetOf(string path) =>
            _kindByPath.TryGetValue(path, out var kind) ? new AssetEntrySummary(path, kind) : null;

        public AssetKindLook LookOf(string kind, DesignTokens? tokens = null) =>
            kind == TimelinePanel.ClipKind
                ? new AssetKindLook(IconName.Animation, UiColor.White, "Animation Clip")
                : new AssetKindLook(IconName.Vfx, UiColor.White, "VFX Effect");

        public IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind) =>
            _kindByPath.Where(kv => kv.Value == kind)
                .Select(kv => new QuickPickItem<JsonObject>(
                    kv.Key,
                    new JsonObject { ["path"] = kv.Key },
                    _ => Paths.BaseName(kv.Key)))
                .ToArray();

        public void OnChanged(Action listener) => _listeners.Add(listener);
    }

    private sealed class TestServices(ISelectionStore selection, AppSession main) : IEditorServices
    {
        public ISelectionStore Selection { get; } = selection;
        public string World => main.Id;
        public List<string> Statuses { get; } = [];
        public List<EditorToast> Toasts { get; } = [];

        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            main.CallAsync(method, parameters);

        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T?)));

        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) => Statuses.Add(receipt(MessageCatalog.EnUs));
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    internal static AppSession CreateSession(string id, ISelectionStore selection, Func<string, JsonObject?, Task<JsonNode?>> handler)
    {
        ProtocolSend connect(string _) => async (raw, _) =>
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var reqId = req["id"]!.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var parameters = req["params"] as JsonObject;
            try
            {
                CorePanelTestHarness.EngineSchemas.Check(method, parameters);
                var result = await handler(method, parameters);
                return (string?)new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["result"] = result ?? new JsonObject(),
                }.ToJsonString();
            }
            catch (IcicleError ie)
            {
                return (string?)new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32000,
                        ["message"] = ie.Message,
                        ["data"] = new JsonObject { ["kind"] = ie.Code },
                    },
                }.ToJsonString();
            }
            catch (Exception ex)
            {
                return (string?)new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = reqId,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32000,
                        ["message"] = ex.Message,
                    },
                }.ToJsonString();
            }
        };
        return new AppSession(new AppSessionOptions(id, connect, selection, () => 0.0));
    }

    private static readonly DesignTokens DefaultTokens =
        DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!);

    private static BuildContext CreateBuildContext(EditorCommandRegistry registry, IUiBuildContext? ui = null)
    {
        return new BuildContext(
            DefaultTokens,
            MessageCatalog.EnUs,
            id =>
            {
                var cmd = registry.Get(id);
                var ctx = registry.CreateContext(CommandSource.Button, interactive: false);
                var reason = cmd?.Enabled?.Invoke(ctx)?.Invoke(MessageCatalog.EnUs);
                return new UiTooltip(cmd?.Title(MessageCatalog.EnUs) ?? id, Reason: reason);
            },
            Ui: ui);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Condition was not met before timeout.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AddingAPlayerInTheTimelineCanBeUndoneAndRebuildsThePanelOnTheFrameThread()
    {
        await using var rig = new RealAppRig(AnimationPlugin.Instance);
        var (rebuilds, strays) = (0, 0);
        var panel = new TimelinePanel(new TimelineOptions(
            rig.Main, new FakeAssetCatalogue(), rig.Play, () => rig.Selection.Current, () => rig.Surface, rig.Services.Toast,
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
    public async Task TimelineRegistersAll18CommandsLoadsClipControlsPlaybackAddsKeyAndMakesEditable()
    {
        var selection = new SelectionModel();
        selection.Set(SelectionOps.Of(["hero"]));

        var assets = new FakeAssetCatalogue();
        assets.Add(TimelinePanel.ClipKind, "anims/walk.anim", "a123456789");
        assets.Add(TimelinePanel.ClipKind, "models/hero.glb#run");

        var files = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["anims/walk.anim"] = new JsonObject
            {
                ["duration"] = 1.0,
                ["targetPaths"] = new JsonObject { ["0"] = "Root/Hips" },
                ["channels"] = new JsonArray(
                    new JsonObject
                    {
                        ["target"] = 0,
                        ["path"] = "translation",
                        ["interpolation"] = "linear",
                        ["times"] = new JsonArray(0.0, 0.5, 1.0),
                        ["values"] = new JsonArray(0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 2.0, 0.0),
                    }),
            },
        };
        var generation = 1L;
        var playerClips = new JsonArray("icicle.animationClip:anims/walk.anim", "icicle.animationClip:models/hero.glb#run");
        var previewCalls = new List<double>();
        var clearedPreview = 0;
        var assigned = new List<JsonObject>();
        var found = new List<string>();
        var componentReads = 0;
        var fileAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<JsonNode?> AnswerFileAsync()
        {
            fileAsked.TrySetResult();
            await fileAnswer.Task;
            return new JsonObject
            {
                ["assets"] = new JsonArray(
                    new JsonObject
                    {
                        ["kind"] = TimelinePanel.ClipKind,
                        ["ref"] = "icicle.animationClip:models/hero.glb#run",
                    }),
            };
        }

        var main = CreateSession("main", selection, (method, p) =>
        {
            switch (method)
            {
                case "animation.find_player":
                    found.Add(p!["entity"]!.GetValue<string>());
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["player"] = "hero",
                        ["slots"] = playerClips.DeepClone(),
                        ["sceneInstance"] = "hero",
                        ["scene"] = "icicle.scene:models/hero.glb",
                    });
                case "world.get_components":
                    componentReads++;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["sceneId"] = "hero",
                        ["entity"] = 1,
                        ["components"] = new JsonObject
                        {
                            ["icicle.AnimationPlayer"] = new JsonObject
                            {
                                ["clip"] = playerClips.DeepClone(),
                                ["weight"] = new JsonArray(1.0, 0.0),
                            },
                        },
                    });
                case "asset.file":
                    return AnswerFileAsync();
                case "asset.load":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "asset.info":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = p!["ref"]!.DeepClone(),
                        ["pending"] = false,
                        ["generation"] = generation,
                    });
                case "asset.read":
                    var path = p!["path"]!.GetValue<string>();
                    return Task.FromResult<JsonNode?>(new JsonObject { ["json"] = files[path].DeepClone() });
                case "asset.write":
                    var wPath = p!["path"]!.GetValue<string>();
                    if (p["create"] is JsonValue cv && cv.TryGetValue<bool>(out var create) && create && files.ContainsKey(wPath))
                        throw new IcicleError(IcicleErrorCodes.Conflict, "exists");
                    files[wPath] = (JsonObject)p["json"]!.DeepClone();
                    generation++;
                    assets.Add(TimelinePanel.ClipKind, wPath);
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["reloaded"] = new JsonArray(
                            new JsonObject { ["ref"] = $"{TimelinePanel.ClipKind}:{wPath}", ["generation"] = generation }),
                    });
                case "animation.clip_channels":
                    var cRef = p!["clip"]!.GetValue<string>();
                    if (cRef.Contains("hero.glb#run", StringComparison.Ordinal))
                    {
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["duration"] = 0.5,
                            ["channels"] = new JsonArray(
                                new JsonObject
                                {
                                    ["target"] = 0,
                                    ["path"] = "rotation",
                                    ["interpolation"] = "linear",
                                    ["times"] = new JsonArray(0.0, 0.5),
                                    ["values"] = new JsonArray(0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0),
                                }),
                        });
                    }
                    var doc = (JsonObject)files["anims/walk.anim"].DeepClone();
                    if (p["at"] is not null && doc["channels"] is JsonArray ca && ca[0] is JsonObject ch0)
                        ch0["value"] = new JsonArray(0.0, 0.5, 0.0);
                    return Task.FromResult<JsonNode?>(doc);
                case "animation.preview":
                    previewCalls.Add(p!["time"]!.GetValue<double>());
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "animation.clear_preview":
                    clearedPreview++;
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "animation.assign_clip":
                    assigned.Add((JsonObject)p!.DeepClone());
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["slot"] = 2,
                        ["inverse"] = new JsonArray(new JsonObject
                        {
                            ["op"] = "mutate",
                            ["entity"] = "hero",
                            ["components"] = new JsonObject
                            {
                                ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonObject { ["2"] = "" } },
                            },
                        }),
                    });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });
        var game = CreateSession("play", selection, (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);

        UiSurface? surface = null;
        var panel = new TimelinePanel(new TimelineOptions(
            Main: main,
            Assets: assets,
            Play: CorePanelTestHarness.Play(main, game),
            Selection: () => selection.Current,
            Surface: () => surface,
            Toast: _ => { },
            Rebuild: () => { },
            RequestFrame: () => { }));
        panel.Register(registry);

        var expectedCommands = new[]
        {
            "timeline.toggle-playback", "timeline.toggle-loop",
            "timeline.previous-frame", "timeline.next-frame",
            "timeline.back-ten-frames", "timeline.forward-ten-frames",
            "timeline.first-frame", "timeline.last-frame",
            "timeline.previous-key", "timeline.next-key",
            "timeline.frame-all", "timeline.add-key", "timeline.delete-keys",
            "timeline.pick-clip", "timeline.make-editable",
            "timeline.add-player", "timeline.seek", "timeline.assign-clip",
        };
        foreach (var id in expectedCommands)
            Assert.NotNull(registry.Get(id));

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:timeline", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 640, height: 220);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        // Nothing shows until both animation.find_player and asset.file have answered. The read resumes only when
        // the test drains the pump, as on the Editor's main thread, so no build runs while it lands.
        var pump = new EditorTaskPump();
        pump.RunScoped(() => panel.Frame(default));
        await fileAsked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        pump.Drain();
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        Assert.Equal(["hero"], found);
        Assert.Null(panel.State().Clip);
        Assert.Null(tree.FindKey("timeline-tracks"));
        fileAnswer.SetResult();
        await WaitUntilAsync(() =>
        {
            pump.Drain();
            return panel.State().Clip is not null;
        });

        // Resolve target and load walk.anim.
        await WaitUntilAsync(() =>
        {
            pump.Drain();
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
            return tree.FindKey("timeline-tracks") is not null;
        });
        // The selection's Player and Scene Instance come from one animation.find_player call.
        Assert.Equal(["hero"], found);
        Assert.Equal(0, componentReads);

        // Two consecutive unchanged frames must pass boundary checks.
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        // Seek, key stepping, loop toggle, and playback advance.
        Assert.True((await registry.RunAsync("timeline.next-key")).Ok);
        Assert.Equal(0.5, panel.State().Time, 6);
        Assert.True((await registry.RunAsync("timeline.previous-key")).Ok);
        Assert.Equal(0.0, panel.State().Time, 6);
        Assert.True((await registry.RunAsync("timeline.seek", new JsonObject { ["time"] = 0.25 })).Ok);
        Assert.Equal(0.25, panel.State().Time, 6);
        Assert.False((await registry.RunAsync("timeline.seek", new JsonObject { ["time"] = -1.0 })).Ok);

        // Add key at 0.25 (snapped to nearest 30fps frame) commits through AssetDocument.
        Assert.True((await registry.RunAsync("timeline.add-key")).Ok);
        var savedTimes = files["anims/walk.anim"]["channels"]![0]!["times"]!.AsArray();
        Assert.Equal(4, savedTimes.Count);

        // Playback loops past duration.
        Assert.True((await registry.RunAsync("timeline.toggle-playback")).Ok);
        Assert.True(panel.State().Playing);
        panel.Frame(default(PanelFrame) with { Dt = 0.9 });
        Assert.True(panel.State().Time is >= 0.0 and < 1.0);
        Assert.True((await registry.RunAsync("timeline.toggle-loop")).Ok);
        Assert.False(panel.State().Loop);

        // Send pose preview invoked.
        await WaitUntilAsync(() => previewCalls.Count > 0);

        // Pick imported read-only clip and copy it with timeline.make-editable.
        Assert.True((await registry.RunAsync("timeline.pick-clip", new JsonObject
        {
            ["clip"] = "icicle.animationClip:models/hero.glb#run",
        })).Ok);
        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            var ctx = registry.CreateContext(CommandSource.Button, interactive: false);
            return registry.Get("timeline.make-editable")!.Enabled!(ctx) is null;
        });

        var made = await registry.RunAsync("timeline.make-editable");
        Assert.True(made.Ok);
        Assert.Equal("models/hero-run.anim", made.Result!.AsObject()["path"]!.GetValue<string>());
        Assert.True(files.ContainsKey("models/hero-run.anim"));
        Assert.True(clearedPreview > 0);

        // Making the same clip editable again leaves the first copy, with what was edited in it.
        files["models/hero-run.anim"]["duration"] = 9.0;
        await registry.RunAsync("timeline.pick-clip", new JsonObject { ["clip"] = "icicle.animationClip:models/hero.glb#run" });
        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            return registry.Get("timeline.make-editable")!.Enabled!(registry.CreateContext(CommandSource.Button, interactive: false)) is null;
        });
        var again = await registry.RunAsync("timeline.make-editable");
        Assert.Equal("models/hero-run-2.anim", again.Result!["path"]!.GetValue<string>());
        Assert.Equal(9.0, files["models/hero-run.anim"]["duration"]!.GetValue<double>());

        // Assigning a clip is one animation.assign_clip call whose inverse lands on the Undo stack.
        var depth = main.Undo.Depth;
        Assert.True((await registry.RunAsync("timeline.assign-clip", new JsonObject
        {
            ["clip"] = "icicle.animationClip:models/hero.glb#run",
        })).Ok);
        var call = Assert.Single(assigned);
        Assert.Equal("icicle.animationClip:models/hero.glb#run", call["clip"]!.GetValue<string>());
        Assert.NotNull(call["entity"]);
        Assert.Equal(depth + 1, main.Undo.Depth);
    }

    [Fact]
    public async Task VfxGraphRegistersAll8CommandsEditsNodesWiresPersistsPlacesAndChecksBoundaries()
    {
        var selection = new SelectionModel();
        var assets = new FakeAssetCatalogue();
        assets.Add(VfxGraphPanel.VfxKind, "fx/sparks.vfx", "v123456789");

        var doc = new JsonObject
        {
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
        var generation = 1L;
        const string currentPath = "fx/sparks.vfx";

        var main = CreateSession("main", selection, (method, p) =>
        {
            switch (method)
            {
                case "asset.load":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "asset.info":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = $"{VfxGraphPanel.VfxKind}:{currentPath}",
                        ["state"] = "ready",
                        ["pending"] = false,
                        ["generation"] = generation,
                        ["details"] = doc.DeepClone(),
                    });
                case "asset.read":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["json"] = doc.DeepClone() });
                case "asset.write":
                    doc = (JsonObject)p!["json"]!.DeepClone();
                    generation++;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["reloaded"] = new JsonArray(
                            new JsonObject { ["ref"] = $"{VfxGraphPanel.VfxKind}:{currentPath}", ["generation"] = generation }),
                    });
                case "asset.preview":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });

        var store = new MemoryLayoutStore();
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.vfx-graph",
            static m => m.Get("panels", "vfxGraph"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));

        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new StubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: () => 0.0,
            Store: () => store));
        panel.Register(registry);

        var expectedCommands = new[]
        {
            "vfx.open", "vfx.new", "vfx.add-node", "vfx.delete",
            "vfx.move-node", "vfx.connect", "vfx.disconnect", "vfx.frame-all",
        };
        foreach (var id in expectedCommands)
            Assert.NotNull(registry.Get(id));

        await panel.OpenedAsync();
        Assert.True((await registry.RunAsync("vfx.open", new JsonObject { ["path"] = "fx/sparks.vfx" })).Ok);

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 960, height: 480);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
            return panel.State().Nodes.Length == 4;
        });

        // Two consecutive unchanged frames pass boundary memoization check.
        panel.Frame(default);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        Assert.Equal("fx/sparks.vfx", panel.State().Path);
        Assert.NotNull(tree.FindKey("node:0:spawn"));

        // Add collision to emitter 0 and a second emitter.
        Assert.True((await registry.RunAsync("vfx.add-node", new JsonObject { ["node"] = "collision", ["emitter"] = 0 })).Ok);
        Assert.Contains("0:collision", panel.State().Nodes);
        Assert.True((await registry.RunAsync("vfx.add-node", new JsonObject { ["node"] = "emitter" })).Ok);
        Assert.Contains("1:spawn", panel.State().Nodes);

        // Connect 0:collision.collision -> 1:spawn.trigger; reverse connection rejected due to cycle.
        Assert.True((await registry.RunAsync("vfx.connect", new JsonObject
        {
            ["from"] = "0:collision.collision",
            ["to"] = "1:spawn.trigger",
        })).Ok);
        var cycleRes = await registry.RunAsync("vfx.connect", new JsonObject
        {
            ["from"] = "1:forces.death",
            ["to"] = "0:spawn.trigger",
        });
        Assert.False(cycleRes.Ok);
        Assert.Contains("cycle", cycleRes.Message, StringComparison.OrdinalIgnoreCase);

        // Disconnect emitter 1 removes subEmitter wire.
        Assert.True((await registry.RunAsync("vfx.disconnect", new JsonObject { ["emitter"] = 1 })).Ok);
        Assert.Null(VfxGraphModel.ValueAt(VfxGraphModel.EmittersOf(doc)[1], "spawn", "subEmitter"));

        // Move node persists TOML to layout store and survives reload.
        Assert.True((await registry.RunAsync("vfx.move-node", new JsonObject
        {
            ["node"] = "0:spawn",
            ["x"] = 123.4,
            ["y"] = 246.6,
        })).Ok);
        Assert.Equal(new VfxVec2(123.0, 247.0), panel.GetNodePosition("0:spawn"));
        Assert.False(string.IsNullOrWhiteSpace(store.Text));

        // Selecting a node via pointer down opens the parameter sidebar.
        var canvasNode = tree.FindKey("vfx-canvas")!;
        var screenPos = VfxGraphModel.ToScreen(
            VfxGraphModel.Framed(VfxGraphModel.BuildGraph(doc).Nodes, panel.GetNodePosition, canvasNode.Width, canvasNode.Height),
            panel.GetNodePosition("0:spawn"));
        Assert.True((await registry.RunAsync("vfx.frame-all")).Ok);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        canvasNode = tree.FindKey("vfx-canvas")!;
        canvasNode.Node.OnPointerDown!(new UiPointerEvent(
            canvasNode.Id,
            canvasNode.Id,
            canvasNode.Id,
            canvasNode.X + screenPos.X + 20.0,
            canvasNode.Y + screenPos.Y + 12.0,
            0,
            InputModifier.None,
            1,
            static () => { },
            static _ => { }));
        canvasNode.Node.OnPointerUp!(new UiPointerEvent(
            canvasNode.Id,
            canvasNode.Id,
            canvasNode.Id,
            canvasNode.X + screenPos.X + 20.0,
            canvasNode.Y + screenPos.Y + 12.0,
            0,
            InputModifier.None,
            1,
            static () => { },
            static _ => { }));
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        Assert.NotNull(tree.FindKey("vfx-node"));
        // The sidebar narrowed the canvas; a build before the next frame still draws the grid for the canvas it reads.
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        // Delete emitter 1 and undo restores it.
        Assert.True((await registry.RunAsync("vfx.delete", new JsonObject
        {
            ["nodes"] = JsonUtil.StringArray(["1:spawn"]),
        })).Ok);
        Assert.DoesNotContain("1:spawn", panel.State().Nodes);
        Assert.True(main.Undo.CanUndo);
        await main.Undo.UndoAsync();
        Assert.Contains("1:spawn", panel.State().Nodes);

        // Non-deletable shape node is rejected by vfx.delete.
        var badDelete = await registry.RunAsync("vfx.delete", new JsonObject
        {
            ["nodes"] = JsonUtil.StringArray(["0:shape"]),
        });
        Assert.False(badDelete.Ok);
    }

    [Fact]
    public async Task VfxGraphEmptyStateListsProjectVfxAssetsAndHandlesAssetsChangedWithoutStaleBoundary()
    {
        var selection = new SelectionModel();
        var assets = new FakeAssetCatalogue();
        var doc = VfxGraphModel.DefaultDocument();
        var main = CreateSession("main", selection, (method, _) => method switch
        {
            "asset.info" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["ref"] = $"{VfxGraphPanel.VfxKind}:fx/sparks.vfx",
                ["state"] = "ready",
                ["pending"] = false,
                ["generation"] = 1L,
                ["details"] = doc.DeepClone(),
            }),
            "asset.read" => Task.FromResult<JsonNode?>(new JsonObject { ["json"] = doc.DeepClone() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });

        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.vfx-graph",
            static m => m.Get("panels", "vfxGraph"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));

        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new StubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: () => 0.0));
        panel.Register(registry);
        await panel.OpenedAsync();

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 800, height: 320);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        // Initial empty state with zero project assets.
        panel.Frame(default);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        Assert.NotNull(tree.FindKey("vfx-empty"));
        Assert.Null(tree.FindKey("vfx-project:fx/sparks.vfx"));

        // Assets arrive while _open is still null: must bump version and not throw stale boundary.
        assets.Add(VfxGraphPanel.VfxKind, "fx/sparks.vfx", "v123456789");
        assets.Add(VfxGraphPanel.VfxKind, "fx/fire.vfx", "v987654321");
        assets.NotifyChanged();

        panel.Frame(default);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        // Repeat unchanged frame under CheckBoundaries = true.
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        var sparksBtn = tree.FindKey("vfx-project:fx/sparks.vfx");
        Assert.NotNull(sparksBtn);
        Assert.NotNull(tree.FindKey("vfx-project:fx/fire.vfx"));

        // Clicking a listed project VFX asset opens it via vfx.open.
        sparksBtn!.Node.OnClick!(new UiPointerEvent(
            sparksBtn.Id, sparksBtn.Id, sparksBtn.Id, 0, 0, 0, InputModifier.None, 1, static () => { }, static _ => { }));
        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            return string.Equals(panel.State().Path, "fx/sparks.vfx", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task VfxGraphFollowsTheEffectOfTheActiveEntitysParticleSystem()
    {
        var selection = new SelectionModel();
        var assets = new FakeAssetCatalogue();
        assets.Add(VfxGraphPanel.VfxKind, "fx/sparks.vfx", "v123456789");
        assets.Add(VfxGraphPanel.VfxKind, "fx/fire.vfx", "v987654321");

        var effectsByEntity = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ps_empty"] = string.Empty,
            ["ps_sparks"] = "icicle.vfx:v123456789",
            ["ps_fire"] = "icicle.vfx:v987654321",
        };
        var doc = VfxGraphModel.DefaultDocument();

        var main = CreateSession("main", selection, (method, p) =>
        {
            switch (method)
            {
                case "world.get_components":
                    var eid = p!["entity"]!.GetValue<string>();
                    var comps = new JsonObject();
                    if (effectsByEntity.TryGetValue(eid, out var eff))
                        comps["icicle.ParticleSystem"] = new JsonObject { ["effect"] = eff ?? string.Empty };
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["sceneId"] = eid,
                        ["components"] = comps,
                    });
                case "asset.info":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = p!["ref"]!.DeepClone(),
                        ["state"] = "ready",
                        ["pending"] = false,
                        ["generation"] = 1L,
                        ["details"] = doc.DeepClone(),
                    });
                case "asset.read":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["json"] = doc.DeepClone() });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });
        var game = CreateSession("play", selection, (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));

        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.vfx-graph",
            static m => m.Get("panels", "vfxGraph"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));

        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new StubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: () => 0.0,
            Selection: () => selection.Current,
            Play: CorePanelTestHarness.Play(main, game)));
        panel.Register(registry);
        await panel.OpenedAsync();

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 960, height: 480);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        void PumpUi()
        {
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }

        // Selecting an Entity with unassigned ParticleSystem shows contextual empty state.
        selection.Set(SelectionOps.Of(["ps_empty"]));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            var msgNode = tree.FindKey("message");
            return string.Equals(msgNode?.Node.Text?.Text, MessageCatalog.EnUs.Get(I18nKeys.VfxNoEffectAssigned), StringComparison.Ordinal);
        });
        Assert.Null(panel.State().Path);
        PumpUi();

        // Selecting an Entity with assigned ParticleSystem auto-opens its .vfx.
        selection.Set(SelectionOps.Of(["ps_sparks"]));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return string.Equals(panel.State().Path, "fx/sparks.vfx", StringComparison.Ordinal) &&
                tree.FindKey("node:0:spawn") is not null;
        });

        // With a .vfx open by hand, the toolbar offers the selected entity's other effect.
        Assert.True((await registry.RunAsync("vfx.open", new JsonObject { ["path"] = "fx/sparks.vfx" })).Ok);
        selection.Set(SelectionOps.Of(["ps_fire"]));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return tree.FindKey("entity-effect") is not null;
        });
        Assert.Equal("fx/sparks.vfx", panel.State().Path);

        // Clicking the toolbar entity-effect button switches explicitly to the selected entity's effect.
        var switchBtn = tree.FindKey("entity-effect")!;
        switchBtn.Node.OnClick!(new UiPointerEvent(
            switchBtn.Id, switchBtn.Id, switchBtn.Id, 0, 0, 0, InputModifier.None, 1, static () => { }, static _ => { }));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return string.Equals(panel.State().Path, "fx/fire.vfx", StringComparison.Ordinal);
        });

        // Component change notification re-reads active entity when graph is closed.
        await panel.OpenedAsync();
        selection.Set(SelectionOps.Of(["ps_empty"]));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return tree.FindKey("vfx-empty") is not null &&
                string.Equals(tree.FindKey("message")?.Node.Text?.Text, MessageCatalog.EnUs.Get(I18nKeys.VfxNoEffectAssigned), StringComparison.Ordinal);
        });
        effectsByEntity["ps_empty"] = "icicle.vfx:v123456789";
        panel.WorldChanged(main, new HashSet<string>(StringComparer.Ordinal) { "icicle.ParticleSystem" });
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return string.Equals(panel.State().Path, "fx/sparks.vfx", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task VfxGraphNewCommandCreatesAssignsOpensAndListsRecentAfterReload()
    {
        var selection = new SelectionModel();
        selection.Set(SelectionOps.Of(["ps_empty"]));
        var assets = new FakeAssetCatalogue();
        assets.Add(VfxGraphPanel.VfxKind, "Assets/existing.vfx", "e123456789");

        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Assets/existing.vfx"] = VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument()),
        };
        var entityEffect = string.Empty;
        var worldApplyOps = new List<JsonObject>();
        var writePayloads = new List<JsonObject>();

        var main = CreateSession("main", selection, (method, p) =>
        {
            switch (method)
            {
                case "world.get_components":
                    var eid = p!["entity"]!.GetValue<string>();
                    var comps = new JsonObject();
                    if (string.Equals(eid, "ps_empty", StringComparison.Ordinal))
                        comps["icicle.ParticleSystem"] = new JsonObject { ["effect"] = entityEffect };
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["sceneId"] = eid,
                        ["components"] = comps,
                    });
                case "world.apply":
                    if (p?["ops"] is JsonArray ops)
                    {
                        foreach (var item in ops)
                        {
                            if (item is JsonObject op)
                            {
                                worldApplyOps.Add((JsonObject)op.DeepClone());
                                var eff = op["components"]?["icicle.ParticleSystem"]?["effect"]?.GetValue<string>();
                                if (eff is not null) entityEffect = eff;
                            }
                        }
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["inverse"] = new JsonArray() });
                case "asset.write":
                    writePayloads.Add((JsonObject)p!.DeepClone());
                    var wPath = p["path"]!.GetValue<string>();
                    if (JsonNodeHelpers.TryGetBool(p["create"], out var create) && create && files.ContainsKey(wPath))
                        throw new IcicleError(IcicleErrorCodes.Conflict, "exists");
                    var text = p["text"]!.GetValue<string>();
                    files[wPath] = text;
                    assets.Add(VfxGraphPanel.VfxKind, wPath);
                    return Task.FromResult<JsonNode?>(new JsonObject { ["path"] = wPath });
                case "asset.info":
                    var r = p!["ref"]!.GetValue<string>();
                    var ip = assets.PathOf(r)!;
                    var parsed = VfxGraphModel.ParseToml(files[ip]);
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = r,
                        ["state"] = "ready",
                        ["pending"] = false,
                        ["generation"] = 1L,
                        ["details"] = parsed,
                    });
                case "asset.read":
                    var rp = p!["path"]!.GetValue<string>();
                    return Task.FromResult<JsonNode?>(new JsonObject { ["json"] = VfxGraphModel.ParseToml(files[rp]) });
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });

        var store = new MemoryLayoutStore();
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.vfx-graph",
            static m => m.Get("panels", "vfxGraph"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));

        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new StubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: () => 0.0,
            Store: () => store,
            Selection: () => selection.Current,
            RelistAssets: () => { assets.NotifyChanged(); return Task.CompletedTask; },
            AssetsDir: () => "Assets"));
        panel.Register(registry);
        await panel.OpenedAsync();

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 960, height: 480);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        void PumpUi()
        {
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }

        // Unassigned ParticleSystem entity displays contextual New & Assign VFX primary action.
        await WaitUntilAsync(() =>
        {
            PumpUi();
            var newBtn = tree.FindKey("vfx.new");
            return newBtn is not null &&
                string.Equals(newBtn.Node.Name, MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign), StringComparison.Ordinal);
        });

        // Running vfx.new writes canonical TOML with create: true, assigns to entity, opens it, and persists recent.
        var first = await registry.RunAsync("vfx.new");
        Assert.True(first.Ok);
        Assert.Equal("Assets/new-vfx.vfx", first.Result!.AsObject()["path"]!.GetValue<string>());
        Assert.Single(writePayloads);
        Assert.True(writePayloads[0]["create"]!.GetValue<bool>());
        var writtenToml = writePayloads[0]["text"]!.GetValue<string>();
        var parsedEffect = VfxAsset.ParseToml(writtenToml);
        Assert.Equal(VfxAsset.FormatV1, parsedEffect.Format);
        Assert.Single(worldApplyOps);
        Assert.Equal("icicle.vfx:Assets/new-vfx.vfx", entityEffect);
        Assert.Equal("Assets/new-vfx.vfx", panel.State().Path);

        await WaitUntilAsync(() =>
        {
            PumpUi();
            return panel.State().Nodes.Length == 4;
        });

        // Second vfx.new picks unique suffix and leaves already-assigned entity effect untouched.
        panel.WorldChanged(main, new HashSet<string>(StringComparer.Ordinal) { "icicle.ParticleSystem" });
        for (var i = 0; i < 4; i++)
        {
            PumpUi();
            await Task.Delay(5);
        }

        var second = await registry.RunAsync("vfx.new");
        Assert.True(second.Ok);
        Assert.Equal("Assets/new-vfx-2.vfx", second.Result!.AsObject()["path"]!.GetValue<string>());
        Assert.Single(worldApplyOps);
        Assert.Equal("Assets/new-vfx-2.vfx", panel.State().Path);
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return panel.State().Nodes.Length == 4;
        });
        // Reload via OpenedAsync with empty selection: the panel lists the recent graphs.
        selection.Set(SelectionOps.Empty);
        await panel.OpenedAsync();
        PumpUi();
        PumpUi();
        Assert.NotNull(tree.FindKey("vfx-recent:Assets/new-vfx-2.vfx"));
        Assert.NotNull(tree.FindKey("vfx-recent:Assets/new-vfx.vfx"));
        Assert.Null(tree.FindKey("vfx-project:Assets/new-vfx.vfx"));
        Assert.NotNull(tree.FindKey("vfx-project:Assets/existing.vfx"));

        // Clicking a Recent item opens it via vfx.open.
        var recentBtn = tree.FindKey("vfx-recent:Assets/new-vfx-2.vfx")!;
        recentBtn.Node.OnClick!(new UiPointerEvent(
            recentBtn.Id, recentBtn.Id, recentBtn.Id, 0, 0, 0, InputModifier.None, 1, static () => { }, static _ => { }));
        await WaitUntilAsync(() =>
        {
            PumpUi();
            return string.Equals(panel.State().Path, "Assets/new-vfx-2.vfx", StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task VfxGraphStartEmptyPlayStopToggleDoesNotTriggerStaleBoundary()
    {
        var selection = new SelectionModel();
        selection.Set(SelectionOps.Of(["ps_empty"]));
        var assets = new FakeAssetCatalogue();

        var main = CreateSession("main", selection, (method, p) =>
        {
            if (string.Equals(method, "world.get_components", StringComparison.Ordinal))
            {
                var eid = p!["entity"]!.GetValue<string>();
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["sceneId"] = eid,
                    ["components"] = new JsonObject
                    {
                        ["icicle.ParticleSystem"] = new JsonObject { ["effect"] = "" },
                    },
                });
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        });

        var play = new CorePanelTestHarness.PlayDriver(main, main);
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            Main: main,
            Assets: assets,
            Fields: fields,
            Menus: new StubMenuController(),
            Surface: () => surface,
            Run: (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            Status: fn => services.Status(fn),
            Toast: t => services.Toast(t),
            Rebuild: () => { },
            Now: () => 0.0,
            Selection: () => selection.Current,
            Play: play.Session));
        panel.Register(registry);
        await panel.OpenedAsync();

        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 960, height: 480);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        void PumpUi()
        {
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
        }

        // Initial stopped state with unassigned ParticleSystem shows "New & Assign VFX".
        await WaitUntilAsync(() =>
        {
            PumpUi();
            var btn = tree.FindKey("vfx.new");
            return btn is not null &&
                string.Equals(btn.Node.Name, MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign), StringComparison.Ordinal);
        });

        // Toggling Playing false -> true updates button label to "New VFX" without stale BuildBoundary.
        await play.ToggleAsync();
        for (var i = 0; i < 4; i++)
        {
            PumpUi();
            await Task.Delay(5);
        }
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.VfxNew), tree.FindKey("vfx.new")!.Node.Name);

        // Toggling Playing true -> false updates button label back to "New & Assign VFX" without stale BuildBoundary.
        await play.ToggleAsync();
        for (var i = 0; i < 4; i++)
        {
            PumpUi();
            await Task.Delay(5);
        }
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.VfxNewAndAssign), tree.FindKey("vfx.new")!.Node.Name);

        // Toggling Playing before Frame() also updates Version cleanly when UiTree rebuilds first.
        await play.ToggleAsync();
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        Assert.Equal(MessageCatalog.EnUs.Get(I18nKeys.VfxNew), tree.FindKey("vfx.new")!.Node.Name);
    }

    [Fact]
    public async Task VfxGraphCancelGesturesPutsADraggedNodeBackAndCommitsNothing()
    {
        var selection = new SelectionModel();
        var assets = new FakeAssetCatalogue();
        assets.Add(VfxGraphPanel.VfxKind, "fx/sparks.vfx");
        var doc = VfxGraphModel.DefaultDocument();
        var main = CreateSession("main", selection, (method, _) => Task.FromResult<JsonNode?>(method switch
        {
            "asset.info" => new JsonObject
            {
                ["ref"] = $"{VfxGraphPanel.VfxKind}:fx/sparks.vfx",
                ["state"] = "ready",
                ["pending"] = false,
                ["generation"] = 1L,
                ["details"] = doc.DeepClone(),
            },
            "asset.read" => new JsonObject { ["json"] = doc.DeepClone() },
            _ => new JsonObject(),
        }));
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        registry.Register(new EditorCommand(
            "panel.focus.vfx-graph",
            static m => m.Get("panels", "vfxGraph"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));
        UiSurface? surface = null;
        VfxGraphPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new VfxGraphPanel(new VfxGraphOptions(
            main, assets, fields, new StubMenuController(), () => surface,
            (id, src) => { _ = registry.RunAsync(id, null, src, interactive: true); },
            fn => services.Status(fn), t => services.Toast(t), () => { }, () => 0.0));
        panel.Register(registry);
        await panel.OpenedAsync();
        Assert.True((await registry.RunAsync("vfx.open", new JsonObject { ["path"] = "fx/sparks.vfx" })).Ok);
        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:vfx-graph", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 960, height: 480);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);
        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            tree.Invalidate();
            tree.Build();
            tree.Layout();
            return tree.FindKey("node:0:spawn") is not null;
        });

        var before = panel.GetNodePosition("0:spawn");
        var canvas = tree.FindKey("vfx-canvas")!;
        var at = VfxGraphModel.ToScreen(
            VfxGraphModel.Framed(VfxGraphModel.BuildGraph(doc).Nodes, panel.GetNodePosition, canvas.Width, canvas.Height),
            before);
        UiPointerEvent Pointer(double dx) => new(
            canvas.Id, canvas.Id, canvas.Id, canvas.X + at.X + 20.0 + dx, canvas.Y + at.Y + 12.0, 0,
            InputModifier.None, 1, static () => { }, static _ => { });
        canvas.Node.OnPointerDown!(Pointer(0.0));
        canvas.Node.OnDrag!(new UiDragEvent(Pointer(80.0), 80.0, 0.0, 0.0, 0.0));
        Assert.NotEqual(before, panel.GetNodePosition("0:spawn"));

        await panel.CancelGesturesAsync();
        Assert.Equal(before, panel.GetNodePosition("0:spawn"));
        canvas.Node.OnPointerUp!(Pointer(80.0));
        Assert.Equal(before, panel.GetNodePosition("0:spawn"));
        Assert.False(main.Undo.CanUndo);
    }

    [Fact]
    public void ToolPanelsRegisterEveryCommandDescribedInEnUsCatalog()
    {
        var selection = new SelectionModel();
        var main = CreateSession("main", selection, (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var game = CreateSession("play", selection, (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        var assets = new FakeAssetCatalogue();
        var menus = new StubMenuController();
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));

        new Console.ConsolePanel(new Console.ConsoleOptions(_ => main.Cache, () => false, () => null, menus, () => { }, () => { })).Register(registry);
        new Profiler.ProfilerPanel(new Profiler.ProfilerOptions(() => main, () => { })).Register(registry);
        new TimelinePanel(new TimelineOptions(main, assets, CorePanelTestHarness.Play(main, game), () => selection.Current, () => null, _ => { }, () => { }, () => { })).Register(registry);
        new VfxGraphPanel(new VfxGraphOptions(main, assets, fields, menus, () => null, (_, _) => { }, _ => { }, _ => { }, () => { }, () => 0.0)).Register(registry);
        new AnimGraphPanel(new AnimGraphOptions(main, assets, fields, menus, () => null, (_, _) => { }, _ => { }, () => { }, () => 0.0)).Register(registry);

        var registered = registry.List().Select(static c => c.Id).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(44, registered.Length);

        var prefixes = new[] { "console.", "profiler.", "timeline.", "vfx.", "animgraph." };
        foreach (var id in registered)
            Assert.True(MessageCatalog.EnUs.TryGet("descriptions", id, out var desc) && !string.IsNullOrWhiteSpace(desc), $"Missing description for {id}");

        var described = MessageCatalog.EnUs.KeyOrder("descriptions")
            .Where(k => prefixes.Any(p => k.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(described, registered);
    }

    [Fact]
    public async Task TimelinePanelPreservesAnimationEventsLosslesslyAcrossKeyframeEdits()
    {
        var selection = new SelectionModel();
        selection.Set(SelectionOps.Of(["hero"]));

        var assets = new FakeAssetCatalogue();
        assets.Add(TimelinePanel.ClipKind, "anims/walk.anim", "ev12345678");

        var initialEvents = new JsonArray(
            (JsonNode)new JsonObject
            {
                ["time"] = 0.25,
                ["name"] = "footstep",
                ["payload"] = "left",
                ["value"] = 1.5,
            },
            (JsonNode)new JsonObject
            {
                ["time"] = 0.75,
                ["name"] = "hit",
            });

        var files = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["anims/walk.anim"] = new JsonObject
            {
                ["duration"] = 1.0,
                ["targetPaths"] = new JsonObject { ["0"] = "Root/Hips" },
                ["channels"] = new JsonArray(
                    (JsonNode)new JsonObject
                    {
                        ["target"] = 0,
                        ["path"] = "translation",
                        ["interpolation"] = "linear",
                        ["times"] = new JsonArray(0.0, 1.0),
                        ["values"] = new JsonArray(0.0, 0.0, 0.0, 0.0, 2.0, 0.0),
                    }),
                ["events"] = initialEvents.DeepClone(),
            },
        };
        var generation = 1L;
        JsonObject? writtenClip = null;

        var main = CreateSession("main", selection, (method, p) =>
        {
            switch (method)
            {
                case "animation.find_player":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["player"] = "hero",
                        ["slots"] = new JsonArray("icicle.animationClip:anims/walk.anim"),
                        ["sceneInstance"] = null,
                        ["scene"] = null,
                    });
                case "asset.load":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "asset.info":
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["ref"] = p!["ref"]!.DeepClone(),
                        ["pending"] = false,
                        ["generation"] = generation,
                    });
                case "asset.read":
                    return Task.FromResult<JsonNode?>(new JsonObject { ["json"] = files[p!["path"]!.GetValue<string>()].DeepClone() });
                case "asset.write":
                {
                    var wPath = p!["path"]!.GetValue<string>();
                    writtenClip = (JsonObject)p["json"]!.DeepClone();
                    files[wPath] = (JsonObject)writtenClip.DeepClone();
                    generation++;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["reloaded"] = new JsonArray(
                            (JsonNode)new JsonObject { ["ref"] = $"{TimelinePanel.ClipKind}:{wPath}", ["generation"] = generation }),
                    });
                }
                case "animation.clip_channels":
                {
                    var doc = (JsonObject)files["anims/walk.anim"].DeepClone();
                    if (p!["at"] is not null && doc["channels"] is JsonArray ca && ca[0] is JsonObject ch0)
                        ch0["value"] = new JsonArray(0.0, 1.0, 0.0);
                    return Task.FromResult<JsonNode?>(doc);
                }
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        });

        var game = CreateSession("play", selection, (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var services = new TestServices(selection, main);
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        var panel = new TimelinePanel(new TimelineOptions(
            Main: main,
            Assets: assets,
            Play: CorePanelTestHarness.Play(main, game),
            Selection: () => selection.Current,
            Surface: () => null,
            Toast: _ => { },
            Rebuild: () => { },
            RequestFrame: () => { }));
        panel.Register(registry);

        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            return panel.State().Clip is not null;
        });

        // Wait until clip document is decoded and ready, then add a keyframe at t = 0.5.
        await registry.RunAsync("timeline.seek", new JsonObject { ["time"] = 0.5 });
        await WaitUntilAsync(() =>
        {
            panel.Frame(default);
            return registry.Get("timeline.add-key")!.Enabled!(registry.CreateContext(CommandSource.Protocol, false)) is null;
        });

        var added = await registry.RunAsync("timeline.add-key");
        Assert.True(added.Ok, added.Message);
        Assert.NotNull(writtenClip);

        // Keyframe was inserted AND every authored [[events]] entry is preserved identically.
        var channels = writtenClip!["channels"]!.AsArray();
        Assert.Equal(3, channels[0]!.AsObject()["times"]!.AsArray().Count);

        var preservedEvents = writtenClip["events"] as JsonArray;
        Assert.NotNull(preservedEvents);
        Assert.True(JsonNode.DeepEquals(initialEvents, preservedEvents), $"Expected events {initialEvents}, got {preservedEvents}");

        // Round-trip through AnimationCodec TOML to confirm valid [[events]] emission.
        var parsedClip = AnimationCodec.FromJson(writtenClip, "anims/walk.anim");
        Assert.NotNull(parsedClip.Events);
        Assert.Equal(2, parsedClip.Events!.Count);
        Assert.Equal("footstep", parsedClip.Events[0].Name);
        Assert.Equal("left", parsedClip.Events[0].Payload);
        Assert.Equal(1.5f, parsedClip.Events[0].Value);
        Assert.Equal("hit", parsedClip.Events[1].Name);
        var toml = AnimationCodec.ToToml(parsedClip);
        Assert.Contains("[[events]]", toml, StringComparison.Ordinal);
    }
}
