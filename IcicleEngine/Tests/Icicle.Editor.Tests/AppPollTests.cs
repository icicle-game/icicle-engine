using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Selection;
using Icicle.Editor.I18n;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

public sealed class AppPollTests
{
    private static AppSession App() =>
        new(new AppSessionOptions("main", _ => (_, _) => Task.FromResult<string?>(null), new SelectionModel(), () => 0.0));

    [Fact]
    public void APollStartsNoSecondReadWhileOneIsInFlightAndAPullJoinsIt()
    {
        var pump = new EditorTaskPump();
        var app = App();
        var reads = 0;
        var answer = new TaskCompletionSource<int>();
        var applied = new List<int>();
        var poll = app.Poll("test", 250.0, () => { reads++; return answer.Task; }, applied.Add);

        pump.RunScoped(() => poll.Tick(0.0));
        pump.RunScoped(() => poll.Tick(1000.0));
        var joined = poll.PullAsync();
        Assert.Equal(1, reads);

        answer.SetResult(7);
        pump.Drain();
        Assert.Equal([7], applied);
        Assert.True(joined.IsCompletedSuccessfully);
    }

    [Fact]
    public void APollReadsAgainOnlyOnceItsIntervalHasPassedSinceTheLastRead()
    {
        var app = App();
        var reads = 0;
        var applied = new List<int>();
        var poll = app.Poll("test", 250.0, () => Task.FromResult(++reads), applied.Add);

        poll.Tick(0.0);
        poll.Tick(249.0);
        Assert.Equal([1], applied);
        poll.Tick(250.0);
        Assert.Equal([1, 2], applied);
    }

    [Fact]
    public void AnAnswerFromAReplacedAppIsDroppedAndTheNewAppIsReadAtOnce()
    {
        var pump = new EditorTaskPump();
        var app = App();
        var stale = new TaskCompletionSource<int>();
        var reads = 0;
        var applied = new List<int>();
        var poll = app.Poll("test", 250.0, () => ++reads == 1 ? stale.Task : Task.FromResult(reads), applied.Add);

        pump.RunScoped(() => poll.Tick(0.0));
        app.Forget();
        pump.RunScoped(() => poll.Tick(1.0));
        Assert.Equal([2], applied);

        stale.SetResult(1);
        pump.Drain();
        Assert.Equal([2], applied);
    }

    [Fact]
    public void APollForgottenWhileItsReadStartsIsNotLeftWaitingOnThatRead()
    {
        var app = App();
        var stale = new TaskCompletionSource<int>();
        var reads = 0;
        var applied = new List<int>();
        AppPoll? poll = null;
        poll = app.Poll("test", 250.0, () =>
        {
            if (++reads > 1) return Task.FromResult(reads);
            poll!.Forget();
            return stale.Task;
        }, applied.Add);

        poll.Tick(0.0);
        poll.Tick(1.0);
        Assert.Equal([2], applied);
    }

    [Fact]
    public void AFailedReadIsReportedUnlessItIsTransientAndTheNextDueTickReadsAgain()
    {
        var failures = new List<EditorAsyncFailure>();
        var pump = new EditorTaskPump(failures.Add);
        var app = App();
        Exception? next = new IcicleError(IcicleErrorCodes.Timeout, "slow");
        var applied = new List<int>();
        var poll = app.Poll("test", 250.0, () => next is { } ex ? Task.FromException<int>(ex) : Task.FromResult(1), applied.Add);

        pump.RunScoped(() => poll.Tick(0.0));
        pump.Drain();
        Assert.Empty(failures);

        next = new InvalidOperationException("bug");
        pump.RunScoped(() => poll.Tick(250.0));
        pump.Drain();
        Assert.Equal("test", Assert.Single(failures).Context);

        next = null;
        pump.RunScoped(() => poll.Tick(500.0));
        Assert.Equal([1], applied);
    }

    // An App that has made `made()` Steps and `gpuMade()` GPU frames (as many by default), each numbered by its Step
    // from 0, read back like RingFeed.ReadSince.
    private static (AppSession App, CorePanelTestHarness.RecordingRpc Rpc) ProfiledApp(Func<long> made, Func<long>? gpuMade = null)
    {
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, p) =>
            {
                if (method is not ("perf.profiles" or "render.gpu_profiles"))
                    return Task.FromResult<JsonNode?>(new JsonObject());
                var at = p!["since"]?.GetValue<long>() ?? 0;
                var limit = p["limit"]!.GetValue<int>();
                var end = method == "render.gpu_profiles" && gpuMade is not null ? gpuMade() : made();
                var profiles = new JsonArray();
                for (; at < end && profiles.Count < limit; at++) profiles.Add((JsonNode?)new JsonObject { ["step"] = at });
                var answer = new JsonObject { ["cursor"] = at, ["profiles"] = profiles };
                if (method == "render.gpu_profiles") answer["gpuUnavailable"] = "unsupported";
                return Task.FromResult<JsonNode?>(answer);
            },
        };
        return (new AppSession(new AppSessionOptions("main", rpc.Connect, new SelectionModel(), () => 0.0)), rpc);
    }

    private static long[] Cpu(IEnumerable<ProfileBatch> batches) =>
        [.. batches.SelectMany(b => b.Cpu ?? []).Select(p => p!["step"]!.GetValue<long>())];

    private static long[] Gpu(IEnumerable<ProfileBatch> batches) =>
        [.. batches.SelectMany(b => b.Gpu ?? []).Select(p => p!["step"]!.GetValue<long>())];

    [Fact]
    public void ProfileReadersShareOneCursorAndEachReadAsksForWhatAnyReaderAskedSinceTheLastOne()
    {
        var made = 5L;
        var (app, rpc) = ProfiledApp(() => made);
        var first = new List<ProfileBatch>();
        var second = new List<ProfileBatch>();
        app.Profiles.OnRead(first.Add);
        app.Profiles.OnRead(second.Add);
        app.Profiles.Join();
        app.Profiles.Join();

        app.Profiles.Tick(0.0, spans: false, gpu: false);
        app.Profiles.Tick(0.0, spans: true, gpu: true);
        made = 7;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: false);
        app.Forget();
        app.Profiles.Tick(AppSession.StatsMs + 1.0, spans: false, gpu: false);

        var reads = rpc.Calls.Where(c => c.Method == "perf.profiles").Select(c => c.Params!).ToList();
        Assert.Equal(3, reads.Count);
        Assert.Null(reads[0]["since"]);
        Assert.Equal(300, reads[0]["limit"]!.GetValue<int>());
        Assert.True(reads[1]["spans"]!.GetValue<bool>());
        Assert.Equal(5, reads[1]["since"]!.GetValue<long>());
        Assert.Null(reads[2]["since"]);
        var gpuRead = Assert.Single(rpc.Calls, c => c.Method == "render.gpu_profiles").Params!;
        Assert.Null(gpuRead["since"]);
        Assert.Equal(300, gpuRead["limit"]!.GetValue<int>());
        Assert.Empty(rpc.Rejected);

        Assert.Equal(first, second);
        Assert.Equal([5, 6], Cpu(first));
        Assert.True(first.Single(b => b.Cpu is not null).Spans);
        Assert.Empty(Gpu(first));
    }

    [Fact]
    public void TheFirstReadOnlySetsTheCursorsAndTheSecondReadsProfilesReachTheReader()
    {
        var made = 5L;
        var (app, _) = ProfiledApp(() => made);
        var read = new List<ProfileBatch>();
        app.Profiles.OnRead(read.Add);
        app.Profiles.Join();

        app.Profiles.Tick(0.0, spans: false, gpu: true);
        Assert.Empty(Cpu(read));
        Assert.Empty(Gpu(read));

        made = 7;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: true);
        Assert.Equal([5, 6], Cpu(read));
        Assert.Equal([5, 6], Gpu(read));
        Assert.True(read[^1].GpuUnsupported);
    }

    [Fact]
    public void WhatTheAppMakesWhileNoReaderReadsNeverArrives()
    {
        var made = 5L;
        var (app, _) = ProfiledApp(() => made);
        var read = new List<ProfileBatch>();
        app.Profiles.OnRead(read.Add);
        app.Profiles.Join();
        app.Profiles.Tick(0.0, spans: false, gpu: true);
        made = 6;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: true);

        app.Profiles.Leave();
        made = 9;
        app.Profiles.Join();
        app.Profiles.Tick(2 * AppSession.StatsMs, spans: false, gpu: true);
        made = 10;
        app.Profiles.Tick(3 * AppSession.StatsMs, spans: false, gpu: true);

        Assert.Equal([5, 9], Cpu(read));
        Assert.Equal([5, 9], Gpu(read));

        app.Profiles.Leave();
        Assert.Throws<InvalidOperationException>(app.Profiles.Leave);
        Assert.Throws<InvalidOperationException>(() => app.Profiles.Tick(4 * AppSession.StatsMs, spans: false, gpu: true));
    }

    [Fact]
    public void AReaderJoiningBesideALiveOneGetsOnlyLaterBatchesAndTheLiveOneKeepsItsCursor()
    {
        var made = 5L;
        var (app, rpc) = ProfiledApp(() => made);
        var live = new List<ProfileBatch>();
        app.Profiles.OnRead(live.Add);
        app.Profiles.Join();
        app.Profiles.Tick(0.0, spans: false, gpu: false);
        made = 6;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: false);

        var late = new List<ProfileBatch>();
        app.Profiles.OnRead(late.Add);
        app.Profiles.Join();
        made = 7;
        app.Profiles.Tick(2 * AppSession.StatsMs, spans: false, gpu: false);

        Assert.Equal([5, 6], Cpu(live));
        Assert.Equal([6], Cpu(late));
        Assert.Equal([null, 5, 6], rpc.Calls.Where(c => c.Method == "perf.profiles").Select(c => c.Params!["since"]?.GetValue<long>()));
    }

    [Fact]
    public void GpuFramesMadeWhileNoReadAsksForThemNeverArrive()
    {
        var made = 5L;
        var (app, _) = ProfiledApp(() => made);
        var read = new List<ProfileBatch>();
        app.Profiles.OnRead(read.Add);
        app.Profiles.Join();
        app.Profiles.Tick(0.0, spans: false, gpu: true);
        made = 6;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: true);
        made = 7;
        app.Profiles.Tick(2 * AppSession.StatsMs, spans: false, gpu: false);
        made = 8;
        app.Profiles.Tick(3 * AppSession.StatsMs, spans: false, gpu: true);
        made = 9;
        app.Profiles.Tick(4 * AppSession.StatsMs, spans: false, gpu: true);

        Assert.Equal([5, 6, 7, 8], Cpu(read));
        Assert.Equal([5, 8], Gpu(read));
    }

    [Fact]
    public void GpuFramesOfStepsBeforeTheFirstStepDeliveredAfterAJoinNeverArrive()
    {
        // Each GPU frame lands two Steps after its Step Profile.
        long made = 5, gpuMade = 3;
        var (app, _) = ProfiledApp(() => made, () => gpuMade);
        var read = new List<ProfileBatch>();
        app.Profiles.OnRead(read.Add);
        app.Profiles.Join();
        app.Profiles.Tick(0.0, spans: false, gpu: true);
        gpuMade = 5;
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: true);
        (made, gpuMade) = (7, 6);
        app.Profiles.Tick(2 * AppSession.StatsMs, spans: false, gpu: true);
        gpuMade = 7;
        app.Profiles.Tick(3 * AppSession.StatsMs, spans: false, gpu: true);

        Assert.Equal([5, 6], Cpu(read));
        Assert.Equal([5, 6], Gpu(read));
    }

    [Fact]
    public void GpuFramesOfStepsBeforeTheFirstStepDeliveredWithTheFirstGpuReadNeverArrive()
    {
        long made = 5, gpuMade = 3;
        var (app, _) = ProfiledApp(() => made, () => gpuMade);
        var read = new List<ProfileBatch>();
        app.Profiles.OnRead(read.Add);
        app.Profiles.Join();
        app.Profiles.Tick(0.0, spans: false, gpu: false);
        (made, gpuMade) = (8, 5);
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: false);
        // GPU frames 6 and 7 land after the first GPU read, but Steps 6 and 7 were delivered before it.
        (made, gpuMade) = (10, 6);
        app.Profiles.Tick(2 * AppSession.StatsMs, spans: false, gpu: true);
        gpuMade = 10;
        app.Profiles.Tick(3 * AppSession.StatsMs, spans: false, gpu: true);

        Assert.Equal([5, 6, 7, 8, 9], Cpu(read));
        Assert.Equal([8, 9], Gpu(read));
    }

    [Fact]
    public void AStatsOverlayReadsOnlyWhileShownAndStartsAfreshWhenShownAgain()
    {
        var (app, rpc) = ProfiledApp(() => 5);
        var overlay = new FrameStatsOverlay(app, "viewport.stats", new StatGroups(), () => { });

        overlay.Frame(0.0, shown: true);
        Assert.Contains(rpc.Calls, c => c.Method == "perf.profiles");
        Assert.Contains(rpc.Calls, c => c.Method == "render.frame_stats");

        rpc.Calls.Clear();
        overlay.Frame(1000.0, shown: false);
        overlay.Frame(2000.0, shown: false);
        Assert.Empty(rpc.Calls);

        overlay.Frame(3000.0, shown: true);
        Assert.Null(Assert.Single(rpc.Calls, c => c.Method == "perf.profiles").Params!["since"]);
    }

    public static TheoryData<Exception, bool, bool> Failures() => new()
    {
        { new IcicleError(IcicleErrorCodes.Disconnected, "gone"), true, true },
        { new IcicleError(IcicleErrorCodes.Timeout, "slow"), true, true },
        { new IcicleError(IcicleErrorCodes.Busy, "busy"), true, true },
        { new IOException("pipe"), true, true },
        { new TimeoutException("slow"), true, true },
        { new OperationCanceledException("stopped"), true, true },
        { new IcicleError(IcicleErrorCodes.MethodNotFound, "no method"), false, true },
        { new IcicleError(IcicleErrorCodes.NotFound, "no target"), false, true },
        { new IcicleError(IcicleErrorCodes.NoEntity, "no Entity"), false, true },
        { new IcicleError(IcicleErrorCodes.BadState, "not now"), false, true },
        { new IcicleError(IcicleErrorCodes.Conflict, "changed"), false, true },
        { new IcicleError(IcicleErrorCodes.Forbidden, "read-only"), false, true },
        { new UnauthorizedAccessException("denied"), false, true },
        { new AggregateException(new IOException("pipe"), new IcicleError(IcicleErrorCodes.NotFound, "no target")), false, true },
        { new IcicleError(IcicleErrorCodes.InvalidParams, "bad"), false, false },
        { new InvalidOperationException("bug"), false, false },
        { new AggregateException(new IOException("pipe"), new InvalidOperationException("bug")), false, false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void TransientFailuresAreExpectedBoundaryErrorsAndOnlyTheseRefusalsJoinThem(Exception error, bool transient, bool expected)
    {
        Assert.Equal(transient, AppSession.IsTransient(error));
        Assert.Equal(expected, EditorAsync.IsExpectedBoundaryError(error));
    }

    [Fact]
    public void ProfilesThatArriveAfterTheOverlaysStatsStillReachItsTables()
    {
        var pump = new EditorTaskPump();
        var profiles = new TaskCompletionSource<string?>();
        JsonNode? profilesId = null;
        var methods = new List<string>();
        static string Reply(JsonNode? id, JsonNode result) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();
        var app = new AppSession(new AppSessionOptions("main", _ => (request, _) =>
        {
            var parsed = JsonNode.Parse(request)!.AsObject();
            var method = parsed["method"]!.GetValue<string>();
            methods.Add(method);
            if (method != "perf.profiles") return Task.FromResult<string?>(Reply(parsed["id"]?.DeepClone(), new JsonObject()));
            // The first read only sets the cursor; the second is the one that answers late.
            if (methods.Count(m => m == "perf.profiles") == 1)
                return Task.FromResult<string?>(Reply(parsed["id"]?.DeepClone(), new JsonObject { ["cursor"] = 1, ["profiles"] = new JsonArray() }));
            profilesId = parsed["id"]?.DeepClone();
            return profiles.Task;
        }, new SelectionModel(), () => 0.0));
        var groups = new StatGroups();
        groups.Set(StatGroups.Systems, true);
        var overlay = new FrameStatsOverlay(app, "viewport.stats", groups, () => { });

        pump.RunScoped(() => overlay.Frame(0.0, shown: true));
        pump.RunScoped(() => overlay.Frame(AppSession.StatsMs, shown: true));
        pump.Drain();
        var built = overlay.Version;
        var statsReads = methods.Count(m => m == "render.frame_stats");
        // Answered on a thread of its own, as a real transport answers.
        var answering = new Thread(() => profiles.SetResult(Reply(profilesId, new JsonObject
        {
            ["cursor"] = 1,
            ["profiles"] = new JsonArray(new JsonObject
            {
                ["step"] = 1,
                ["startMs"] = 0.0,
                ["wallMs"] = 12.0,
                ["schedules"] = new JsonArray(new JsonObject { ["schedule"] = "update", ["wallMs"] = 10.0 }),
                ["spans"] = new JsonArray(),
            }),
        })));
        answering.Start();
        answering.Join();
        pump.Drain();

        Assert.True(overlay.Version > built);
        var tables = overlay.BuildTables(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, 600.0, 800.0);
        Assert.True(Has(tables, "schedule-update"));
        Assert.Equal(statsReads, methods.Count(m => m == "render.frame_stats"));
    }

    private static bool Has(UiNode? node, string key) =>
        node is not null && (node.Key == key || (node.Children?.Any(child => Has(child, key)) ?? false));
}
