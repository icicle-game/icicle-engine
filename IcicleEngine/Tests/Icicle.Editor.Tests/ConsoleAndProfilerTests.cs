using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Console;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Profiler;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;

namespace Icicle.Editor.Tests;

public sealed class ConsoleAndProfilerTests
{
    // An App of which only the profiles and the pass timing matter.
    private static AppSession Session(Func<string, JsonObject?, JsonNode?> answer, string id = "main")
    {
        var rpc = new CorePanelTestHarness.RecordingRpc { Handler = (_, method, p) => Task.FromResult<JsonNode?>(answer(method, p) ?? new JsonObject()) };
        return new AppSession(new AppSessionOptions(id, rpc.Connect, new SelectionModel(), () => 0.0));
    }

    private static EditorCommandRegistry Register(ProfilerPanel panel)
    {
        var selection = new SelectionModel();
        var services = new CorePanelTestHarness.StubServices(selection, static (_, _, _) => Task.FromResult<JsonNode?>(null));
        var undo = new UndoStack(static _ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        panel.Register(registry);
        return registry;
    }

    private static BuildContext Context(IUiBuildContext? ui = null) =>
        new(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, static id => new UiTooltip(id), Ui: ui);

    [Fact]
    public async Task ConsoleCollapsesRepeatsFiltersCopiesAndClearsPerInstance()
    {
        await using var rig = new RealAppRig();
        await using var editor = new RealAppRig();
        var panel = new ConsolePanel(new ConsoleOptions(
            Cache: source => (source switch { LogSource.Play => rig.Game, LogSource.Editor => editor.Main, _ => rig.Main }).Cache,
            Playing: () => rig.Play.Playing,
            Surface: () => rig.Surface,
            Menus: rig.Menus,
            Rebuild: () => { },
            RequestFrame: () => { }));
        await rig.StartAsync();
        await editor.StartAsync();
        for (var i = 0; i < 3; i++) rig.Log.Write(LogLevel.Warn, "physics", "penetration");
        rig.Log.Write(LogLevel.Error, "render", "shader failed\ndetail line");
        rig.Log.Write(LogLevel.Info, "core", "ready");
        rig.LogOf("play").Write(LogLevel.Info, "gameplay", "spawned player");
        editor.Log.Write(LogLevel.Debug, "editor", "layout saved");
        await editor.Main.Cache.PullAsync();
        rig.Show((PanelIds.Console, panel));
        await rig.SettleAsync();

        async Task<(int Count, string Text)> CopyAsync(string command = "console.copy-all")
        {
            var copied = (await rig.RunAsync(command))!;
            return (copied["count"]!.GetValue<int>(), copied["text"]!.GetValue<string>());
        }

        Assert.Equal((3, "[warn] physics: penetration (×3)\n[error] render: shader failed\ndetail line\n[info] core: ready"), await CopyAsync());
        Assert.Contains("Copied 3 messages", rig.Services.Statuses[^1]);

        // Filter by level & text narrows visible rows.
        await rig.RunAsync("console.filter", new JsonObject { ["levels"] = JsonUtil.StringArray(["warn", "error"]), ["text"] = "shader" });
        await rig.RunAsync("console.select-all");
        Assert.Equal((1, "[error] render: shader failed\ndetail line"), await CopyAsync("console.copy"));

        // Clear keeps cleared cursor per instance across source switches.
        await rig.RunAsync("console.filter", new JsonObject { ["levels"] = JsonUtil.StringArray(["debug", "info", "warn", "error"]), ["text"] = "" });
        await rig.RunAsync("console.clear");
        Assert.Equal(0, (await CopyAsync()).Count);
        Assert.False((await rig.TryAsync("console.source", new JsonObject { ["source"] = "play" })).Ok);
        await rig.RunAsync("console.source", new JsonObject { ["source"] = "editor" });
        Assert.Equal(LogSource.Editor, panel.Source);
        Assert.Equal((1, "[debug] editor: layout saved"), await CopyAsync());
        await rig.RunAsync("console.source", new JsonObject { ["source"] = "game" });
        Assert.Equal(0, (await CopyAsync()).Count);

        // Auto-switches game -> play -> game on play state transitions.
        await rig.PlayAsync();
        Assert.Equal(LogSource.Play, panel.Source);
        Assert.Equal((1, "[info] gameplay: spawned player"), await CopyAsync());
        await rig.PlayAsync();
        Assert.Equal(LogSource.Game, panel.Source);

        rig.Log.Write(LogLevel.Error, "audio", "underrun");
        await rig.SettleAsync();
        await CopyAsync();
        Assert.Equal("[error] audio: underrun", await rig.Surface!.PasteAsync());
        Assert.Equal(["console-sources", "console-clear"], panel.Actions(Context()).Select(static a => a.Key));
    }

    [Fact]
    public async Task AClickBesideTheConsoleRowsClearsTheSelectionAndShiftSelectsARunFromTheFirstRowPressed()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync();
        foreach (var text in new[] { "one", "two", "three", "four" }) rig.Log.Write(LogLevel.Info, "test", text);
        rig.Show((PanelIds.Console, new ConsolePanel(new ConsoleOptions(
            _ => rig.Main.Cache, static () => false, () => rig.Surface, rig.Menus, static () => { }, static () => { }))));
        await rig.SettleAsync();
        LaidOutUiNode[] Rows() => [.. rig.Tree.PaintList.Where(static n => n.Node.Role == UiRole.ListItem)];
        async Task<string> CopiedAsync()
        {
            await rig.SettleAsync();
            return string.Join(' ', (await rig.RunAsync("console.copy"))!["text"]!.GetValue<string>().Split('\n').Select(static l => l.Split(' ')[^1]));
        }
        void Click(int row, InputModifier modifiers)
        {
            var at = Rows()[Math.Min(row, 3)];
            var y = at.Y + at.Height * (row > 3 ? 2.5 : 0.5);
            foreach (var phase in new[] { PointerPhase.Down, PointerPhase.Up })
                rig.Dispatch(new PointerInputEvent("main", phase, 1, at.X + 20.0, y, 0, phase == PointerPhase.Down ? 1 : 0, modifiers));
        }
        const int beside = 4;

        Click(1, InputModifier.Shift);
        Click(3, InputModifier.Shift);
        Assert.Equal("two three four", await CopiedAsync());
        rig.Key("ArrowUp", InputModifier.Shift);
        Assert.Equal("two three", await CopiedAsync());

        Click(beside, InputModifier.Shift);
        Assert.Equal("two three", await CopiedAsync());
        Click(beside, InputModifier.None);
        Assert.Equal("", await CopiedAsync());
    }

    [Fact]
    public async Task PassTimingStaysOnWhileAnyHolderWantsItAndReturnsAfterReplacement()
    {
        var sent = new List<bool>();
        var session = Session((method, p) =>
        {
            if (method == "render.set_pass_timing") sent.Add(p!["enabled"]!.GetValue<bool>());
            return new JsonObject();
        });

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
        session.Forget();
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
        var session = Session((method, p) =>
        {
            if (method == "render.set_pass_timing")
            {
                if (fail) throw new InvalidOperationException("gone");
                sent.Add(p!["enabled"]!.GetValue<bool>());
            }
            return new JsonObject();
        });

        await session.HoldPassTimingAsync("stats", true);
        fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => session.HoldPassTimingAsync("stats", false));
        fail = false;
        session.Forget();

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

        var session = Session((method, p) =>
        {
            switch (method)
            {
                case "perf.profiles":
                    polledCpu++;
                    var c = polledCpu == 2 ? (JsonArray)cpuBatch.DeepClone() : new JsonArray();
                    return new JsonObject { ["cursor"] = cpuCursor, ["profiles"] = c };
                case "render.gpu_profiles":
                    var g = polledCpu == 2 ? (JsonArray)gpuBatch.DeepClone() : new JsonArray();
                    return new JsonObject { ["cursor"] = gpuCursor, ["passTiming"] = passTiming, ["profiles"] = g };
                case "render.set_pass_timing":
                    if (failPassTiming) throw new InvalidOperationException("unsupported");
                    passTiming = p!["enabled"]!.GetValue<bool>();
                    return new JsonObject();
                default:
                    return new JsonObject();
            }
        });

        var panel = new ProfilerPanel(new ProfilerOptions(
            World: () => session,
            Rebuild: () => { },
            Sessions: [session]));

        var registry = Register(panel);

        foreach (var id in new[] { "profiler.toggle-record", "profiler.toggle-pass-timing", "profiler.clear", "profiler.select-step" })
            Assert.NotNull(registry.Get(id));

        // Initial empty state.
        var emptyBuild = panel.Build(Context());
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
            var ctx = Context(ui);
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
        session.Forget();
        Assert.Equal(0, panel.State().Frames);
        Assert.Null(panel.State().SelectedStep);

        // Explicit clear command works.
        Assert.True((await registry.RunAsync("profiler.clear")).Ok);
        Assert.Equal(["profiler-record", "profiler-pass-timing", "profiler-clear"], panel.Actions(Context()).Select(static a => a.Key));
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

        var session = Session((method, _) => method switch
        {
            "perf.profiles" => new JsonObject { ["cursor"] = 200, ["profiles"] = profiles.DeepClone() },
            "render.gpu_profiles" => new JsonObject
            {
                ["cursor"] = 0,
                ["passTiming"] = false,
                ["gpuUnavailable"] = "unsupported",
                ["profiles"] = new JsonArray(),
            },
            _ => null,
        });

        var panel = new ProfilerPanel(new ProfilerOptions(() => session, () => { }));
        var registry = Register(panel);

        await FrameUntilAsync(panel, () => panel.State().Frames == ProfilerPanel.MaxFrames);

        // Oldest steps (1..15) were evicted.
        Assert.False((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 1 })).Ok);
        Assert.True((await registry.RunAsync("profiler.select-step", new JsonObject { ["step"] = 16 })).Ok);

        var tree = new UiTree(_ => panel.Build(Context()), width: 800, height: 260);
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
        var session = Session((method, p) =>
        {
            if (method == "perf.profiles") made++;
            return method switch
            {
                "perf.profiles" => Since(p, "wallMs"),
                "render.gpu_profiles" => Since(p, "ms"),
                _ => null,
            };
        });
        var shown = session;
        var panel = new ProfilerPanel(new ProfilerOptions(() => shown, () => { }));
        var registry = Register(panel);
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
        shown = Session(static (_, _) => null, "play");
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
}
