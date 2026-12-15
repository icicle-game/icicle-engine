using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Selection;
using Icicle.Editor.Viewport;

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

    [Fact]
    public void ProfileReadersShareOneCursorAndEachReadAsksForWhatAnyReaderAskedSinceTheLastOne()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method switch
            {
                "perf.profiles" => new JsonObject { ["cursor"] = 7, ["profiles"] = new JsonArray(new JsonObject { ["step"] = 6 }) },
                "render.gpu_profiles" => new JsonObject { ["cursor"] = 3, ["profiles"] = new JsonArray(), ["gpuUnavailable"] = "unsupported" },
                _ => new JsonObject(),
            }),
        };
        var app = new AppSession(new AppSessionOptions("main", rpc.Connect, new SelectionModel(), () => 0.0));
        var first = new List<ProfileBatch>();
        var second = new List<ProfileBatch>();
        app.Profiles.OnRead(first.Add);
        app.Profiles.OnRead(second.Add);

        app.Profiles.Tick(0.0, spans: false, gpu: false);
        app.Profiles.Tick(0.0, spans: true, gpu: true);
        app.Profiles.Tick(AppSession.StatsMs, spans: false, gpu: false);
        app.Forget();
        app.Profiles.Tick(AppSession.StatsMs + 1.0, spans: false, gpu: false);

        var reads = rpc.Calls.Where(c => c.Method == "perf.profiles").Select(c => c.Params!).ToList();
        Assert.Equal(3, reads.Count);
        Assert.False(reads[0]["spans"]!.GetValue<bool>());
        Assert.Null(reads[0]["since"]);
        Assert.True(reads[1]["spans"]!.GetValue<bool>());
        Assert.Equal(7, reads[1]["since"]!.GetValue<long>());
        Assert.Null(reads[2]["since"]);
        Assert.Single(rpc.Calls, c => c.Method == "render.gpu_profiles");
        Assert.Empty(rpc.Rejected);

        Assert.Equal(3, first.Count);
        Assert.Equal(first, second);
        Assert.Null(first[0].Gpu);
        Assert.True(first[1].Spans);
        Assert.True(first[1].GpuUnsupported);
        Assert.Equal(6, first[1].Cpu![0]!["step"]!.GetValue<int>());
    }

    [Fact]
    public void AStatsOverlayReadsOnlyWhileShown()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var app = new AppSession(new AppSessionOptions("main", rpc.Connect, new SelectionModel(), () => 0.0));
        var overlay = new FrameStatsOverlay(app, "viewport.stats", new StatGroups(), () => { });

        overlay.Frame(0.0, shown: true);
        Assert.Contains(rpc.Calls, c => c.Method == "perf.profiles");
        Assert.Contains(rpc.Calls, c => c.Method == "render.frame_stats");

        rpc.Calls.Clear();
        overlay.Frame(1000.0, shown: false);
        overlay.Frame(2000.0, shown: false);
        Assert.Empty(rpc.Calls);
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
        { new IcicleError(IcicleErrorCodes.BadState, "not now"), false, true },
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
}
