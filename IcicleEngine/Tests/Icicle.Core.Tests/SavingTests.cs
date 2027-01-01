using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Tests;

/// <summary>Holds every write back until <see cref="Open"/>, and refuses all while it is full.</summary>
internal sealed partial class SlowDisk : HostStorage
{
    private readonly MemoryStorage _disk = new();
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Written { get; } = [];
    /// <summary>The number at the end of all that was written, without the copies that a <see cref="SaveStore{T}"/> makes of what was there.</summary>
    public int[] Numbers => [.. Written.Where(static line => !line.Contains("icicle-previous/", StringComparison.Ordinal)).Select(static line => int.Parse(LastNumber().Match(line).Value, CultureInfo.InvariantCulture))];
    public bool IsFull { get; set; }
    public override string Backend => "slow";

    public void Open() => _open.SetResult();

    [GeneratedRegex(@"\d+(?=\D*$)")]
    private static partial Regex LastNumber();

    private async Task<string> NoteAsync(string line)
    {
        await _open.Task;
        if (IsFull) throw new IOException("the disk is full");
        Written.Add(line);
        return line;
    }

    protected internal override ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken) => _disk.ReadAsync(key, cancellationToken);

    protected internal override async ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
    {
        await NoteAsync($"{key}={value}");
        await _disk.PutAsync(key, value, cancellationToken);
    }

    protected internal override async ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await NoteAsync(key);
        await _disk.DeleteAsync(key, cancellationToken);
    }

    protected internal override ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken) => _disk.ListAsync(prefix, cancellationToken);
}

/// <summary>How a Game keeps something from one run to the next.</summary>
public sealed class SavingTests
{
    /// <summary>Each way a Game has to save a number, without waiting for it.</summary>
    private static readonly Dictionary<string, Action<HostStorage, uint>> Ways = new()
    {
        ["Write"] = static (storage, n) => storage.Write("best", $"{n}"),
        ["SetAsync"] = static (storage, n) => _ = storage.SetAsync("best", $"{n}"),
        ["TryReplaceAsync"] = static (storage, n) => _ = storage.TryReplaceAsync($"best {n}", null, $"{n}"),
        ["RemoveAsync"] = static (storage, n) => _ = storage.RemoveAsync($"best {n}"),
        ["SaveStore.SaveAsync"] = static (storage, n) => _ = Slots(storage).SaveAsync("best", n),
        ["SaveStore.ResetAsync"] = static (storage, n) => _ = Slots(storage).ResetAsync("best", n),
        ["SaveStore.RemoveAsync"] = static (storage, n) => _ = Slots(storage).RemoveAsync($"best {n}"),
        ["PlayerStorage.Saves"] = static (storage, n) => new PlayerStorage(storage).Saves.Write("best", $"{n}"),
        ["PlayerStorage.Settings"] = static (storage, n) => _ = Slots(new PlayerStorage(storage).Settings).SaveAsync("best", n),
    };

    public static TheoryData<string> AllWays => [.. Ways.Keys];

    internal static void Save(string way, HostStorage storage, uint number) => Ways[way](storage, number);

    internal static SaveStore<uint> Slots(HostStorage storage) =>
        new(storage, "demo", 1, static value => JsonValue.Create(value), static node => node!.GetValue<uint>());

    private static async Task<App> StartAsync(HostStorage storage, PluginDefinition game, Action<LogRecord>? echo = null)
    {
        var app = App.Create(new AppOptions(Plugins: [StoragePlugin.Instance, game], Host: new MultithreadedHost("test", coreBudget: 1, storage: storage), Echo: echo));
        await app.StartAsync();
        return app;
    }

    [Theory]
    [MemberData(nameof(AllWays))]
    public async Task ASystemSavesWithoutWaitingAndClosingTheGameWaitsForIt(string way)
    {
        var disk = new SlowDisk();
        var app = await StartAsync(disk, new PluginDefinition("game", register:
        [
            SystemDefinition.Define("game.save", on: CoreSchedules.Update, run: (HostStorage storage, TimeData time) => Save(way, storage, time.Frame)),
        ]));
        app.Step(0.1);
        app.Step(0.1);
        app.Step(0.1);
        Assert.Empty(disk.Written);

        var closing = app.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(closing.IsCompleted);
        disk.Open();
        await closing;
        Assert.Equal([0, 1, 2], disk.Numbers);
    }

    [Theory]
    [MemberData(nameof(AllWays))]
    public async Task WhatCannotBeSavedIsAnErrorInTheLogAndTheNextIsStillSaved(string way)
    {
        var disk = new SlowDisk { IsFull = true };
        await using var app = await StartAsync(disk, new PluginDefinition("game"));
        disk.Open();
        var storage = app.World.Resource<HostStorage>();
        Save(way, storage, 1);
        await storage.WrittenAsync();
        disk.IsFull = false;
        Save(way, storage, 2);
        await storage.WrittenAsync();
        app.Step(0.1);
        app.Step(0.1);

        Assert.Equal([2], disk.Numbers);
        var told = Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Error).Message;
        Assert.Matches("^\"(demo:)?best( 1)?\" was not (saved|removed): the disk is full$", told);
    }

    [Fact]
    public async Task WhatCannotBeSavedIsToldAlsoWhenTheLastStepsArePlayedAgainBeforeThat()
    {
        var disk = new SlowDisk { IsFull = true };
        await using var app = await StartAsync(disk, new PluginDefinition("game"));
        disk.Open();
        var storage = app.World.Resource<HostStorage>();
        var test = new SyncTest(app, 2);
        for (var step = 0; step < 3; step++)
        {
            test.BeforeStep();
            app.Step(0.1);
            if (step == 1)
            {
                storage.Write("best", "1");
                await storage.WrittenAsync();
            }
            Assert.Null(test.AfterStep());
        }

        Assert.Equal("\"best\" was not saved: the disk is full", Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Error).Message);
    }

    [Fact]
    public async Task ASaveThatFailsWhileTheGameClosesIsToldToo()
    {
        List<string> told = [];
        var disk = new SlowDisk { IsFull = true };
        var app = await StartAsync(disk, new PluginDefinition("game"), record => told.Add($"{record.Level} {record.Source}: {record.Message}"));
        app.World.Resource<HostStorage>().Write("best", "1");
        disk.Open();
        await app.DisposeAsync();

        Assert.Equal(["Error icicle.storage.report: \"best\" was not saved: the disk is full"], told);
    }

    [Fact]
    public async Task ALoadGivesWhatWasSavedJustBefore()
    {
        var disk = new SlowDisk();
        await using var app = await StartAsync(disk, new PluginDefinition("game"));
        SaveStore<uint> Saves() => Slots(new PlayerStorage(app.World.Resource<HostStorage>()).Saves);
        var save = Saves().SaveAsync("best", 7);
        var (load, slots) = (Saves().LoadAsync("best"), Saves().ListSlotsAsync());
        Assert.False(load.IsCompleted);
        disk.Open();

        Assert.Equal(7u, (await load)!.Data);
        Assert.Equal(["best"], await slots);
        Assert.True(save.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task WhatIsSavedIsWhatItWasWhenItWasAskedFor()
    {
        var disk = new SlowDisk();
        var saves = new SaveStore<JsonObject>(disk, "demo", 1, static value => value.DeepClone(), static node => node!.AsObject());
        var data = new JsonObject { ["gold"] = 3 };
        var first = saves.SaveAsync("a", data);
        var second = saves.SaveAsync("b", data);
        data["gold"] = 4;
        disk.Open();
        await first;
        await second;
        Assert.Equal(3, (int)(await saves.LoadAsync("b"))!.Data["gold"]!);
    }

    [Fact]
    public async Task APluginThatSetsUpAtOnceCanAlsoLoadWhatWasSaved()
    {
        List<string> done = [];
        var disk = new MemoryStorage();
        await disk.SetAsync("best", "12");
        await using var app = await StartAsync(disk, new PluginDefinition("game",
            startSync: (_, _) => done.Add("bound the keys"),
            start: async (ctx, _, cancel) => done.Add($"best {await ctx.World.Resource<HostStorage>().GetAsync("best", cancel)}")));

        Assert.Equal(["bound the keys", "best 12"], done);
    }
}
