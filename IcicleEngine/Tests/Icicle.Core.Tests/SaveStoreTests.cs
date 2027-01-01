using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class SaveStoreTests
{
    private static SaveStore<int> Store(HostStorage storage, int version = 1, Func<int, JsonNode?, int>? migrate = null) =>
        new(storage, "demo", version, value => JsonValue.Create(value), node => node!.GetValue<int>(), migrate);

    [Theory]
    [InlineData("{")]
    [InlineData("""{"version":0,"data":5}""")]
    [InlineData("""{"version":1,"version":1,"data":5}""")]
    [InlineData("""{"version":1,"data":"bad"}""")]
    [InlineData("""{"version":1,"savedAt":"bad","data":1}""")]
    public async Task UnreadableDataIsPreservedUntilAnExplicitReset(string raw)
    {
        var storage = new MemoryStorage();
        await storage.SetAsync("demo:a", raw);
        var store = Store(storage);
        var error = await Assert.ThrowsAsync<SaveSlotException>(async () => await store.SaveAsync("a", 2));
        Assert.Equal(SaveFailure.Corrupt, error.Failure);
        Assert.Equal(raw, await storage.GetAsync("demo:a"));
        await store.ResetAsync("a", 7);
        Assert.Equal(7, (await store.LoadAsync("a"))!.Data);
    }

    [Fact]
    public async Task ASaveKnowsWhenItWasMade()
    {
        var store = Store(new MemoryStorage());
        var before = DateTimeOffset.UtcNow;
        await store.SaveAsync("a", 1);
        var savedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(await store.LoadAsync("a"))!.SavedAt);
        Assert.InRange(savedAt, before.AddMilliseconds(-1), DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ProjectsAndProfilesIsolateSavesSettingsAndRecoveryOnOneOrigin()
    {
        var shared = new MemoryStorage();
        var gameA = PlayerStorage.ForProject(shared, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var gameB = PlayerStorage.ForProject(shared, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        var a = new PlayerStorage(gameA, "local/1");
        var b = new PlayerStorage(gameB, "local/1");
        var other = new PlayerStorage(gameA, "local");
        await Store(a.Saves).SaveAsync("level", 13);
        await Store(a.Saves).SaveAsync("level", 15);
        await Store(a.Settings).SaveAsync("level", 8);
        Assert.Null(await Store(b.Saves).LoadAsync("level"));
        Assert.Null(await Store(other.Saves).RestorePreviousAsync("level"));
        Assert.Empty(await Store(other.Settings).ListSlotsAsync());
        Assert.Equal(8, (await Store(a.Settings).LoadAsync("level"))!.Data);
        var reopened = new PlayerStorage(gameA, "local/1");
        Assert.Equal(15, (await Store(reopened.Saves).LoadAsync("level"))!.Data);
        Assert.Equal(13, (await Store(reopened.Saves).RestorePreviousAsync("level"))!.Data);
        Assert.Equal(["level"], await Store(reopened.Saves).ListSlotsAsync());
    }

    [Fact]
    public async Task FailedMigrationAndCanceledWritePreserveTheOldVersion()
    {
        var storage = new MemoryStorage();
        var original = Store(storage);
        await original.SaveAsync("a", 23);
        var upgraded = Store(storage, 2, (_, _) => throw new FormatException("invalid"));
        var failed = await Assert.ThrowsAsync<SaveSlotException>(async () => await upgraded.SaveAsync("a", 7));
        Assert.Equal(SaveFailure.MigrationFailed, failed.Failure);
        Assert.IsType<FormatException>(failed.InnerException);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await original.SaveAsync("a", 10, new CancellationToken(true)));
        Assert.Equal(23, (await original.LoadAsync("a"))!.Data);
    }

    [Fact]
    public async Task IncompatibleWriterCannotReplaceTheLastValidSave()
    {
        var storage = new MemoryStorage();
        await Store(storage).SaveAsync("a", 5);
        var writer = new SaveStore<int>(storage, "demo", 1, _ => JsonValue.Create("bad"), node => node!.GetValue<int>());
        var ex = await Assert.ThrowsAsync<SaveSlotException>(async () => await writer.SaveAsync("a", 8));
        Assert.Equal(SaveFailure.Corrupt, ex.Failure);
        Assert.Equal(5, (await Store(storage).LoadAsync("a"))!.Data);
    }

    /// <summary>A System only asks for a save, so the call itself does not fail; the log is told.</summary>
    [Fact]
    public async Task WhatCannotBeWrittenFailsTheSaveAndNotTheSystemThatAskedForIt()
    {
        var storage = new MemoryStorage();
        await Store(storage).SaveAsync("a", 5);
        var writer = new SaveStore<double>(storage, "demo", 1, static value => JsonValue.Create(value), static node => node!.GetValue<double>());

        var save = writer.SaveAsync("a", double.NaN);

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await save);
        Assert.True(storage.TryTakeFailure(out var failure));
        Assert.StartsWith("\"demo:a\" was not saved: ", failure, StringComparison.Ordinal);
        Assert.Equal(5, (await Store(storage).LoadAsync("a"))!.Data);
    }

    [Fact]
    public async Task CorruptPrimaryCanBeRecoveredWithoutLeakingBackupSlots()
    {
        var storage = new MemoryStorage();
        var store = Store(storage);
        await store.SaveAsync("a", 11);
        await store.SaveAsync("a", 29);
        await storage.SetAsync("demo:a", "{");
        await Assert.ThrowsAsync<SaveSlotException>(async () => await store.LoadAsync("a"));
        Assert.Equal(11, (await store.RestorePreviousAsync("a"))!.Data);
        Assert.Equal(11, (await store.LoadAsync("a"))!.Data);
        Assert.Equal(["a"], await store.ListSlotsAsync());
        await store.RemoveAsync("a");
        Assert.Null(await store.RestorePreviousAsync("a"));
        Assert.Empty(await store.ListSlotsAsync());
    }

    [Fact]
    public async Task AnInterleavedUpgradeWinsOverAStaleWriter()
    {
        var storage = new MemoryStorage();
        await Store(storage).SaveAsync("a", 1);
        var writer = new SaveStore<int>(storage, "demo", 1, value =>
        {
            storage.SetAsync("demo:a", """{"version":2,"data":42}""").GetAwaiter().GetResult();
            return JsonValue.Create(value);
        }, node => node!.GetValue<int>());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await writer.SaveAsync("a", 2));
        Assert.Equal(42, (await Store(storage, 2).LoadAsync("a"))!.Data);
    }

    [Fact]
    public async Task DowngradeCannotReadOrOverwriteANewerSlot()
    {
        var storage = new MemoryStorage();
        await Store(storage, 2).SaveAsync("a", 17);
        var older = Store(storage);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await older.LoadAsync("a"));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await older.SaveAsync("a", 9));
        Assert.Equal(17, (await Store(storage, 2).LoadAsync("a"))!.Data);
    }
}
