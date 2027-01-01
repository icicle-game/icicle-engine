using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

public sealed class CacheCodeDocumentTests
{
    [Fact]
    public async Task LogicGraphWiringAndThresholdChangesAreCheckedAndUndoable()
    {
        const string path = "Assets/Gate.logic";
        await using var rig = new RealAppRig(new Dictionary<string, string> { [path] = TomlEmitter.Emit(LogicGraph.ScoringGate(2).ToJson()) });
        await rig.StartAsync();
        bool Opens() => LogicGraph.Parse(TomlParser.Parse(rig.Text(path))).Evaluate(new(), true).Open;
        var doc = Inspector.LogicEditor.Documents(rig.Assets, _ => { }, () => { }).At(path);
        await rig.ReadAsync(doc);
        var undo = rig.Undo;
        var graph = Assert.IsType<LogicGraph>(doc.Doc);
        Assert.Throws<FormatException>(() => Inspector.LogicEditor.Connect(graph, "next", 0, "score"));
        Assert.Throws<FormatException>(() => Inspector.LogicEditor.Connect(graph, "next", 1, "next"));
        var easier = Inspector.LogicEditor.Constant(graph, "threshold", 1);
        await rig.DoAsync(() => undo.GroupAsync(_ => "Change", g => doc.CommitAsync(easier, g)));
        Assert.True(Opens());
        await rig.DoAsync(() => undo.UndoAsync());
        Assert.False(Opens());
        await rig.DoAsync(() => undo.RedoAsync());
        Assert.True(Opens());
        var alternate = Inspector.LogicEditor.Connect(doc.Doc!, "open", 0, "score");
        await rig.DoAsync(() => undo.GroupAsync(_ => "Connect", g => doc.CommitAsync(alternate, g)));
        Assert.False(Opens());
        var added = Inspector.LogicEditor.Add(alternate, LogicOp.And);
        Assert.Equal(alternate.Nodes.Count + 1, added.Nodes.Count);
        var unlinked = added.Nodes[^1];
        Assert.Equal(LogicOp.And, unlinked.Op);
        Assert.True(Inspector.LogicEditor.CanRemove(added, unlinked.Id));
        Assert.False(Inspector.LogicEditor.CanRemove(added, "score"));
        Assert.Equal(alternate.Nodes, Inspector.LogicEditor.Remove(added, unlinked.Id).Nodes);
    }

    [Fact]
    public async Task ASizeOfTheGroundIsUndoneWithTheHeightsThatWereCutOff()
    {
        const string path = "Assets/Valley.terrain";
        var valley = new TerrainField(128).Raise(new(40, 0), 8, 2);
        await using var rig = new RealAppRig(new Dictionary<string, string> { [path] = TomlEmitter.Emit(valley.ToJson()) });
        await rig.StartAsync();
        TerrainField Disk() => TerrainField.Parse(TomlParser.Parse(rig.Text(path)));
        var doc = new GroundFiles(rig.Assets, _ => { }, () => { }).Terrains.At(path);
        await rig.ReadAsync(doc);
        await rig.DoAsync(() => rig.Undo.GroupAsync(_ => "Size", g => doc.CommitAsync(doc.File!.WithSize(64), g)));
        Assert.Equal(64, Disk().Size);
        await rig.DoAsync(() => rig.Undo.UndoAsync());
        Assert.Equal((128, 2f), (Disk().Size, Disk()[40, 0]));
    }

    [Fact]
    public async Task TileBrushPersistsAcrossUndoRedoAndReopeningTheDocument()
    {
        const string path = "Assets/Garden.tilemap";
        await using var rig = new RealAppRig(new Dictionary<string, string> { [path] = TomlEmitter.Emit(new TileMap(32, 3, ["Ground", "Decoration"]).ToJson()) });
        await rig.StartAsync();
        TileMap Disk() => TileMap.Parse(TomlParser.Parse(rig.Text(path)));
        var undo = rig.Undo;
        var doc = Inspector.TileBrush.Documents(rig.Assets, _ => { }, () => { }).At(path);
        await rig.ReadAsync(doc);
        Assert.True(doc.Editable);
        await rig.DoAsync(() => undo.GroupAsync(_ => "Paint", g => doc.CommitAsync(doc.File!.Paint(1, new(15, 0, 2, 3), 5), g)));
        await rig.DoAsync(() => undo.GroupAsync(_ => "Fill", g => doc.CommitAsync(doc.File!.Fill(1, 0, 0, 7), g)));
        Assert.Equal(7, doc.Doc![1, 14, 2]);
        Assert.Equal(0, doc.Doc[1, 17, 2]);
        await rig.DoAsync(() => undo.UndoAsync());
        Assert.Equal(0, Disk()[1, 14, 2]);
        Assert.Equal(5, Disk()[1, 16, 1]);
        await rig.DoAsync(() => undo.RedoAsync());
        await rig.DoAsync(() => undo.GroupAsync(_ => "Erase", g => doc.CommitAsync(doc.File!.Paint(1, new(15, 0, 1, 1), 0), g)));
        var reopened = Inspector.TileBrush.Documents(rig.Assets, _ => { }, () => { }).At(path);
        await rig.ReadAsync(reopened);
        Assert.Equal(0, reopened.Doc![0, 14, 2]);
        Assert.Equal(7, reopened.Doc[1, 14, 2]);
        Assert.Equal(0, reopened.Doc[1, 15, 0]);
        Assert.Equal(5, reopened.Doc[1, 16, 1]);
    }

    [Fact]
    public async Task WorldCacheReadsInitialFollowsDeltasAndDetectsAppReplacement()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync(static world =>
        {
            world.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init());
            world.Spawn(CoreComponents.SceneId.Init("crate"));
        });
        var events = new List<string>();
        IReadOnlyList<string>? lastGone = null;
        IReadOnlySet<string>? lastComponents = null;
        var app = rig.Main;
        var cache = new WorldCache(
            (method, p) => app.CallAsync(method, p),
            onChange: (gone, comps) =>
            {
                events.Add("change");
                lastGone = gone;
                lastComponents = comps;
            },
            onReplaced: () => events.Add("replaced"));
        ulong[] Roots() => [.. rig.World(app.Id).Roots().Select(static e => e.Raw)];

        await cache.PullAsync();
        var first = cache.Instance;
        Assert.Equal(2, cache.Hierarchy.Length);
        Assert.Equal(Roots(), cache.Hierarchy.ToArray());
        Assert.Equal(1, cache.Structure);
        Assert.Null(lastComponents);
        Assert.Equal(["change"], events);

        // An Entity that is despawned and spawned again under its Scene Id is not gone; the other one is.
        await app.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "despawn", ["entity"] = "hero" },
                new JsonObject { ["op"] = "spawn", ["sceneId"] = "hero", ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject() } },
                new JsonObject { ["op"] = "despawn", ["entity"] = "crate" }),
        });
        var logged = cache.Log.Count;
        rig.Log.Write(LogLevel.Warn, "game", "watch out");
        await cache.PullAsync();
        Assert.Equal(["crate"], lastGone!);
        Assert.Contains("icicle.Transform", lastComponents!);
        Assert.Equal(2, cache.Structure);
        Assert.Equal(Roots(), cache.Hierarchy.ToArray());
        Assert.Equal("watch out", Assert.Single(cache.Log.Skip(logged)).Message);

        // App instance changes -> onReplaced fires strictly before onChange.
        events.Clear();
        app = rig.Game;
        await cache.PullAsync();
        Assert.Equal(["replaced", "change"], events);
        Assert.NotEqual(first, cache.Instance);
        Assert.Equal(3, cache.Structure);
    }

    [Fact]
    public async Task AppSessionRewritesEntityRefsCachesViewInfoAndResetsOnReplace()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync(static world =>
        {
            var root = world.Spawn(CoreComponents.SceneId.Init("prefab-root"), SceneComponents.SceneInstance.Init());
            world.Spawn(CoreComponents.ChildOf.Init(("parent", root)));
        });
        rig.Show();
        var session = rig.Main;
        var replaced = 0;
        session.OnReplaced(() => replaced++);
        var index = await session.IndexAsync();
        var (instance, part) = (index.Order[0], index.Order[1]);

        // An Entity without a Scene Id is named by its handle.
        await session.CallAsync("world.get_components", new JsonObject { ["entity"] = $"#{part}" });
        Assert.Equal(part, rig.Sent("world.get_components")[^1]["entity"]!.GetValue<ulong>());

        // view_info deduped inside STATS_MS window, cleared by set_view_override.
        int Asked(string method) => rig.Sent(method).Count;
        _ = await session.CallAsync("render.view_info");
        await rig.FrameAsync();
        _ = await session.CallAsync("render.view_info");
        Assert.Equal(1, Asked("render.view_info"));
        _ = await session.CallAsync("render.set_view_override", new JsonObject { ["override"] = null });
        _ = await session.CallAsync("render.view_info");
        Assert.Equal(2, Asked("render.view_info"));

        // OnceAsync caches until replace.
        _ = await session.OnceAsync("render.device_info");
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(1, Asked("render.device_info"));

        // EntityIndex promotes derived SceneInstance child to outermost SceneInstance.
        Assert.Equal(instance, index.Promoted(part));
        Assert.Equal([part], index.Derived(instance).ToArray());
        Assert.Equal(["prefab-root"], index.Selectable.ToArray());

        // Forget clears facts/undo and fires OnReplaced.
        session.Forget();
        Assert.Equal(1, replaced);
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(2, Asked("render.device_info"));
    }

    [Fact]
    public async Task GameCodeIsCurrentOnlyOnceMainBuildsTheLatestCode_AndWaitsForARebuildInFlightWithoutACap()
    {
        await using var rig = new RealAppRig();
        var codeChanges = 1;
        string? buildError = "CS1002: ; expected";
        var rebuilds = 0;
        var building = new TaskCompletionSource();
        var toasts = new List<EditorToast>();
        var dismissed = new List<string>();
        var receipts = new List<string>();

        rig.Faked["host.apps"] = _ => RealAppRig.HostedMain(codeChanges, buildError);
        rig.Faked["host.rebuild_app"] = _ =>
        {
            if (buildError is not null) throw new IcicleError(IcicleErrorCodes.MethodFailed, "build failed");
            rebuilds++;
            return new JsonObject();
        };
        rig.Hold = ("host.rebuild_app", building.Task);

        var code = new GameCode(new GameCodeOptions(
            Main: rig.Main,
            Ready: () => true,
            Refused: () => null,
            CancelGestures: () => Task.CompletedTask,
            Status: r => receipts.Add(r(MessageCatalog.EnUs)),
            Toast: t => toasts.Add(t),
            Dismiss: k => dismissed.Add(k)));

        // The rebuild of the changed code is waited for however long it takes.
        var current = code.CurrentAsync();
        await Task.WhenAny(current, Task.Delay(100));
        Assert.False(current.IsCompleted, "CurrentAsync stopped waiting for the rebuild in flight");
        building.SetResult();

        // It fails to build, so main is not current: the build error refuses, and is toasted once.
        var failed = await Assert.ThrowsAsync<CommandException>(() => current);
        Assert.Equal("CS1002: ; expected", failed.Toast.Detail);
        Assert.Equal(GameCode.FailedToastKey, failed.Toast.Key);
        Assert.Single(toasts);
        Assert.Equal("CS1002: ; expected", toasts[0].Detail);

        // The same code is not rebuilt again, and still refuses.
        failed = await Assert.ThrowsAsync<CommandException>(() => code.CurrentAsync());
        Assert.Equal("CS1002: ; expected", failed.Toast.Detail);
        Assert.Single(rig.Sent("host.rebuild_app"));

        // Fixed code rebuilds, dismisses the error toast and emits a receipt.
        codeChanges = 2;
        buildError = null;
        await code.CurrentAsync();
        Assert.Equal(1, rebuilds);
        Assert.Contains(GameCode.FailedToastKey, dismissed);
        Assert.Single(receipts);
    }

    [Fact]
    public async Task GameCodeIsNotCurrentWhenTheRebuildItWaitedForFailsWithoutABuildError()
    {
        await using var rig = new RealAppRig();
        rig.Faked["host.apps"] = static _ => RealAppRig.HostedMain(1);
        rig.Faked["host.rebuild_app"] = static _ => throw new IcicleError(IcicleErrorCodes.MethodFailed, "The App \"main\" changed during rebuild.");
        var code = new GameCode(new GameCodeOptions(
            Main: rig.Main,
            Ready: () => true,
            Refused: () => null,
            CancelGestures: () => Task.CompletedTask,
            Status: _ => { },
            Toast: _ => { },
            Dismiss: _ => { }));

        var failed = await Assert.ThrowsAsync<CommandException>(() => code.CurrentAsync());
        Assert.Equal("The App \"main\" changed during rebuild.", failed.Toast.Detail);
        Assert.Null(code.LastError);

        // Only the rebuild a call waited for refuses it: the next call starts no rebuild of the same code and returns.
        await code.CurrentAsync();
    }

    [Fact]
    public async Task ProjectRebuildStartsOnlyOnceTheRebuildInFlightEnded()
    {
        await using var rig = new RealAppRig();
        var building = new TaskCompletionSource();
        rig.Faked["host.apps"] = static _ => RealAppRig.HostedMain(1);
        rig.Hold = ("host.rebuild_app", building.Task);
        var code = new GameCode(new GameCodeOptions(
            Main: rig.Main,
            Ready: () => true,
            Refused: () => null,
            CancelGestures: () => Task.CompletedTask,
            Status: _ => { },
            Toast: _ => { },
            Dismiss: _ => { }));
        code.Register(rig.Registry);

        code.Frame(0.0);
        Assert.True(code.IsBuilding);
        var byHand = rig.Registry.RunAsync("project.rebuild");
        await Task.WhenAny(byHand, Task.Delay(100));
        Assert.Single(rig.Sent("host.rebuild_app"));

        building.SetResult();
        Assert.True((await byHand).Ok);
        Assert.Equal(2, rig.Sent("host.rebuild_app").Count);
    }

    private sealed class DeadlineTransport(Dictionary<string, bool> deadlines) : IInProcessRpcTransport
    {
        public Task<string?> SendAsync(string request, CancellationToken ct) => throw new NotSupportedException();

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            deadlines[method] = cancellationToken.CanBeCanceled;
            return Task.FromResult<JsonNode?>(null);
        }
    }

    [Fact]
    public async Task ARebuildOfAnAppAndContinuingItMayTakeAnyTimeWhileOtherCallsKeepTheirDeadline()
    {
        var deadlines = new Dictionary<string, bool>(StringComparer.Ordinal);
        var transport = new DeadlineTransport(deadlines);
        var main = new AppSession(new AppSessionOptions("main", _ => transport.SendAsync, new SelectionModel(), () => 0.0));

        await main.CallAsync("host.rebuild_app", new JsonObject { ["appId"] = "main" });
        await main.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" });
        await main.CallAsync("host.apps");

        Assert.False(deadlines["host.rebuild_app"]);
        Assert.False(deadlines["host.continue_app"]);
        Assert.True(deadlines["host.apps"]);
    }

    private const string Steel = "mat/steel.material";

    private static string SteelText(double metallic) =>
        $"id = \"m111111111\"\nshadingModel = \"icicle.pbr@2\"\n\n[params]\nmetallicFactor = {metallic.ToString("0.0###", CultureInfo.InvariantCulture)}\nroughnessFactor = 0.5\n";

    /// <summary>A Project with one material, the document of how metallic it is, and what the file says.</summary>
    private static async Task<(RealAppRig Rig, AssetDocuments<double> Documents, Func<double> Disk)> OpenSteelAsync(Action? reading = null)
    {
        var rig = new RealAppRig(new Dictionary<string, string> { [Steel] = SteelText(0.25) });
        await rig.StartAsync();
        static double Metallic(JsonObject? json) => json?["params"]?["metallicFactor"]?.GetValue<double>() ?? 0.0;
        var documents = new AssetDocuments<double>(new AssetDocumentsOptions<double>(
            Assets: rig.Assets,
            Kind: "icicle.material",
            Extension: ".material",
            Decode: (_, json) =>
            {
                reading?.Invoke();
                return Task.FromResult(Metallic(json));
            },
            NameOf: Paths.BaseName,
            Encode: static v => new JsonObject { ["shadingModel"] = "icicle.pbr@2", ["params"] = new JsonObject { ["metallicFactor"] = v, ["roughnessFactor"] = 0.5 } },
            Toast: rig.Services.Toast,
            Rebuild: () => { }));
        return (rig, documents, () => Metallic(TomlParser.Parse(rig.Text(Steel))));
    }

    [Fact]
    public async Task AssetDocumentsLoadCommitUndoAndDetectCanonicalConflicts()
    {
        var (rig, docs, disk) = await OpenSteelAsync();
        await using var _ = rig;
        Assert.False(docs.At("models/hero.gltf#mat0").Editable);

        var doc = docs.At(Steel);
        Assert.True(doc.Editable);
        await rig.ReadAsync(doc);
        Assert.Equal(0.25, doc.Doc);
        Assert.Equal(AssetDocumentState.Saved, doc.State);

        // Key-order permutation on disk must NOT trigger conflict.
        rig.Files.SetText(Steel, "id = \"m111111111\"\nshadingModel = \"icicle.pbr@2\"\n\n[params]\nroughnessFactor = 0.5\nmetallicFactor = 0.25\n");
        await rig.DoAsync(() => rig.Undo.GroupAsync(_ => "Edit Material", g => doc.CommitAsync(0.5, g, new CommitOptions(Rejects: true))));
        Assert.Equal(0.5, disk());
        Assert.Equal(0.5, doc.Doc);

        await rig.DoAsync(() => rig.Undo.UndoAsync());
        Assert.Equal(0.25, disk());

        // External write causes icicle.conflict on redo unless forced.
        rig.Files.SetText(Steel, SteelText(0.75));
        var ex = await Assert.ThrowsAsync<IcicleError>(() => rig.DoAsync(() => rig.Undo.RedoAsync(force: false)));
        Assert.Equal(IcicleErrorCodes.Conflict, ex.Code);

        await rig.DoAsync(() => rig.Undo.RedoAsync(force: true));
        Assert.Equal(0.5, disk());
    }

    [Fact]
    public async Task ADocumentThatIsShownAgainShowsWhatItsFileBecameWhileAnotherWasShown()
    {
        var (rig, docs, _) = await OpenSteelAsync();
        await using var _ = rig;
        var steel = docs.At(Steel);
        await rig.ReadAsync(steel);

        rig.Files.SetText(Steel, SteelText(0.75));
        rig.Files.NotifyChanged(Steel);
        await rig.SettleAsync();
        Assert.Equal(0.25, steel.Doc);

        await rig.UntilAsync(() =>
        {
            rig.Run(steel.Frame);
            return steel.Doc == 0.75;
        });
    }

    [Fact]
    public async Task ADocumentStaysWhileTheAppDoesNotAnswerAndIsReadAgainWhenItDoes()
    {
        var timeouts = 0;
        var (rig, docs, _) = await OpenSteelAsync(() =>
        {
            if (timeouts-- > 0) throw new TimeoutException("The App does not answer.");
        });
        await using var _ = rig;
        var steel = docs.At(Steel);
        await rig.ReadAsync(steel);

        timeouts = 1;
        rig.Files.SetText(Steel, SteelText(0.75));
        rig.Files.NotifyChanged(Steel);
        await rig.SettleAsync();
        await rig.UntilAsync(() =>
        {
            rig.Run(steel.Frame);
            Assert.True(steel.HasFile);
            return steel.Doc == 0.75;
        });
        Assert.Null(steel.Error);
    }

    [Fact]
    public async Task AssetDocumentCommitIsolatesThrowingAppliedAndUndoCallbacksAfterSave()
    {
        var (rig, docs, disk) = await OpenSteelAsync();
        await using var _ = rig;
        var doc = docs.At(Steel);
        await rig.ReadAsync(doc);

        var committed = false;
        await rig.DoAsync(() => rig.Undo.GroupAsync(_ => "Edit Material", async g =>
        {
            committed = await doc.CommitAsync(0.5, g, new CommitOptions(
                Applied: () => throw new InvalidOperationException("ui applied hook threw"),
                Undone: () => throw new InvalidOperationException("ui undone hook threw"),
                Redone: () => throw new InvalidOperationException("ui redone hook threw")));
        }));

        Assert.True(committed);
        Assert.Equal((0.5, 0.5), (disk(), doc.Doc));
        Assert.Equal(AssetDocumentState.Saved, doc.State);
        Assert.Empty(rig.Toasts);

        // Undo and Redo also complete on disk without failing when their post-commit UI callbacks throw.
        await rig.DoAsync(() => rig.Undo.UndoAsync());
        Assert.Equal((0.25, 0.25), (disk(), doc.Doc));
        await rig.DoAsync(() => rig.Undo.RedoAsync());
        Assert.Equal((0.5, 0.5), (disk(), doc.Doc));
        Assert.Empty(rig.Sent("asset.reload"));
        Assert.Equal(["applied", "undone", "redone"], rig.Failures.Select(f => f.Split(' ')[2]));
        rig.Failures.Clear();
    }

    private sealed class CountingVersionedTransport(Func<string, JsonObject, Task<JsonNode?>> handler) : IVersionedRpcTransport
    {
        public int DirectCalls { get; private set; }
        public int RawStringCalls { get; private set; }
        public long Version { get; set; } = 1;
        public long ChangeVersion => Version;

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            DirectCalls++;
            return handler(method, parameters as JsonObject ?? new JsonObject());
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default)
        {
            RawStringCalls++;
            throw new InvalidOperationException("String transport should have been bypassed.");
        }
    }

    [Fact]
    public async Task DirectInProcessRpcSkipsStringSerializationAndMatchesWirePayload()
    {
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance]));
        await using (app)
        {
            await app.StartAsync();
            app.World.Spawn([new ComponentInit(CoreComponents.SceneId, "hero")]);

            var server = app.Inspection;
            var directTransport = server.CreateDirectTransport();
            var directClient = new ProtocolClient(directTransport);
            var wireHandler = server.CreateHandler();
            var wireCalls = 0;
            ProtocolSend stringOnlyWire = (msg, ct) =>
            {
                wireCalls++;
                return wireHandler(msg, ct);
            };
            var wireClient = new ProtocolClient(stringOnlyWire);

            Assert.True(directClient.IsDirectInProcess);
            Assert.False(wireClient.IsDirectInProcess);
            Assert.False(new ProtocolClient(wireHandler).IsDirectInProcess);

            var directHierarchy = await directClient.CallNodeAsync("world.hierarchy");
            var wireHierarchy = await wireClient.CallAsync("world.hierarchy");
            Assert.Equal(1, wireCalls);
            Assert.Equal(JsonUtil.ToCompactJson(wireHierarchy!), JsonUtil.ToCompactJson(directHierarchy!));

            // An IInProcessRpcTransport SendRawAsync delegate passed to ProtocolClient bypasses string serialization.
            var counting = new CountingVersionedTransport((m, _) =>
                Task.FromResult<JsonNode?>(new JsonObject { ["method"] = m }));
            var autoDirect = new ProtocolClient(counting.SendRawAsync);
            var res = await autoDirect.CallAsync("app.info") as JsonObject;
            Assert.Equal("app.info", res?["method"]?.GetValue<string>());
            Assert.Equal(1, counting.DirectCalls);
            Assert.Equal(0, counting.RawStringCalls);
        }
    }

    [Fact]
    public async Task VersionStampGatesIdleWorldCachePullsAndRefreshesImmediatelyOnChange()
    {
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance]));
        await using (app)
        {
            await app.StartAsync();
            var server = app.Inspection;
            var direct = server.CreateDirectTransport();
            var calls = 0;

            var session = new AppSession(new AppSessionOptions(
                Id: "main",
                Connect: _ => new VersionMirrorTransport(direct, () => calls++).SendRawAsync,
                Selection: new SelectionModel(),
                Now: () => 0.0));

            await session.Cache.PullAsync();
            var afterInit = calls;
            Assert.True(afterInit > 0);
            Assert.Empty(session.Cache.Hierarchy);

            // Repeated idle pulls issue zero RPCs while ChangeVersion is steady.
            for (var i = 0; i < 10; i++)
                await session.Cache.PullAsync();
            Assert.Equal(afterInit, calls);

            // Spawn via direct world mutation advances ChangeVersion and refreshes immediately (using canonical entities schema).
            var spawned = app.World.Spawn([new ComponentInit(CoreComponents.SceneId, "cube")]);
            await session.Cache.PullAsync();
            Assert.True(calls > afterInit);
            Assert.Contains(spawned.Raw, session.Cache.Hierarchy);

            // Idle again: zero RPCs.
            var afterSpawn = calls;
            await session.Cache.PullAsync();
            Assert.Equal(afterSpawn, calls);
        }
    }

    private sealed class VersionMirrorTransport(IVersionedRpcTransport inner, Action onCall) : IVersionedRpcTransport
    {
        public long ChangeVersion => inner.ChangeVersion;

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            onCall();
            return inner.CallNodeAsync(method, parameters, cancellationToken);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("String transport should have been bypassed.");
    }

    /// <summary>
    /// Runs <paramref name="body"/> without a <see cref="SynchronizationContext"/>, so completing the task an answer waits
    /// for also runs what the lease does with that answer before <c>SetResult</c> returns.
    /// </summary>
    private static void Inline(Action body)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { body(); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    /// <summary>The first call of <paramref name="method"/> fails, which the caller learns when <paramref name="told"/> completes.</summary>
    private static void FailFirst(RealAppRig rig, string method, IcicleError failure, Task told)
    {
        var failed = false;
        rig.Hold = (method, told);
        rig.Faked[method] = _ =>
        {
            if (failed) return new JsonObject();
            failed = true;
            throw failure;
        };
    }

    private static readonly EditorCamera LeaseCamera =
        new(new Vec3D(0.0, 2.0, 10.0), 0.0, 0.0, 10.0, CameraProjection.Perspective, Math.PI / 3.0, 0.1, 500.0, 5.0);

    [Fact]
    public async Task WindowLeaseSendsEachStateOnceAndEverythingAgainToAReplacedApp()
    {
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        var lease = session.LeaseWindow("viewport", "viewport", add: true);

        // A Window the App does not have already draws nothing.
        lease.Enable(false);
        Assert.Empty(calls);

        void Drive()
        {
            lease.Enable(false);
            lease.Size(800, 600);
            lease.View(LeaseCamera);
            lease.Mode("lit");
            lease.Grid("xz");
            lease.Screen(2.0, 40.0, bottom: 64.0);
        }

        Drive();
        Drive();
        string[] all =
        [
            "render.add_window", "render.set_enabled", "render.set_window_size", "render.set_view_override",
            "render.set_view_mode", "render.set_grid", "render.set_screen_layout",
        ];
        Assert.Equal(all, calls.Select(static c => c.Method));
        Assert.All(calls, static c => Assert.Equal("viewport", c.Params!["window"]!.GetValue<string>()));
        Assert.False(calls[1].Params!["enabled"]!.GetValue<bool>());
        Assert.Equal(1, calls[0].Params!["width"]!.GetValue<int>());
        Assert.Equal(64.0, calls[6].Params!["inset"]!["bottom"]!.GetValue<double>());
        Assert.Null(calls[6].Params!["inset"]!["left"]);
        Assert.Same(lease, session.LeaseWindow("viewport", "viewport", add: true));

        calls.Clear();
        session.Forget();
        Drive();
        Assert.Equal(all, calls.Select(static c => c.Method));
    }

    [Fact]
    public async Task WindowLeaseDoesNotSendBackTheViewTheAppAlreadyShows()
    {
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        var lease = session.LeaseWindow("viewport", "main");

        lease.AdoptView(LeaseCamera);
        lease.View(LeaseCamera);
        lease.View(LeaseCamera with { Speed = 9.0 });
        Assert.Empty(calls);

        lease.View(LeaseCamera with { Yaw = 0.5 });
        var sent = Assert.Single(calls);
        Assert.Equal("render.set_view_override", sent.Method);
    }

    [Theory]
    [InlineData(IcicleErrorCodes.Busy, 2)]
    [InlineData(IcicleErrorCodes.Timeout, 2)]
    [InlineData(IcicleErrorCodes.Disconnected, 2)]
    [InlineData(IcicleErrorCodes.NotFound, 1)]
    [InlineData(IcicleErrorCodes.BadState, 1)]
    [InlineData(IcicleErrorCodes.MethodNotFound, 1)]
    [InlineData(IcicleErrorCodes.Forbidden, 1)]
    [InlineData(IcicleErrorCodes.InvalidParams, 1)]
    public async Task LeaseResendsAStateOnlyAfterATransientFailure(string code, int expectedCalls)
    {
        var failing = new TaskCompletionSource();
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        FailFirst(rig, "render.set_window_size", new IcicleError(code, "the first call fails"), failing.Task);
        var lease = session.LeaseWindow("viewport", "main");
        int SizeCalls()
        {
            lock (calls) return calls.Count(static c => c.Method == "render.set_window_size");
        }

        Inline(() =>
        {
            // A send in flight is not repeated.
            lease.Size(800, 600);
            lease.Size(800, 600);
            Assert.Equal(1, SizeCalls());
            failing.SetResult();
            lease.Size(800, 600);
            lease.Size(800, 600);
        });
        Assert.Equal(expectedCalls, SizeCalls());

        // A state the App has not refused is sent.
        lease.Size(1024, 768);
        Assert.Equal(expectedCalls + 1, SizeCalls());
    }

    [Theory]
    [InlineData(IcicleErrorCodes.Busy, 2)]
    [InlineData(IcicleErrorCodes.BadState, 1)]
    public async Task ClearingALayerIsSentAgainOnlyAfterATransientFailure(string code, int expectedClears)
    {
        var failing = new TaskCompletionSource();
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        var marker = session.LeaseLayer("drops", "editor.drop:main");
        int Clears()
        {
            lock (calls) return calls.Count(static c => c.Params!["shapes"] is JsonArray { Count: 0 });
        }

        Inline(() =>
        {
            marker.Draw(["main"], new MarkerKey(1.0), static k => new JsonArray(k.X));
            FailFirst(rig, "render.debug_draw", new IcicleError(code, "the first clear fails"), failing.Task);
            marker.Clear();
            marker.Clear();
            Assert.Equal(1, Clears());
            failing.SetResult();
            marker.Clear();
            marker.Clear();
        });
        Assert.Equal(expectedClears, Clears());
    }

    [Fact]
    public async Task AWindowAddedAgainAfterATransientFailureGetsAllItsStateAgain()
    {
        var failing = new TaskCompletionSource();
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        FailFirst(rig, "render.add_window", new IcicleError(IcicleErrorCodes.Busy, "The GPU device was lost; the render side is rebuilding on a new one."), failing.Task);
        var lease = session.LeaseWindow("viewport", "viewport-2", add: true);
        Inline(() =>
        {
            lease.Enable(true);
            lease.Mode("wireframe");
            failing.SetResult();
            lease.Enable(true);
            lease.Mode("wireframe");
        });

        lock (calls)
        {
            Assert.Equal(
                ["render.add_window", "render.set_enabled", "render.set_view_mode", "render.add_window", "render.set_enabled", "render.set_view_mode"],
                calls.Select(static c => c.Method));
        }
    }

    [Fact]
    public async Task ASecondOwnerOfTheSameRenderStateThrows()
    {
        await using var rig = new RealAppRig();
        var session = rig.Main;
        session.LeaseWindow("game", "main");
        session.LeaseLayer("viewport", "hover");
        session.LeaseApp("hierarchy");

        Assert.Contains("\"game\"", Assert.Throws<InvalidOperationException>(() => session.LeaseWindow("viewport", "main")).Message);
        Assert.Throws<InvalidOperationException>(() => session.LeaseLayer("drops", "hover"));
        Assert.Throws<InvalidOperationException>(() => session.LeaseApp("viewport"));
        Assert.Same(session.LeaseLayer("viewport", "hover"), session.LeaseLayer("viewport", "hover"));
        session.LeaseWindow("viewport", "viewport", add: true);
    }

    private readonly record struct MarkerKey(double X);

    [Fact]
    public async Task LayerAndAppLeasesSendOnlyWhatDiffersFromTheAppsDefaultAndResendToAReplacedApp()
    {
        await using var rig = new RealAppRig();
        var (session, calls) = (rig.Main, rig.Calls);
        var marker = session.LeaseLayer("drops", "editor.drop:main");
        var outline = session.LeaseLayer("viewport", "selection");
        var hidden = session.LeaseApp("hierarchy");
        ImmutableArray<string> windows = ["main"];
        ulong[] entities = [3UL, 4UL];

        // Nothing drawn, outlined or hidden is the App's own default.
        marker.Clear();
        outline.Highlight(windows, [], 1, UiColor.White);
        hidden.Hide([]);
        Assert.Empty(calls);

        void Drive(double x)
        {
            marker.Draw(windows, new MarkerKey(x), static k => new JsonArray(k.X));
            outline.Highlight(windows, entities, 1, UiColor.White);
            hidden.Hide(entities);
        }

        Drive(1.0);
        Drive(1.0);
        outline.Highlight(windows, [3UL, 4UL], 1, UiColor.White);
        Assert.Equal(["render.debug_draw", "render.set_highlight", "render.set_hidden"], calls.Select(static c => c.Method));
        Assert.Equal("editor.drop:main", calls[0].Params!["layer"]!.GetValue<string>());
        Assert.Equal(1.0, calls[0].Params!["shapes"]![0]!.GetValue<double>());
        Assert.Equal([3UL, 4UL], calls[1].Params!["entities"]!.AsArray().Select(static e => e!.GetValue<ulong>()));

        calls.Clear();
        marker.Clear();
        marker.Clear();
        outline.Highlight(windows, [], 1, UiColor.White);
        outline.Highlight(windows, [], 1, UiColor.White);
        hidden.Hide([]);
        Assert.Equal(["render.debug_draw", "render.set_highlight", "render.set_hidden"], calls.Select(static c => c.Method));
        Assert.Empty(calls[0].Params!["shapes"]!.AsArray());
        Assert.Empty(calls[1].Params!["entities"]!.AsArray());

        // A replaced App has nothing to clear, and gets everything else again.
        calls.Clear();
        Drive(2.0);
        session.Forget();
        calls.Clear();
        marker.Clear();
        outline.Highlight(windows, [], 1, UiColor.White);
        hidden.Hide([]);
        Assert.Empty(calls);
        Drive(2.0);
        Assert.Equal(["render.debug_draw", "render.set_highlight", "render.set_hidden"], calls.Select(static c => c.Method));
    }

    private static void Family(World world)
    {
        var root = world.Spawn(CoreComponents.SceneId.Init("root"));
        world.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", root)));
    }

    private static void AssertFamily(EntityIndex index)
    {
        var (root, child) = (index.EntityOf("root")!.Value, index.EntityOf("child")!.Value);
        Assert.Equal<ulong>([root, child], index.Order);
        Assert.Equal<ulong>([child], index.ChildrenOf(root));
    }

    [Fact]
    public async Task EntityIndexReusesWorldCacheHierarchyWithoutDuplicateRpc()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync(Family);
        await rig.Main.Cache.PullAsync();
        var asked = rig.Sent("world.hierarchy").Count;

        AssertFamily(await rig.Main.IndexAsync());
        Assert.Equal(asked, rig.Sent("world.hierarchy").Count);
    }

    [Fact]
    public async Task EntityIndexReusesInFlightWorldCachePullAndKeepsStandaloneFallback()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync(Family);
        AppCall call = rig.Main.CallAsync;
        var asked = rig.Sent("world.hierarchy").Count;
        int Asked() => rig.Sent("world.hierarchy").Count - asked;

        // Overlap PullAsync and IndexAsync before HasHierarchy becomes true.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hold = ("world.hierarchy", answered.Task);
        var cache = new WorldCache(call);
        var pull = cache.PullAsync();
        var index = new EntityIndexReader(call, cache).IndexAsync();
        answered.SetResult();
        await pull;
        AssertFamily(await index);
        Assert.Equal(1, Asked());

        // Standalone EntityIndexReader without any WorldCache pull still falls back to world.hierarchy.
        AssertFamily(await new EntityIndexReader(call, new WorldCache(call)).IndexAsync());
        Assert.Equal(2, Asked());
    }

    [Fact]
    public async Task HierarchyAndSelectionRoundTripHighGenerationEntitiesWithoutAliasingZero()
    {
        // A handle past 2^53 is a string in JSON; it takes this many Entities in one slot to get there.
        const uint generations = 1u << 21;
        await using var rig = new RealAppRig();
        await rig.StartAsync(static world =>
        {
            world.Spawn();
            var last = world.Spawn();
            for (var i = 0u; i < generations; i++)
            {
                world.Despawn(last);
                last = world.Spawn();
            }
            world.Spawn(CoreComponents.ChildOf.Init(("parent", last)));
        });
        var index = await rig.Main.IndexAsync();
        var (parent, child) = (index.Order[1], index.Order[2]);
        Assert.Equal(0UL, index.Order[0]);
        Assert.True(parent >= 1UL << 53, $"{parent} fits in a JSON number.");
        Assert.Equal(parent, index.ParentOf(child));

        var given = new JsonObject { ["entity"] = index.IdOf(parent), ["parent"] = parent };
        Assert.True(JsonNode.DeepEquals(
            new JsonObject { ["entity"] = $"{parent}", ["parent"] = $"{parent}" }, SelectionIds.WithEntityRefs(given)));
    }

    [Fact]
    public async Task EntityIndexBuildsFromTheLiveWorldHierarchyWithoutPerEntityReads()
    {
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance]));
        await using (app)
        {
            await app.StartAsync();
            var root = app.World.Spawn([new ComponentInit(CoreComponents.SceneId, "root")]);
            var child = app.World.Spawn([new ComponentInit(CoreComponents.SceneId, "child"), CoreComponents.ChildOf.Init(("parent", root))]);
            var gone = app.World.Spawn([new ComponentInit(CoreComponents.SceneId, "gone")]);
            var client = new ProtocolClient(app.Inspection.CreateDirectTransport());
            var calls = new List<string>();
            AppCall call = (m, p) =>
            {
                calls.Add(m);
                return client.CallNodeAsync(m, p);
            };
            var cache = new WorldCache(call);
            var reader = new EntityIndexReader(call, cache);

            await cache.PullAsync();
            calls.Clear();
            var index = await reader.IndexAsync();
            Assert.Empty(calls);
            Assert.Equal<ulong>([root.Raw, child.Raw, gone.Raw], index.Order);
            Assert.Equal<ulong>([child.Raw], index.ChildrenOf(root.Raw));
            Assert.Equal<string>(["icicle.ChildOf", "icicle.SceneId"], index.ComponentsOf(child.Raw));
            Assert.Equal(child.Raw, index.EntityOf("child"));

            for (var i = 0; i < 5000; i++)
                app.World.Spawn([CoreComponents.ChildOf.Init(("parent", child))]);
            app.World.Remove(child, CoreComponents.ChildOf);
            app.World.Despawn(gone);
            await cache.PullAsync();
            calls.Clear();
            index = await reader.IndexAsync();
            Assert.Empty(calls);
            Assert.Null(index.EntityOf("gone"));
            Assert.Null(index.ParentOf(child.Raw));
            Assert.Equal(5000, index.ChildrenOf(child.Raw).Length);
        }
    }

    [Fact]
    public async Task EntityIndexRetriesAfterAFailedReadWithoutAStructuralChange()
    {
        await using var rig = new RealAppRig();
        await rig.StartAsync(Family);
        AppCall call = rig.Main.CallAsync;
        var reader = new EntityIndexReader(call, new WorldCache(call));

        rig.Refused = "world.hierarchy";
        await Assert.ThrowsAsync<IcicleError>(reader.IndexAsync);
        rig.Refused = null;
        var index = await reader.IndexAsync();
        AssertFamily(index);
        Assert.Same(index, reader.Last);
    }
}
