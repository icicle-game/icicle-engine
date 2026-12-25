using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Xunit;
using FakeAssets = Icicle.Editor.Tests.TimelineAndVfxPanelTests.FakeAssetCatalogue;
using Store = Icicle.Editor.Tests.TimelineAndVfxPanelTests.MemoryLayoutStore;

namespace Icicle.Editor.Tests;

public sealed class LinkedAssetSessionTests
{
    private const string Kind = "test.fx";
    private const string LinkComponent = "test.Link";

    private sealed record Linked(string Entity, string App, string? Path);

    private sealed class SlowStore(Queue<TaskCompletionSource<string?>> reads) : ILayoutStore
    {
        public List<string> Writes { get; } = [];
        public Task<string?> ReadAsync() => reads.Dequeue().Task;
        public Task WriteAsync(string text)
        {
            Writes.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public required SelectionModel Selection { get; init; }
        public required AppSession Main { get; init; }
        public required FakeAssets Assets { get; init; }
        public required Dictionary<string, string?> Links { get; init; }
        public required List<string> Reads { get; init; }
        public required LinkedAssetSession<Linked, JsonObject, JsonObject> Session { get; init; }
        public required List<EditorToast> Toasts { get; init; }
        public int Switches { get; set; }

        public void Select(string? id) =>
            Selection.Set(id is null ? SelectionOps.Empty : SelectionOps.Of([id], id, StringComparer.Ordinal));

        public async Task FollowAsync(Func<bool> until)
        {
            var deadline = Environment.TickCount64 + 2000;
            while (!until())
            {
                Session.Frame();
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("Session did not follow.");
                await Task.Delay(2);
            }
        }
    }

    private static LinkedTargetReader<Linked> Reader(Dictionary<string, string?> links, List<string> reads) => new(
        [LinkComponent],
        (app, id) =>
        {
            lock (reads) reads.Add($"{app.Id}:{id}");
            return Task.FromResult<Linked?>(new Linked(id, app.Id, links.GetValueOrDefault(id)));
        },
        static (a, b) => a == b,
        static t => t.Path);

    private static Rig CreateRig(ILayoutStore? store = null, params string[] paths)
    {
        var selection = new SelectionModel();
        var main = TimelineAndVfxPanelTests.CreateSession("main", selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var assets = new FakeAssets();
        foreach (var p in paths) assets.Add(Kind, p);
        var links = new Dictionary<string, string?>(StringComparer.Ordinal);
        var reads = new List<string>();
        var toasts = new List<EditorToast>();
        Rig? rig = null;
        var documents = new AssetDocuments<JsonObject>(new AssetDocumentsOptions<JsonObject>(
            main, Kind, ".fx",
            static (_, json) => Task.FromResult(json ?? new JsonObject()),
            assets.NameOf, static doc => doc, static _ => { }, static () => { }));
        var session = new LinkedAssetSession<Linked, JsonObject, JsonObject>(new LinkedAssetSessionOptions<Linked, JsonObject, JsonObject>(
            "test", Kind, main, null, () => selection.Current, assets, documents, Reader(links, reads),
            ReadLayout: static t => (JsonObject?)t?.DeepClone() ?? new JsonObject(),
            WriteLayout: static l => (JsonObject)l.DeepClone(),
            Store: store,
            File: "test.toml",
            Toast: toasts.Add,
            Switching: () => rig!.Switches++,
            Rebuild: static () => { }));
        rig = new Rig
        {
            Selection = selection,
            Main = main,
            Assets = assets,
            Links = links,
            Reads = reads,
            Session = session,
            Toasts = toasts,
        };
        return rig;
    }

    [Fact]
    public async Task OpensTheAssetTheActiveEntityLinksUntilOneIsOpenedByHand()
    {
        var rig = CreateRig(null, "fx/a.fx", "fx/b.fx", "fx/c.fx");
        rig.Links["ea"] = "fx/a.fx";
        rig.Links["eb"] = "fx/b.fx";
        rig.Links["plain"] = null;
        var session = rig.Session;

        rig.Select("ea");
        await rig.FollowAsync(() => session.Open?.Path == "fx/a.fx");

        // An Entity that links nothing leaves the open asset alone.
        rig.Select("plain");
        await rig.FollowAsync(() => session.Target?.Entity == "plain");
        Assert.Equal("fx/a.fx", session.Open?.Path);

        rig.Select("eb");
        await rig.FollowAsync(() => session.Open?.Path == "fx/b.fx");

        // Reopening the auto-linked asset by hand pins it: the link no longer moves it.
        session.Load("fx/b.fx");
        rig.Select("ea");
        await rig.FollowAsync(() => session.Target?.Entity == "ea");
        Assert.Equal("fx/b.fx", session.Open?.Path);

        // Opened by hand: the link no longer moves it, and a hand-opened link stays put too.
        session.Load("fx/c.fx");
        rig.Select("ea");
        await rig.FollowAsync(() => session.Target?.Entity == "ea");
        Assert.Equal("fx/c.fx", session.Open?.Path);
        session.Load("fx/a.fx");
        rig.Select("eb");
        await rig.FollowAsync(() => session.Target?.Entity == "eb");
        Assert.Equal("fx/a.fx", session.Open?.Path);

        // Reopening the open asset reads it again but switches nothing.
        session.Load("fx/a.fx");
        Assert.Equal(4, rig.Switches);
        Assert.Equal(["fx/a.fx", "fx/c.fx", "fx/b.fx"], session.Recent);

        rig.Select(null);
        await rig.FollowAsync(() => session.Target is null);
        Assert.Equal("fx/a.fx", session.Open?.Path);
    }

    [Fact]
    public async Task ReadsTheActiveEntityInTheAppThatShowsIt()
    {
        var selection = new SelectionModel();
        var main = TimelineAndVfxPanelTests.CreateSession("main", selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var game = TimelineAndVfxPanelTests.CreateSession("play", selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var play = new CorePanelTestHarness.PlayDriver(main, game);
        var reads = new List<string>();
        var followed = new List<(string? From, string? To)>();
        var follow = new ActiveEntityFollow<Linked>(new ActiveEntityFollowOptions<Linked>(
            "test", main, play.Session, () => selection.Current, Reader([], reads),
            (from, to) => followed.Add((from?.App + ":" + from?.Entity, to?.App + ":" + to?.Entity))));

        async Task Follow(string? id, string? expect)
        {
            selection.Set(id is null ? SelectionOps.Empty : SelectionOps.Of([id], id, StringComparer.Ordinal));
            var deadline = Environment.TickCount64 + 2000;
            while ((follow.Target is null ? null : $"{follow.Target.App}:{follow.Target.Entity}") != expect)
            {
                follow.Frame();
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"Expected {expect}.");
                await Task.Delay(2);
            }
        }

        await Follow("hero", "main:hero");
        await play.ToggleAsync();

        // Play starting reads the same Active Entity again.
        follow.Frame();
        await WaitUntilAsync(() => { lock (reads) return reads.Count == 2; });
        await Follow("#3", "play:#3");
        await Follow("hero", "main:hero");
        await play.ToggleAsync();
        await Follow("#3", "main:#3");
        await Follow(null, null);
        Assert.Equal(["main:hero", "main:hero", "play:#3", "main:hero", "main:#3"], reads);
        Assert.Equal((":", "main:hero"), followed[0]);
        Assert.Equal(("main:#3", ":"), followed[^1]);
    }

    [Fact]
    public async Task AFailedReadIsNeverShown_ATransientOneIsReadAgainAndAnotherIsReported()
    {
        var selection = new SelectionModel();
        var main = TimelineAndVfxPanelTests.CreateSession("main", selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var reads = new List<string>();
        var busyOnce = true;
        var follow = new ActiveEntityFollow<Linked>(new ActiveEntityFollowOptions<Linked>(
            "failingfollow", main, null, () => selection.Current,
            new LinkedTargetReader<Linked>([LinkComponent], (_, id) =>
            {
                lock (reads) reads.Add(id);
                if (id == "busy" && busyOnce)
                {
                    busyOnce = false;
                    return Task.FromException<Linked?>(new IcicleError(IcicleErrorCodes.Busy, "stepping"));
                }
                return id == "broken"
                    ? Task.FromException<Linked?>(new IcicleError(IcicleErrorCodes.MethodFailed, "read failed"))
                    : Task.FromResult<Linked?>(new Linked(id, "main", null));
            }),
            static (_, _) => { }));
        var reported = new List<string>();
        void OnError(EditorAsyncFailure failure)
        {
            if (failure.Context == "failingfollow.follow")
                lock (reported) reported.Add(failure.Exception.Message);
        }

        async Task Follow(string id, Func<bool> until)
        {
            selection.Set(SelectionOps.Of([id], id, StringComparer.Ordinal));
            var deadline = Environment.TickCount64 + 2000;
            while (!until())
            {
                follow.Frame();
                if (Environment.TickCount64 >= deadline) throw new TimeoutException($"Did not follow {id}.");
                await Task.Delay(2);
            }
        }

        EditorAsync.UnexpectedError += OnError;
        try
        {
            await Follow("hero", () => follow.Target?.Entity == "hero");
            await Follow("busy", () => follow.Target?.Entity == "busy");
            await Follow("broken", () => follow.Target is null && reported.Count == 1);
            follow.Frame();
            follow.Frame();

            lock (reads) Assert.Equal(["hero", "busy", "busy", "broken"], reads);
            Assert.Equal(["read failed"], reported);
        }
        finally
        {
            EditorAsync.UnexpectedError -= OnError;
        }
    }

    [Fact]
    public void DropsAReadThatAnswersAfterANewerOneStarted()
    {
        var selection = new SelectionModel();
        var main = TimelineAndVfxPanelTests.CreateSession("main", selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        // Answers resume their read only when the test drains the pump, so a drained answer has had its say.
        var pump = new EditorTaskPump();
        var pending = new Dictionary<string, TaskCompletionSource<Linked?>>(StringComparer.Ordinal);
        var followed = 0;
        var follow = new ActiveEntityFollow<Linked>(new ActiveEntityFollowOptions<Linked>(
            "test", main, null, () => selection.Current,
            new LinkedTargetReader<Linked>([LinkComponent], (_, id) =>
            {
                var read = new TaskCompletionSource<Linked?>();
                pending[id] = read;
                return read.Task;
            }, static (a, b) => a == b),
            (_, _) => followed++));

        void Answer(string id, string? path)
        {
            pending[id].SetResult(new Linked(id, "main", path));
            Assert.NotEqual(0, pump.Drain());
        }

        selection.Set(SelectionOps.Of(["a"], "a", StringComparer.Ordinal));
        pump.RunScoped(follow.Frame);
        selection.Set(SelectionOps.Of(["b"], "b", StringComparer.Ordinal));
        pump.RunScoped(follow.Frame);
        Answer("b", null);
        Assert.Equal("b", follow.Target?.Entity);
        Answer("a", null);
        Assert.Equal("b", follow.Target?.Entity);

        // A Project opening also drops the read in flight.
        follow.Refresh();
        pump.RunScoped(follow.Frame);
        follow.Opened();
        Answer("b", "late");
        Assert.Null(follow.Target);
        Assert.Equal(1, followed);
    }

    [Fact]
    public async Task ReadsAgainOnUndoAndOnlyForTheReadersOwnComponents()
    {
        var rig = CreateRig();
        rig.Select("hero");
        await rig.FollowAsync(() => rig.Session.Target is not null);
        int Reads() { lock (rig.Reads) return rig.Reads.Count; }

        rig.Session.Changed(rig.Main, new HashSet<string>(StringComparer.Ordinal) { "test.Other" });
        rig.Session.Frame();
        // A change in the Play App says nothing about what the Edit App shows.
        var game = TimelineAndVfxPanelTests.CreateSession("play", rig.Selection, static (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        rig.Session.Changed(game, null);
        rig.Session.Frame();
        Assert.Equal(1, Reads());

        rig.Session.Changed(rig.Main, new HashSet<string>(StringComparer.Ordinal) { LinkComponent });
        rig.Session.Frame();
        rig.Session.Changed(rig.Main, null);
        rig.Session.Frame();
        rig.Session.Refresh();
        rig.Session.Frame();
        await rig.Main.Undo.GroupAsync(static _ => "edit", static g =>
        {
            g.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = "hero" }]));
            return Task.CompletedTask;
        });
        rig.Session.Frame();
        rig.Session.Frame();
        await WaitUntilAsync(() => Reads() == 5);
    }

    [Fact]
    public async Task FollowsARenamedOpenAssetWithItsLayoutAndRecentEntry()
    {
        var store = new Store();
        var rig = CreateRig(store, "fx/a.fx", "fx/b.fx");
        var session = rig.Session;
        session.Load("fx/b.fx");
        session.LayoutOf("fx/b.fx")["stale"] = 1.0;
        session.Load("fx/a.fx");
        session.LayoutOf("fx/a.fx")["spawn"] = 2.0;
        session.Save();
        Assert.Equal(["fx/a.fx", "fx/b.fx"], session.Recent);

        // Renamed onto a path that was in the recent list: one entry, carrying the open asset's layout.
        rig.Assets.Move(Kind, "fx/a.fx", "fx/b.fx");
        Assert.Equal("fx/b.fx", session.Open?.Path);
        Assert.Equal(["fx/b.fx"], session.Recent);
        Assert.Equal(2.0, session.LayoutOf("fx/b.fx")["spawn"]!.GetValue<double>());
        Assert.Null(session.LayoutOf("fx/b.fx")["stale"]);

        var stored = TomlCodec.Parse(store.Text!);
        Assert.Equal(["fx/b.fx"], stored["recent"]!.AsArray().Select(static n => n!.GetValue<string>()));
        Assert.Null(stored["fx/a.fx"]);
        Assert.Equal(2.0, stored["fx/b.fx"]!["spawn"]!.GetValue<double>());
    }

    [Fact]
    public void KeepsTheSixLatestInRecentAndPrunesDeletedAssets()
    {
        var store = new Store();
        var paths = Enumerable.Range(1, 8).Select(static i => $"fx/{i}.fx").ToArray();
        var rig = CreateRig(store, paths);
        foreach (var p in paths) rig.Session.Load(p);
        rig.Session.Load("fx/4.fx");
        Assert.Equal(["fx/4.fx", "fx/8.fx", "fx/7.fx", "fx/6.fx", "fx/5.fx", "fx/3.fx"], rig.Session.Recent);

        rig.Assets.Remove("fx/7.fx");
        Assert.Equal(["fx/4.fx", "fx/8.fx", "fx/6.fx", "fx/5.fx", "fx/3.fx"], rig.Session.Recent);
        Assert.Equal(rig.Session.Recent, TomlCodec.Parse(store.Text!)["recent"]!.AsArray().Select(static n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task OpenedReadsLayoutsAndRecentBackAndIgnoresAStaleRead()
    {
        var store = new Store();
        var first = CreateRig(store, "fx/a.fx", "fx/b.fx");
        first.Session.Load("fx/b.fx");
        first.Session.Load("fx/a.fx");
        first.Session.LayoutOf("fx/a.fx")["spawn"] = 3.0;
        first.Session.Save();

        var reads = new Queue<TaskCompletionSource<string?>>();
        var current = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.Enqueue(current);
        reads.Enqueue(stale);
        reads.Enqueue(latest);
        var rig = CreateRig(new SlowStore(reads), "fx/a.fx", "fx/b.fx");
        rig.Select("hero");

        // Following the Active Entity while the store is read does not drop the read.
        var opened = rig.Session.OpenedAsync();
        await rig.FollowAsync(() => rig.Session.Target is not null);
        current.SetResult(store.Text);
        await opened;
        Assert.Null(rig.Session.Open);
        // The Panel drops its gestures and selection as when it switches to another asset.
        Assert.Equal(1, rig.Switches);
        Assert.Equal(["fx/a.fx", "fx/b.fx"], rig.Session.Recent);
        Assert.Equal(3.0, rig.Session.LayoutOf("fx/a.fx")["spawn"]!.GetValue<double>());

        // Of two Projects opened in a row, only the later read lands.
        var older = rig.Session.OpenedAsync();
        var newer = rig.Session.OpenedAsync();
        Assert.Empty(rig.Session.Recent);
        latest.SetResult(null);
        await newer;
        stale.SetResult(store.Text);
        await older;
        Assert.Empty(rig.Session.Recent);
        Assert.Null(rig.Session.LayoutOf("fx/a.fx")["spawn"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableStoreIsNotWrittenUntilAReadSucceedsAndToastsOnceWhy(bool io)
    {
        const string bad = "recent = [\"fx/a.fx\"";
        Exception error = io ? new IOException("The file is locked by another process.") : Assert.ThrowsAny<FormatException>(() => TomlCodec.Parse(bad));
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (io) first.SetException(error);
        else first.SetResult(bad);
        var second = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.SetResult("recent = [\"fx/b.fx\"]\n");
        var store = new SlowStore(new Queue<TaskCompletionSource<string?>>([first, second]));
        var rig = CreateRig(store, "fx/a.fx", "fx/b.fx");

        await rig.Session.OpenedAsync();
        rig.Session.Load("fx/a.fx");
        rig.Session.LayoutOf("fx/a.fx")["spawn"] = 1.0;
        rig.Session.Save();

        // Layouts still work for the session; the file is never written.
        Assert.Equal(["fx/a.fx"], rig.Session.Recent);
        Assert.Empty(store.Writes);
        var toast = Assert.Single(rig.Toasts);
        Assert.Equal(ToastKind.Error, toast.Kind);
        Assert.Equal("Couldn't read “test.toml”. Changes to it won't be saved until the project is opened again. Delete the file to reset it.", toast.Text(MessageCatalog.EnUs));
        Assert.Equal(error.Message, toast.Detail);

        // The next Project open that reads the file saves again.
        await rig.Session.OpenedAsync();
        rig.Session.Load("fx/a.fx");
        Assert.Single(rig.Toasts);
        Assert.Equal(["fx/a.fx", "fx/b.fx"], TomlCodec.Parse(Assert.Single(store.Writes))["recent"]!.AsArray().Select(static n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task AFailedReadOfAnEarlierProjectNeitherToastsNorStopsSaving_AndAnEmptyFileReadsAsNone()
    {
        var stale = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SlowStore(new Queue<TaskCompletionSource<string?>>([stale, latest]));
        var rig = CreateRig(store, "fx/a.fx");

        var older = rig.Session.OpenedAsync();
        var newer = rig.Session.OpenedAsync();
        latest.SetResult(" \n\t\n");
        await newer;
        stale.SetException(new IOException("The file is locked by another process."));
        await older;

        rig.Session.Load("fx/a.fx");
        Assert.Empty(rig.Toasts);
        Assert.Single(store.Writes);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Condition was not met before timeout.");
            await Task.Delay(2);
        }
    }
}
