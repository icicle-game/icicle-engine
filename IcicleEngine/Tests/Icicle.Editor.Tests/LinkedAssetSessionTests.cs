using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.Editor.Vfx;
using Xunit;
using Store = Icicle.Editor.Tests.CorePanelTestHarness.MemoryLayoutStore;

namespace Icicle.Editor.Tests;

public sealed class LinkedAssetSessionTests
{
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

    private sealed class Rig : IAsyncDisposable
    {
        public required RealAppRig Apps { get; init; }
        public SelectionModel Selection => Apps.Selection;
        public AppSession Main => Apps.Main;
        public required Dictionary<string, string?> Links { get; init; }
        public required List<string> Reads { get; init; }
        public required LinkedAssetSession<Linked, JsonObject, JsonObject> Session { get; init; }
        public int Switches { get; set; }

        public void Select(string? id) =>
            Selection.Set(id is null ? SelectionOps.Empty : SelectionOps.Of([id], id, StringComparer.Ordinal));

        /// <summary>Changes the files of the Project and shows the session what is there now.</summary>
        public async Task ChangeAsync(params (string Method, JsonObject Params)[] calls)
        {
            foreach (var (method, given) in calls) await Main.CallAsync(method, given);
            await Apps.Assets.PullAsync();
        }

        public ValueTask DisposeAsync() => Apps.DisposeAsync();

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

    private static async Task<Rig> StartAsync(ILayoutStore? store = null, params string[] paths)
    {
        var apps = new RealAppRig(paths.ToDictionary(static p => p, static _ => VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument())));
        await apps.StartAsync();
        var links = new Dictionary<string, string?>(StringComparer.Ordinal);
        var reads = new List<string>();
        Rig? rig = null;
        var documents = new AssetDocuments<JsonObject>(new AssetDocumentsOptions<JsonObject>(
            apps.Main, VfxGraphPanel.VfxKind, AssetSuffixes.Vfx,
            static (_, json) => Task.FromResult(json ?? new JsonObject()),
            apps.Assets.NameOf, static doc => doc, static _ => { }, static () => { }));
        var session = new LinkedAssetSession<Linked, JsonObject, JsonObject>(new LinkedAssetSessionOptions<Linked, JsonObject, JsonObject>(
            "test", VfxGraphPanel.VfxKind, apps.Main, null, () => apps.Selection.Current, apps.Assets, documents, Reader(links, reads),
            ReadLayout: static t => (JsonObject?)t?.DeepClone() ?? new JsonObject(),
            WriteLayout: static l => (JsonObject)l.DeepClone(),
            Store: () => store,
            File: "test.toml",
            Toast: apps.Services.Toast,
            Switching: () => rig!.Switches++,
            Rebuild: static () => { }));
        return rig = new Rig { Apps = apps, Links = links, Reads = reads, Session = session };
    }

    [Fact]
    public async Task OpensTheAssetTheActiveEntityLinksUntilOneIsOpenedByHand()
    {
        await using var rig = await StartAsync(null, "fx/a.vfx", "fx/b.vfx", "fx/c.vfx");
        rig.Links["ea"] = "fx/a.vfx";
        rig.Links["eb"] = "fx/b.vfx";
        rig.Links["plain"] = null;
        var session = rig.Session;

        rig.Select("ea");
        await rig.FollowAsync(() => session.Open?.Path == "fx/a.vfx");

        // An Entity that links nothing leaves the open asset alone.
        rig.Select("plain");
        await rig.FollowAsync(() => session.Target?.Entity == "plain");
        Assert.Equal("fx/a.vfx", session.Open?.Path);

        rig.Select("eb");
        await rig.FollowAsync(() => session.Open?.Path == "fx/b.vfx");

        // Reopening the auto-linked asset by hand pins it: the link no longer moves it.
        session.Load("fx/b.vfx");
        rig.Select("ea");
        await rig.FollowAsync(() => session.Target?.Entity == "ea");
        Assert.Equal("fx/b.vfx", session.Open?.Path);

        // Opened by hand: the link no longer moves it, and a hand-opened link stays put too.
        session.Load("fx/c.vfx");
        rig.Select("ea");
        await rig.FollowAsync(() => session.Target?.Entity == "ea");
        Assert.Equal("fx/c.vfx", session.Open?.Path);
        session.Load("fx/a.vfx");
        rig.Select("eb");
        await rig.FollowAsync(() => session.Target?.Entity == "eb");
        Assert.Equal("fx/a.vfx", session.Open?.Path);

        // Reopening the open asset reads it again but switches nothing.
        session.Load("fx/a.vfx");
        Assert.Equal(4, rig.Switches);
        Assert.Equal(["fx/a.vfx", "fx/c.vfx", "fx/b.vfx"], session.Recent);

        rig.Select(null);
        await rig.FollowAsync(() => session.Target is null);
        Assert.Equal("fx/a.vfx", session.Open?.Path);
    }

    [Fact]
    public async Task ReadsTheActiveEntityInTheAppThatShowsIt()
    {
        await using var apps = new RealAppRig();
        var (selection, main) = (apps.Selection, apps.Main);
        await apps.StartAsync();
        apps.Show();
        var reads = new List<string>();
        var followed = new List<(string? From, string? To)>();
        var follow = new ActiveEntityFollow<Linked>(new ActiveEntityFollowOptions<Linked>(
            "test", main, apps.Play, () => selection.Current, Reader([], reads),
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
        await apps.PlayAsync();

        // Play starting reads the same Active Entity again.
        follow.Frame();
        await WaitUntilAsync(() => { lock (reads) return reads.Count == 2; });
        await Follow("#3", "play:#3");
        await Follow("hero", "main:hero");
        await apps.PlayAsync();
        await Follow("#3", "main:#3");
        await Follow(null, null);
        Assert.Equal(["main:hero", "main:hero", "play:#3", "main:hero", "main:#3"], reads);
        Assert.Equal((":", "main:hero"), followed[0]);
        Assert.Equal(("main:#3", ":"), followed[^1]);
    }

    [Fact]
    public async Task AFailedReadIsNeverShown_ATransientOneIsReadAgainAndAnotherIsReported()
    {
        await using var apps = new RealAppRig();
        var (selection, main) = (apps.Selection, apps.Main);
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
    public async Task DropsAReadThatAnswersAfterANewerOneStarted()
    {
        await using var apps = new RealAppRig();
        var (selection, main) = (apps.Selection, apps.Main);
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
        await using var rig = await StartAsync();
        rig.Select("hero");
        await rig.FollowAsync(() => rig.Session.Target is not null);
        int Reads() { lock (rig.Reads) return rig.Reads.Count; }

        rig.Session.Changed(rig.Main, new HashSet<string>(StringComparer.Ordinal) { "test.Other" });
        rig.Session.Frame();
        // A change in the Play App says nothing about what the Edit App shows.
        rig.Session.Changed(rig.Apps.Game, null);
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
        await using var rig = await StartAsync(store, "fx/a.vfx", "fx/b.vfx");
        var session = rig.Session;
        await session.OpenedAsync();
        session.Load("fx/b.vfx");
        session.LayoutOf("fx/b.vfx")["stale"] = 1.0;
        session.Load("fx/a.vfx");
        session.LayoutOf("fx/a.vfx")["spawn"] = 2.0;
        session.Save();
        Assert.Equal(["fx/a.vfx", "fx/b.vfx"], session.Recent);

        // Renamed onto a path that was in the recent list: one entry, carrying the open asset's layout.
        await rig.ChangeAsync(
            ("asset.delete", new JsonObject { ["path"] = "fx/b.vfx" }),
            ("asset.move", new JsonObject { ["from"] = "fx/a.vfx", ["to"] = "fx/b.vfx" }));
        Assert.Equal("fx/b.vfx", session.Open?.Path);
        Assert.Equal(["fx/b.vfx"], session.Recent);
        Assert.Equal(2.0, session.LayoutOf("fx/b.vfx")["spawn"]!.GetValue<double>());
        Assert.Null(session.LayoutOf("fx/b.vfx")["stale"]);

        var stored = TomlCodec.Parse(store.Text!);
        Assert.Equal(["fx/b.vfx"], stored["recent"]!.AsArray().Select(static n => n!.GetValue<string>()));
        Assert.Null(stored["fx/a.vfx"]);
        Assert.Equal(2.0, stored["fx/b.vfx"]!["spawn"]!.GetValue<double>());
    }

    [Fact]
    public async Task KeepsTheSixLatestInRecentAndPrunesDeletedAssets()
    {
        var store = new Store();
        var paths = Enumerable.Range(1, 8).Select(static i => $"fx/{i}.vfx").ToArray();
        await using var rig = await StartAsync(store, paths);
        await rig.Session.OpenedAsync();
        foreach (var p in paths) rig.Session.Load(p);
        rig.Session.Load("fx/4.vfx");
        Assert.Equal(["fx/4.vfx", "fx/8.vfx", "fx/7.vfx", "fx/6.vfx", "fx/5.vfx", "fx/3.vfx"], rig.Session.Recent);

        await rig.ChangeAsync(("asset.delete", new JsonObject { ["path"] = "fx/7.vfx" }));
        Assert.Equal(["fx/4.vfx", "fx/8.vfx", "fx/6.vfx", "fx/5.vfx", "fx/3.vfx"], rig.Session.Recent);
        Assert.Equal(rig.Session.Recent, TomlCodec.Parse(store.Text!)["recent"]!.AsArray().Select(static n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task OpenedReadsLayoutsAndRecentBackAndIgnoresAStaleRead()
    {
        var store = new Store();
        await using var first = await StartAsync(store, "fx/a.vfx", "fx/b.vfx");
        await first.Session.OpenedAsync();
        first.Session.Load("fx/b.vfx");
        first.Session.Load("fx/a.vfx");
        first.Session.LayoutOf("fx/a.vfx")["spawn"] = 3.0;
        first.Session.Save();

        var reads = new Queue<TaskCompletionSource<string?>>();
        var current = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.Enqueue(current);
        reads.Enqueue(stale);
        reads.Enqueue(latest);
        await using var rig = await StartAsync(new SlowStore(reads), "fx/a.vfx", "fx/b.vfx");
        rig.Select("hero");

        // Following the Active Entity while the store is read does not drop the read.
        var opened = rig.Session.OpenedAsync();
        await rig.FollowAsync(() => rig.Session.Target is not null);
        current.SetResult(store.Text);
        await opened;
        Assert.Null(rig.Session.Open);
        // The Panel drops its gestures and selection as when it switches to another asset.
        Assert.Equal(1, rig.Switches);
        Assert.Equal(["fx/a.vfx", "fx/b.vfx"], rig.Session.Recent);
        Assert.Equal(3.0, rig.Session.LayoutOf("fx/a.vfx")["spawn"]!.GetValue<double>());

        // Of two Projects opened in a row, only the later read lands.
        var older = rig.Session.OpenedAsync();
        var newer = rig.Session.OpenedAsync();
        Assert.Empty(rig.Session.Recent);
        latest.SetResult(null);
        await newer;
        stale.SetResult(store.Text);
        await older;
        Assert.Empty(rig.Session.Recent);
        Assert.Null(rig.Session.LayoutOf("fx/a.vfx")["spawn"]);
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
