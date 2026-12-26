using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Console;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Profiler;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class ConsoleAndProfilerTests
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

    private sealed class TestServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection { get; } = selection;
        public string World => PanelCatalog.EditedApp;
        public List<string> Statuses { get; } = [];
        public List<EditorToast> Toasts { get; } = [];
        public Func<string, object?>? QuickPickAnswer { get; set; }

        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(new JsonObject());

        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
        {
            if (QuickPickAnswer?.Invoke(spec.Placeholder(MessageCatalog.EnUs)) is T v)
                return Task.FromResult((true, (T?)v));
            return Task.FromResult((false, default(T?)));
        }

        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);

        public void Status(Func<MessageCatalog, string> receipt) => Statuses.Add(receipt(MessageCatalog.EnUs));

        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    private static (EditorCommandRegistry Registry, TestServices Services, UndoStack Undo) CreateCommands()
    {
        var sel = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        var services = new TestServices(sel);
        var reg = new EditorCommandRegistry(() => services, () => undo);
        reg.Register(new EditorCommand(
            "panel.focus.console",
            static m => m.Get("panels", "console"),
            static (_, _) => Task.FromResult<JsonNode?>(null)));
        return (reg, services, undo);
    }

    private static BuildContext CreateBuildContext(EditorCommandRegistry registry, IUiBuildContext? ui = null)
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme(UiThemes.DefaultThemeId)!);
        return new BuildContext(
            tokens,
            MessageCatalog.EnUs,
            id =>
            {
                var cmd = registry.Get(id);
                return new UiTooltip(cmd?.Title(MessageCatalog.EnUs) ?? id);
            },
            Ui: ui);
    }

    private static WorldCache CreateCache(string instance, List<(string Level, string Source, string Msg)> log)
    {
        return new WorldCache((method, p) => method switch
        {
            "app.info" => Task.FromResult<JsonNode?>(new JsonObject { ["instance"] = instance }),
            "world.changes" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["cursor"] = "1",
                ["structural"] = new JsonArray(),
                ["changed"] = new JsonArray(),
            }),
            "world.hierarchy" => Task.FromResult<JsonNode?>(new JsonObject { ["entities"] = new JsonArray() }),
            "log.read" => Task.FromResult<JsonNode?>(BuildLogResponse(log, p)),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        });
    }

    private static JsonObject BuildLogResponse(List<(string Level, string Source, string Msg)> log, JsonObject? p)
    {
        var since = p is not null && p["since"] is JsonValue v && v.TryGetValue<long>(out var s) ? (int)s : 0;
        var arr = new JsonArray();
        for (var i = since; i < log.Count; i++)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["frame"] = i,
                ["level"] = log[i].Level,
                ["source"] = log[i].Source,
                ["msg"] = log[i].Msg,
            });
        }
        return new JsonObject { ["cursor"] = log.Count, ["records"] = arr };
    }

    private static AppSession CreateRpcSession(
        string id,
        Func<string, JsonObject?, Task<JsonNode?>> handler,
        out Action triggerReplace)
    {
        var sel = new SelectionModel();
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
        var session = new AppSession(new AppSessionOptions(id, connect, sel, () => 0.0));
        triggerReplace = () => session.Forget();
        return session;
    }

    [Fact]
    public async Task ConsoleCollapsesRepeatsFiltersCopiesAndClearsPerInstance()
    {
        var gameLog = new List<(string, string, string)>
        {
            ("warn", "physics", "penetration"),
            ("warn", "physics", "penetration"),
            ("warn", "physics", "penetration"),
            ("error", "render", "shader failed\ndetail line"),
            ("info", "core", "ready"),
        };
        var playLog = new List<(string, string, string)>
        {
            ("info", "gameplay", "spawned player"),
        };
        var editorLog = new List<(string, string, string)>
        {
            ("debug", "editor", "layout saved"),
        };

        var gameCache = CreateCache("inst-game", gameLog);
        var playCache = CreateCache("inst-play", playLog);
        var editorCache = CreateCache("inst-editor", editorLog);
        await Task.WhenAll(gameCache.PullAsync(), playCache.PullAsync(), editorCache.PullAsync());

        var playing = false;
        var rebuilds = 0;
        UiSurface? surface = null;
        var panel = new ConsolePanel(new ConsoleOptions(
            Cache: s => s switch
            {
                LogSource.Play => playCache,
                LogSource.Editor => editorCache,
                _ => gameCache,
            },
            Playing: () => playing,
            Surface: () => surface,
            Menus: new StubMenuController(),
            Rebuild: () => rebuilds++,
            RequestFrame: () => { }));

        var (registry, services, _) = CreateCommands();
        panel.Register(registry);

        var expectedIds = new[]
        {
            "console.filter", "console.source", "console.clear",
            "console.copy", "console.copy-all", "console.select-all",
        };
        foreach (var id in expectedIds)
            Assert.NotNull(registry.Get(id));

        // Copy-all verifies consecutive duplicate collapse and line format.
        var all = await registry.RunAsync("console.copy-all");
        Assert.True(all.Ok);
        var allObj = all.Result!.AsObject();
        Assert.Equal(3, allObj["count"]!.GetValue<int>());
        Assert.Equal(
            "[warn] physics: penetration (×3)\n[error] render: shader failed\ndetail line\n[info] core: ready",
            allObj["text"]!.GetValue<string>());
        Assert.Contains("Copied 3 messages", services.Statuses[^1]);

        // Filter by level & text narrows visible rows.
        var filterRes = await registry.RunAsync("console.filter", new JsonObject
        {
            ["levels"] = JsonUtil.StringArray(["warn", "error"]),
            ["text"] = "shader",
        });
        Assert.True(filterRes.Ok);
        await registry.RunAsync("console.select-all");
        var selCopy = await registry.RunAsync("console.copy");
        Assert.Equal(1, selCopy.Result!.AsObject()["count"]!.GetValue<int>());
        Assert.Contains("shader failed", selCopy.Result.AsObject()["text"]!.GetValue<string>());

        // Clear keeps cleared cursor per instance across source switches.
        await registry.RunAsync("console.filter", new JsonObject
        {
            ["levels"] = JsonUtil.StringArray(["debug", "info", "warn", "error"]),
            ["text"] = "",
        });
        await registry.RunAsync("console.clear");
        var afterClear = await registry.RunAsync("console.copy-all");
        Assert.Equal(0, afterClear.Result!.AsObject()["count"]!.GetValue<int>());

        // Switching to play while stopped fails.
        var playDenied = await registry.RunAsync("console.source", new JsonObject { ["source"] = "play" });
        Assert.False(playDenied.Ok);

        // Switching to editor and back preserves game's cleared watermark.
        Assert.True((await registry.RunAsync("console.source", new JsonObject { ["source"] = "editor" })).Ok);
        Assert.Equal(LogSource.Editor, panel.Source);
        var edCopy = await registry.RunAsync("console.copy-all");
        Assert.Equal(1, edCopy.Result!.AsObject()["count"]!.GetValue<int>());

        Assert.True((await registry.RunAsync("console.source", new JsonObject { ["source"] = "game" })).Ok);
        Assert.Equal(0, (await registry.RunAsync("console.copy-all")).Result!.AsObject()["count"]!.GetValue<int>());

        // Auto-switches game -> play -> game on play state transitions.
        playing = true;
        Assert.Equal(LogSource.Play, panel.Source);
        Assert.Equal(1, (await registry.RunAsync("console.copy-all")).Result!.AsObject()["count"]!.GetValue<int>());
        playing = false;
        Assert.Equal(LogSource.Game, panel.Source);

        // BuildBoundary stays clean across consecutive frames with CheckBoundaries enabled.
        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:console", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 640, height: 240);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        gameLog.Add(("error", "audio", "underrun"));
        await gameCache.PullAsync();
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        await registry.RunAsync("console.copy-all");
        Assert.Equal("[error] audio: underrun", await surface.PasteAsync());
        Assert.True(rebuilds > 0);
        Assert.Equal(2, panel.Actions(CreateBuildContext(registry))!.Count);
    }

    [Fact]
    public async Task PassTimingStaysOnWhileAnyHolderWantsItAndReturnsAfterReplacement()
    {
        var sent = new List<bool>();
        var session = CreateRpcSession("main", (method, p) =>
        {
            if (method == "render.set_pass_timing") sent.Add(p!["enabled"]!.GetValue<bool>());
            return Task.FromResult<JsonNode?>(new JsonObject());
        }, out var replace);

        await session.HoldPassTimingAsync("stats", false);
        Assert.Empty(sent);

        await session.HoldPassTimingAsync("stats", true);
        await session.HoldPassTimingAsync("profiler", true);
        await session.HoldPassTimingAsync("stats", true);
        Assert.Equal([true], sent);

        await session.HoldPassTimingAsync("stats", false);
        Assert.Equal([true], sent);
        await session.HoldPassTimingAsync("profiler", false);
        Assert.Equal([true, false], sent);

        await session.HoldPassTimingAsync("stats", true);
        replace();
        Assert.Equal([true, false, true], sent);
        // A replaced App took no answer yet: the holder's next call sends it again.
        await session.HoldPassTimingAsync("stats", true);
        Assert.Equal([true, false, true, true], sent);
    }

    [Fact]
    public async Task PassTimingReleaseThatFailsStaysReleasedAndIsSentToTheNextApp()
    {
        var sent = new List<bool>();
        var fail = false;
        var session = CreateRpcSession("main", (method, p) =>
        {
            if (method == "render.set_pass_timing")
            {
                if (fail) throw new InvalidOperationException("gone");
                sent.Add(p!["enabled"]!.GetValue<bool>());
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        }, out var replace);

        await session.HoldPassTimingAsync("stats", true);
        fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => session.HoldPassTimingAsync("stats", false));
        fail = false;
        replace();

        await session.HoldPassTimingAsync("profiler", true);
        Assert.Equal([true, true], sent);
        await session.HoldPassTimingAsync("profiler", false);
        Assert.Equal([true, true, false], sent);
    }

    [Fact]
    public async Task ProfilerPollsMergesFramesHandlesPassTimingAndReset()
    {
        var passTiming = false;
        var failPassTiming = false;
        var cpuBatch = new JsonArray(
            new JsonObject
            {
                ["step"] = 10,
                ["wallMs"] = 12.5,
                ["schedules"] = new JsonArray(
                    new JsonObject { ["schedule"] = "update", ["wallMs"] = 4.25 }),
            },
            new JsonObject
            {
                ["step"] = 11,
                ["wallMs"] = 22.0,
                ["schedules"] = new JsonArray(),
            });
        var gpuBatch = new JsonArray(
            new JsonObject
            {
                ["step"] = 10,
                ["ms"] = 8.4,
                ["passes"] = new JsonArray(
                    new JsonObject { ["id"] = "shadow", ["ms"] = 3.1 }),
            },
            new JsonObject
            {
                ["step"] = 12,
                ["ms"] = 40.0,
            });
        var cpuCursor = 2;
        var gpuCursor = 2;
        var polledCpu = 0;

        var session = CreateRpcSession("main", (method, p) =>
        {
            switch (method)
            {
                case "perf.profiles":
                    polledCpu++;
                    var c = polledCpu == 2 ? (JsonArray)cpuBatch.DeepClone() : new JsonArray();
                    return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = cpuCursor, ["profiles"] = c });
                case "render.gpu_profiles":
                    var g = polledCpu == 2 ? (JsonArray)gpuBatch.DeepClone() : new JsonArray();
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["cursor"] = gpuCursor,
                        ["passTiming"] = passTiming,
                        ["profiles"] = g,
                    });
                case "render.set_pass_timing":
                    if (failPassTiming) throw new InvalidOperationException("unsupported");
                    passTiming = p!["enabled"]!.GetValue<bool>();
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    return Task.FromResult<JsonNode?>(new JsonObject());
            }
        }, out var replaceSession);

        var panel = new ProfilerPanel(new ProfilerOptions(
            World: () => session,
            Rebuild: () => { },
            Sessions: [session]));

        var (registry, _, _) = CreateCommands();
        panel.Register(registry);

        foreach (var id in new[] { "profiler.toggle-record", "profiler.toggle-pass-timing", "profiler.clear", "profiler.select-step" })
            Assert.NotNull(registry.Get(id));

        // Initial empty state.
        var emptyBuild = panel.Build(CreateBuildContext(registry));
        Assert.Equal("profiler-empty", emptyBuild.Key);

        // The first read only sets the cursors; the second brings the batch.
        await FrameUntilAsync(panel, () => panel.State().Frames == 3);

        var st = panel.State();
        Assert.True(st.Recording);
        Assert.False(st.PassTiming);
        Assert.Equal(3, st.Frames);
        Assert.Null(st.SelectedStep);

        // Select recorded step succeeds; unknown step fails.
        Assert.True((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 10 })).Ok);
        Assert.Equal(10, panel.State().SelectedStep);
        Assert.False((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 999 })).Ok);

        // Memoized build stays clean across consecutive frames.
        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(registry, ui);
            return ui.Memo("panel:profiler", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 640, height: 240);
        tree.CheckBoundaries = true;
        var surface = new UiSurface(tree);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        Assert.NotNull(surface.Tree.FindKey("bar-10"));
        Assert.NotNull(surface.Tree.FindKey("cpu-update"));
        Assert.NotNull(surface.Tree.FindKey("gpu-shadow"));

        // Toggle pass timing and rollback on failure.
        Assert.True((await registry.RunAsync("profiler.toggle-pass-timing", new JsonObject { ["enabled"] = true })).Ok);
        Assert.True(panel.State().PassTiming);
        failPassTiming = true;
        await registry.RunAsync("profiler.toggle-pass-timing", new JsonObject { ["enabled"] = false });
        Assert.True(panel.State().PassTiming);

        // Toggle record off.
        await registry.RunAsync("profiler.toggle-record", new JsonObject { ["recording"] = false });
        Assert.False(panel.State().Recording);

        // Session replacement clears recorded frames.
        replaceSession();
        Assert.Equal(0, panel.State().Frames);
        Assert.Null(panel.State().SelectedStep);

        // Explicit clear command works.
        Assert.True((await registry.RunAsync("profiler.clear")).Ok);
        Assert.Equal(3, panel.Actions(CreateBuildContext(registry))!.Count);
    }

    [Fact]
    public async Task ProfilerRetainsAtMostMaxFramesAndShowsGpuUnavailable()
    {
        var profiles = new JsonArray();
        for (var i = 1; i <= ProfilerPanel.MaxFrames + 15; i++)
        {
            profiles.Add((JsonNode?)new JsonObject
            {
                ["step"] = i,
                ["wallMs"] = i % 3 == 0 ? 40.0 : i % 2 == 0 ? 20.0 : 8.0,
                ["schedules"] = new JsonArray(),
            });
        }

        var session = CreateRpcSession("main", (method, _) => method switch
        {
            "perf.profiles" => Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 200, ["profiles"] = profiles.DeepClone() }),
            "render.gpu_profiles" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["cursor"] = 0,
                ["passTiming"] = false,
                ["gpuUnavailable"] = "unsupported",
                ["profiles"] = new JsonArray(),
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        }, out _);

        var panel = new ProfilerPanel(new ProfilerOptions(() => session, () => { }));
        var (registry, _, _) = CreateCommands();
        panel.Register(registry);

        await FrameUntilAsync(panel, () => panel.State().Frames == ProfilerPanel.MaxFrames);

        // Oldest steps (1..15) were evicted.
        Assert.False((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 1 })).Ok);
        Assert.True((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 16 })).Ok);

        var tree = new UiTree(_ => panel.Build(CreateBuildContext(registry)), width: 800, height: 260);
        tree.Build();
        tree.Layout();
        Assert.NotNull(tree.FindKey("gpu-unavail"));
    }

    [Fact]
    public async Task AProfilerShowsOnlyStepsReadWhileItIsShownAndRecording()
    {
        // The App makes one Step before each Step Profiles read; it made 3 before the Profiler opened.
        var made = 3L;
        JsonObject Since(JsonObject? p, string ms)
        {
            var at = p?["since"]?.GetValue<long>() ?? 0;
            var profiles = new JsonArray();
            for (; at < made; at++) profiles.Add((JsonNode?)new JsonObject { ["step"] = at, [ms] = 1.0 });
            return new JsonObject { ["cursor"] = at, ["profiles"] = profiles };
        }
        var session = CreateRpcSession("main", (method, p) =>
        {
            if (method == "perf.profiles") made++;
            return Task.FromResult<JsonNode?>(method switch
            {
                "perf.profiles" => Since(p, "wallMs"),
                "render.gpu_profiles" => Since(p, "ms"),
                _ => new JsonObject(),
            });
        }, out _);
        var shown = session;
        var panel = new ProfilerPanel(new ProfilerOptions(() => shown, () => { }));
        var (registry, _, _) = CreateCommands();
        panel.Register(registry);
        var now = 0.0;
        void Frame() => panel.Frame(new PanelFrame(0.016, now += AppSession.StatsMs, Visible: true));

        Frame();
        Frame();
        Assert.Equal(1, panel.State().Frames);

        Assert.True((await registry.RunAsync("profiler.toggle-record", new JsonObject { ["recording"] = false })).Ok);
        Frame();
        made += 10;
        Assert.True((await registry.RunAsync("profiler.toggle-record", new JsonObject { ["recording"] = true })).Ok);
        Frame();
        Frame();
        Assert.Equal(2, panel.State().Frames);

        // Showing another App leaves this one's feed, so coming back starts afresh too.
        shown = CreateRpcSession("play", (_, _) => Task.FromResult<JsonNode?>(new JsonObject()), out _);
        Frame();
        made += 10;
        shown = session;
        Frame();
        Frame();
        Assert.Equal(1, panel.State().Frames);
    }

    // Frames the shown panel a poll interval apart until the condition holds.
    private static Task FrameUntilAsync(ProfilerPanel panel, Func<bool> condition)
    {
        var now = 0.0;
        return WaitUntilAsync(() =>
        {
            panel.Frame(new PanelFrame(0.016, now += AppSession.StatsMs, Visible: true));
            return condition();
        });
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
}
