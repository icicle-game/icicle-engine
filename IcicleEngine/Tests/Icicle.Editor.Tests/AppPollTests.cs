using Icicle.Core;
using Icicle.Editor.Selection;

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
}
