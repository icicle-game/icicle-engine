namespace Icicle.Core.Tests;

/// <summary>How a Game keeps something from one run to the next.</summary>
public sealed class SavingTests
{
    /// <summary>Holds every write back until <see cref="Open"/>, and refuses the key "locked".</summary>
    private sealed class SlowStorage : HostStorage
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Written { get; } = [];
        public override string Backend => "slow";

        public void Open() => _open.SetResult();

        public override ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("12");

        public override async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            await _open.Task;
            if (key == "locked") throw new IOException("the disk is full");
            Written.Add($"{key}={value}");
        }

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<string>>([]);
    }

    private static async Task<App> StartAsync(HostStorage storage, PluginDefinition game, Action<LogRecord>? echo = null)
    {
        var app = App.Create(new AppOptions(Plugins: [StoragePlugin.Instance, game], Host: new MultithreadedHost("test", coreBudget: 1, storage: storage), Echo: echo));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task ASystemSavesWithoutWaitingAndClosingTheGameWaitsForIt()
    {
        var storage = new SlowStorage();
        var app = await StartAsync(storage, new PluginDefinition("game", register:
        [
            SystemDefinition.Define("game.save", on: CoreSchedules.Update, run: static (HostStorage storage, TimeData time) => storage.Write("best", $"{time.Frame}")),
        ]));
        app.Step(0.1);
        app.Step(0.1);
        app.Step(0.1);
        Assert.Empty(storage.Written);

        var closing = app.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(closing.IsCompleted);
        storage.Open();
        await closing;
        Assert.Equal(["best=0", "best=1", "best=2"], storage.Written);
    }

    [Fact]
    public async Task WhatCannotBeSavedIsAnErrorInTheLogAndTheNextIsStillSaved()
    {
        var storage = new SlowStorage();
        await using var app = await StartAsync(storage, new PluginDefinition("game"));
        storage.Open();
        app.World.Resource<HostStorage>().Write("locked", "1");
        app.World.Resource<HostStorage>().Write("best", "2");
        await app.World.Resource<HostStorage>().WrittenAsync();
        app.Step(0.1);
        app.Step(0.1);

        Assert.Equal(["best=2"], storage.Written);
        Assert.Equal("\"locked\" was not saved: the disk is full", Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Error).Message);
    }

    [Fact]
    public async Task ASaveThatFailsWhileTheGameClosesIsToldToo()
    {
        List<string> told = [];
        var storage = new SlowStorage();
        var app = await StartAsync(storage, new PluginDefinition("game"), record => told.Add($"{record.Level} {record.Source}: {record.Message}"));
        app.World.Resource<HostStorage>().Write("locked", "1");
        storage.Open();
        await app.DisposeAsync();

        Assert.Equal(["Error icicle.storage.report: \"locked\" was not saved: the disk is full"], told);
    }

    [Fact]
    public async Task APluginThatSetsUpAtOnceCanAlsoLoadWhatWasSaved()
    {
        List<string> done = [];
        await using var app = await StartAsync(new SlowStorage(), new PluginDefinition("game",
            startSync: (_, _) => done.Add("bound the keys"),
            start: async (ctx, _, cancel) => done.Add($"best {await ctx.World.Resource<HostStorage>().GetAsync("best", cancel)}")));

        Assert.Equal(["bound the keys", "best 12"], done);
    }
}
