using System.Collections.Immutable;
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
    private static ProtocolSend FakeTransport(Func<string, JsonObject, Task<JsonNode?>> handler) =>
        async (raw, _) =>
        {
            var req = (JsonObject)JsonNode.Parse(raw)!;
            var id = req["id"]?.DeepClone();
            var method = req["method"]!.GetValue<string>();
            var p = req["params"] as JsonObject ?? new JsonObject();
            try
            {
                CorePanelTestHarness.EngineSchemas.Check(method, p);
                var result = await handler(method, p);
                var resp = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result?.DeepClone(),
                };
                return JsonUtil.ToCompactJson(resp);
            }
            catch (IcicleError ex)
            {
                var resp = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject
                    {
                        ["code"] = ex.JsonRpcCode,
                        ["message"] = ex.Message,
                        ["data"] = new JsonObject { ["kind"] = ex.Code },
                    },
                };
                return JsonUtil.ToCompactJson(resp);
            }
        };

    [Fact]
    public async Task LogicGraphWiringAndThresholdChangesAreCheckedAndUndoable()
    {
        var disk = LogicGraph.ScoringGate(2).ToJson();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main",
            Connect: _ => FakeTransport((method, p) =>
            {
                if (method == "asset.write") disk = TomlCodec.Parse(TomlCodec.Emit(p["json"]!.AsObject()));
                return Task.FromResult<JsonNode?>(method == "asset.read" ? new JsonObject { ["json"] = disk.DeepClone() } : null);
            }), Selection: sel, Now: () => 0));
        var docs = Inspector.LogicEditor.Documents(main, _ => { }, () => { });
        var doc = docs.At("Assets/Gate.logic");
        await doc.RefreshAsync();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        var graph = Assert.IsType<LogicGraph>(doc.Doc);
        Assert.Throws<FormatException>(() => Inspector.LogicEditor.Connect(graph, "next", 0, "score"));
        Assert.Throws<FormatException>(() => Inspector.LogicEditor.Connect(graph, "next", 1, "next"));
        var easier = Inspector.LogicEditor.Constant(graph, "threshold", 1);
        await undo.GroupAsync(_ => "Change", g => doc.CommitAsync(easier, g));
        Assert.True(LogicGraph.Parse(disk).Evaluate(new(), true).Open);
        _ = await undo.UndoAsync();
        Assert.False(LogicGraph.Parse(disk).Evaluate(new(), true).Open);
        _ = await undo.RedoAsync();
        Assert.True(LogicGraph.Parse(disk).Evaluate(new(), true).Open);
        var alternate = Inspector.LogicEditor.Connect(doc.Doc!, "open", 0, "score");
        await undo.GroupAsync(_ => "Connect", g => doc.CommitAsync(alternate, g));
        Assert.False(LogicGraph.Parse(disk).Evaluate(new(), true).Open);
        var added = Inspector.LogicEditor.Add(alternate, LogicOp.And);
        Assert.Equal(alternate.Nodes.Count + 1, added.Nodes.Count);
        var unlinked = added.Nodes[^1];
        Assert.Equal(LogicOp.And, unlinked.Op);
        Assert.True(Inspector.LogicEditor.CanRemove(added, unlinked.Id));
        Assert.False(Inspector.LogicEditor.CanRemove(added, "score"));
        Assert.Equal(alternate.Nodes, Inspector.LogicEditor.Remove(added, unlinked.Id).Nodes);
    }


    [Fact]
    public async Task TerrainEditsUndoAcrossBordersAndRoundTripThroughAuthoredToml()
    {
        var disk = new TerrainField(15).ToJson();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main",
            Connect: _ => FakeTransport((method, p) =>
            {
                if (method == "asset.write") disk = TomlCodec.Parse(TomlCodec.Emit(p["json"]!.AsObject()));
                return Task.FromResult<JsonNode?>(method == "asset.read" ? new JsonObject { ["json"] = disk.DeepClone() } : null);
            }), Selection: sel, Now: () => 0));
        var docs = Inspector.TerrainBrush.Documents(main, _ => { }, () => { });
        var doc = docs.At("Assets/Valley.terrain");
        await doc.RefreshAsync();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        await undo.GroupAsync(_ => "Raise", g => Inspector.TerrainBrush.ApplyAsync(doc, g, 8, 0, 3, 2));
        var raised = TerrainField.Parse(disk);
        Assert.Equal(2, raised[8, 0]);
        Assert.True(raised[7, 0] > 0);
        Assert.Equal(raised[7, 0], raised[9, 0]);
        _ = await undo.UndoAsync();
        Assert.Equal(0, TerrainField.Parse(disk)[7, 0]);
        _ = await undo.RedoAsync();
        Assert.Equal(2, TerrainField.Parse(disk)[8, 0]);
        await undo.GroupAsync(_ => "Lower", g => Inspector.TerrainBrush.ApplyAsync(doc, g, 8, 0, 3, -2));
        Assert.Empty(disk["samples"]!.AsArray());
    }


    [Fact]
    public async Task TileBrushPersistsAcrossUndoRedoAndReopeningTheDocument()
    {
        var disk = new TileMap(32, 3, ["Ground", "Decoration"]).ToJson();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, p) =>
            {
                if (method == "asset.write") disk = (JsonObject)p["json"]!.DeepClone();
                return Task.FromResult<JsonNode?>(method == "asset.read" ? new JsonObject { ["json"] = disk.DeepClone() } : null);
            }),
            Selection: sel,
            Now: () => 0.0));
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        const string path = "Assets/Garden.tilemap";
        var doc = Inspector.TileBrush.Documents(main, _ => { }, () => { }).At(path);
        await doc.RefreshAsync();
        Assert.True(doc.Editable);
        await undo.GroupAsync(_ => "Paint", g => Inspector.TileBrush.ApplyAsync(doc, g, 1, new(15, 0, 2, 3), 5));
        await undo.GroupAsync(_ => "Fill", g => Inspector.TileBrush.ApplyAsync(doc, g, 1, new(0, 0, 1, 1), 7, fill: true));
        Assert.Equal(7, doc.Doc![1, 14, 2]);
        Assert.Equal(0, doc.Doc[1, 17, 2]);
        _ = await undo.UndoAsync();
        Assert.Equal(0, TileMap.Parse(disk)[1, 14, 2]);
        Assert.Equal(5, TileMap.Parse(disk)[1, 16, 1]);
        _ = await undo.RedoAsync();
        await undo.GroupAsync(_ => "Erase", g => Inspector.TileBrush.ApplyAsync(doc, g, 1, new(15, 0, 1, 1), 0));
        var reopened = Inspector.TileBrush.Documents(main, _ => { }, () => { }).At(path);
        await reopened.RefreshAsync();
        Assert.Equal(0, reopened.Doc![0, 14, 2]);
        Assert.Equal(7, reopened.Doc[1, 14, 2]);
        Assert.Equal(0, reopened.Doc[1, 15, 0]);
        Assert.Equal(5, reopened.Doc[1, 16, 1]);
    }


    [Fact]
    public async Task WorldCacheReadsInitialFollowsDeltasAndDetectsAppReplacement()
    {
        var instance = "inst-1";
        var cursor = "1.1";
        ulong[] order = [1UL, 2UL];
        var nextStructural = new JsonArray();
        var nextChanged = new JsonArray();
        var logs = new JsonArray();
        var logCursor = 0L;

        var events = new List<string>();
        IReadOnlyList<string>? lastGone = null;
        IReadOnlySet<string>? lastComponents = null;

        var cache = new WorldCache(
            (method, p) => method switch
            {
                "app.info" => Task.FromResult<JsonNode?>(new JsonObject { ["instance"] = instance }),
                "world.changes" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["cursor"] = cursor,
                    ["structural"] = nextStructural.DeepClone(),
                    ["changed"] = nextChanged.DeepClone(),
                }),
                "world.hierarchy" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["entities"] = HierarchyEntities(order),
                }),
                "log.read" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["cursor"] = logCursor,
                    ["records"] = logs.DeepClone(),
                }),
                _ => throw new InvalidOperationException(method),
            },
            onChange: (gone, comps) =>
            {
                events.Add("change");
                lastGone = gone;
                lastComponents = comps;
            },
            onReplaced: () => events.Add("replaced"));

        await cache.PullAsync();
        Assert.Equal("inst-1", cache.Instance);
        Assert.Equal([1UL, 2UL], cache.Hierarchy.ToArray());
        Assert.Equal(1, cache.Structure);
        Assert.Null(lastComponents);
        Assert.Equal(["change"], events);

        // Incremental despawn + respawn of same entity cancels out; entity 2 stays gone.
        cursor = "2.2";
        order = [1UL];
        nextStructural = new JsonArray(
            (JsonNode)new JsonObject { ["kind"] = "despawn", ["entity"] = 1UL, ["sceneId"] = "hero", ["components"] = new JsonArray() },
            (JsonNode)new JsonObject { ["kind"] = "spawn", ["entity"] = 1UL, ["sceneId"] = "hero", ["components"] = new JsonArray("icicle.Transform") },
            (JsonNode)new JsonObject { ["kind"] = "despawn", ["entity"] = 2UL, ["sceneId"] = "crate", ["components"] = new JsonArray() });
        logs = new JsonArray((JsonNode)new JsonObject { ["frame"] = 1, ["level"] = "warn", ["source"] = "game", ["msg"] = "watch out" });
        logCursor = 1;

        await cache.PullAsync();
        Assert.Equal(["crate"], lastGone!);
        Assert.Contains("icicle.Transform", lastComponents!);
        Assert.Equal(2, cache.Structure);
        Assert.Single(cache.Log);
        Assert.Equal("watch out", cache.Log[0].Message);

        // App instance changes -> onReplaced fires strictly before onChange.
        events.Clear();
        instance = "inst-2";
        nextStructural = new JsonArray();
        logs = new JsonArray();
        logCursor = 0;
        order = [10UL];
        await cache.PullAsync();
        Assert.Equal(["replaced", "change"], events);
        Assert.Equal("inst-2", cache.Instance);
        Assert.Equal(3, cache.Structure);
    }

    [Fact]
    public async Task AppSessionRewritesEntityRefsCachesViewInfoAndResetsOnReplace()
    {
        var now = 0.0;
        var instance = "a1";
        var viewCalls = 0;
        var deviceCalls = 0;
        JsonNode? seenEntityRef = null;
        var replacedCount = 0;

        var session = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, p) =>
            {
                switch (method)
                {
                    case "app.info":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["instance"] = instance });
                    case "world.changes":
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["cursor"] = "0.0",
                            ["structural"] = new JsonArray(),
                            ["changed"] = new JsonArray(),
                        });
                    case "world.hierarchy":
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["entities"] = new JsonArray(
                                new JsonObject { ["entity"] = 1UL, ["parent"] = null, ["sceneId"] = "prefab-root", ["sceneInstance"] = true, ["components"] = new JsonArray("icicle.SceneInstance", "icicle.Transform") },
                                new JsonObject { ["entity"] = 2UL, ["parent"] = 1UL, ["sceneId"] = "inner-child", ["sceneInstance"] = false, ["components"] = new JsonArray("icicle.ChildOf", "icicle.MeshRenderer") }),
                        });
                    case "log.read":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() });
                    case "world.get_components":
                        seenEntityRef = p["entity"]?.DeepClone();
                        return Task.FromResult<JsonNode?>(new JsonObject { ["components"] = new JsonObject() });
                    case "render.view_info":
                        viewCalls++;
                        return Task.FromResult<JsonNode?>(new JsonObject { ["views"] = new JsonArray(), ["windows"] = new JsonArray() });
                    case "render.set_upscaling":
                        return Task.FromResult<JsonNode?>(null);
                    case "render.device_info":
                        deviceCalls++;
                        return Task.FromResult<JsonNode?>(new JsonObject { ["tier"] = "high" });
                    default:
                        return Task.FromResult<JsonNode?>(null);
                }
            }),
            Selection: new SelectionModel(),
            Now: () => now));
        session.OnReplaced(() => replacedCount++);

        await session.CallAsync("world.get_components", new JsonObject { ["entity"] = "#42" });
        Assert.Equal(42UL, seenEntityRef!.GetValue<ulong>());

        // view_info deduped inside STATS_MS window, cleared by set_upscaling.
        _ = await session.CallAsync("render.view_info");
        now = 100.0;
        _ = await session.CallAsync("render.view_info");
        Assert.Equal(1, viewCalls);
        _ = await session.CallAsync("render.set_upscaling", new JsonObject { ["enabled"] = false });
        _ = await session.CallAsync("render.view_info");
        Assert.Equal(2, viewCalls);

        // OnceAsync caches until replace.
        _ = await session.OnceAsync("render.device_info");
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(1, deviceCalls);

        // EntityIndex promotes derived SceneInstance child to outermost SceneInstance.
        var idx = await session.IndexAsync();
        Assert.Equal(1UL, idx.Promoted(2UL));
        Assert.Equal([2UL], idx.Derived(1UL).ToArray());
        Assert.Equal(["prefab-root"], idx.Selectable.ToArray());

        // Forget clears facts/undo and fires OnReplaced.
        session.Forget();
        Assert.Equal(1, replacedCount);
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(2, deviceCalls);
    }

    [Fact]
    public async Task GameCodeIsCurrentOnlyOnceMainBuildsTheLatestCode_AndWaitsForARebuildInFlightWithoutACap()
    {
        var codeChanges = 1;
        string? buildError = "CS1002: ; expected";
        var attempts = 0;
        var rebuilds = 0;
        var building = new TaskCompletionSource();
        var toasts = new List<EditorToast>();
        var dismissed = new List<string>();
        var receipts = new List<string>();

        async Task<JsonNode?> RebuildAsync()
        {
            attempts++;
            await building.Task;
            return buildError is null
                ? JsonValue.Create(++rebuilds)
                : throw new IcicleError(IcicleErrorCodes.MethodFailed, "build failed");
        }

        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, _) => method switch
            {
                "host.apps" => Task.FromResult<JsonNode?>(new JsonArray(
                    (JsonNode)new JsonObject
                    {
                        ["appId"] = "main",
                        ["instance"] = "i1",
                        ["codeChanges"] = codeChanges,
                        ["lastError"] = buildError,
                    })),
                "host.rebuild_app" => RebuildAsync(),
                _ => Task.FromResult<JsonNode?>(null),
            }),
            Selection: new SelectionModel(),
            Now: () => 0.0));

        var code = new GameCode(new GameCodeOptions(
            Main: main,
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
        Assert.Equal(1, attempts);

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
        var codeChanges = 1;
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, _) => method switch
            {
                "host.apps" => Task.FromResult<JsonNode?>(new JsonArray(
                    (JsonNode)new JsonObject { ["appId"] = "main", ["instance"] = "i1", ["codeChanges"] = codeChanges })),
                "host.rebuild_app" => throw new IcicleError(IcicleErrorCodes.MethodFailed, "The App \"main\" changed during rebuild."),
                _ => Task.FromResult<JsonNode?>(null),
            }),
            Selection: new SelectionModel(),
            Now: () => 0.0));
        var code = new GameCode(new GameCodeOptions(
            Main: main,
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
        var attempts = 0;
        var building = new TaskCompletionSource<JsonNode?>();
        var selection = new SelectionModel();
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, _) => method switch
            {
                "host.apps" => Task.FromResult<JsonNode?>(new JsonArray(
                    (JsonNode)new JsonObject { ["appId"] = "main", ["instance"] = "i1", ["codeChanges"] = 1 })),
                "host.rebuild_app" => ++attempts == 1 ? building.Task : Task.FromResult<JsonNode?>(null),
                _ => Task.FromResult<JsonNode?>(null),
            }),
            Selection: selection,
            Now: () => 0.0));
        var code = new GameCode(new GameCodeOptions(
            Main: main,
            Ready: () => true,
            Refused: () => null,
            CancelGestures: () => Task.CompletedTask,
            Status: _ => { },
            Toast: _ => { },
            Dismiss: _ => { }));
        var services = new CorePanelTestHarness.StubServices(selection, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        code.Register(registry);

        code.Frame(0.0);
        Assert.True(code.IsBuilding);
        var byHand = registry.RunAsync("project.rebuild");
        await Task.WhenAny(byHand, Task.Delay(100));
        Assert.Equal(1, attempts);

        building.SetResult(null);
        Assert.True((await byHand).Ok);
        Assert.Equal(2, attempts);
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
    public async Task ARebuildOfAnAppMayTakeAnyTimeWhileOtherCallsKeepTheirDeadline()
    {
        var deadlines = new Dictionary<string, bool>(StringComparer.Ordinal);
        var transport = new DeadlineTransport(deadlines);
        var main = new AppSession(new AppSessionOptions("main", _ => transport.SendAsync, new SelectionModel(), () => 0.0));

        await main.CallAsync("host.rebuild_app", new JsonObject { ["appId"] = "main" });
        await main.CallAsync("host.apps");

        Assert.False(deadlines["host.rebuild_app"]);
        Assert.True(deadlines["host.apps"]);
    }

    [Fact]
    public async Task AssetDocumentsLoadPreviewCommitUndoAndDetectCanonicalConflicts()
    {
        var disk = new JsonObject { ["b"] = 2, ["a"] = 1 };
        var generation = 1;
        var previewCalls = 0;
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, p) => method switch
            {
                "asset.load" => Task.FromResult<JsonNode?>(null),
                "asset.info" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["ref"] = "icicle.material:mat/steel.material",
                    ["pending"] = false,
                    ["generation"] = generation,
                }),
                "asset.read" => Task.FromResult<JsonNode?>(new JsonObject { ["json"] = disk.DeepClone() }),
                "asset.preview" => Task.FromResult<JsonNode?>(JsonValue.Create(++previewCalls)),
                "asset.write" => Task.FromResult<JsonNode?>(WriteDisk(p)),
                "asset.reload" => Task.FromResult<JsonNode?>(null),
                _ => Task.FromResult<JsonNode?>(null),
            }),
            Selection: sel,
            Now: () => 0.0));

        JsonNode WriteDisk(JsonObject p)
        {
            disk = (JsonObject)p["json"]!.DeepClone();
            generation++;
            return new JsonObject
            {
                ["reloaded"] = new JsonArray((JsonNode)new JsonObject
                {
                    ["ref"] = "icicle.material:mat/steel.material",
                    ["generation"] = generation,
                }),
            };
        }

        var docs = new AssetDocuments<int>(new AssetDocumentsOptions<int>(
            Main: main,
            Kind: "icicle.material",
            Extension: ".material",
            Decode: (_, json) => Task.FromResult(json?["a"]?.GetValue<int>() ?? 0),
            NameOf: Paths.BaseName,
            Encode: v => new JsonObject { ["a"] = v, ["b"] = 2 },
            Toast: _ => { },
            Rebuild: () => { }));

        var subDoc = docs.At("models/hero.gltf#mat0");
        Assert.False(subDoc.Editable);

        var doc = docs.At("mat/steel.material");
        Assert.True(doc.Editable);
        await doc.RefreshAsync();
        Assert.Equal(1, doc.Doc);
        Assert.Equal(AssetDocumentState.Saved, doc.State);

        // Key-order permutation on disk must NOT trigger conflict.
        disk = new JsonObject { ["a"] = 1, ["b"] = 2 };
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        await undo.GroupAsync(_ => "Edit Material", g => doc.CommitAsync(5, g, new CommitOptions(Rejects: true)));
        Assert.Equal(5, disk["a"]!.GetValue<int>());
        Assert.Equal(5, doc.Doc);

        // Undo reverts to 1.
        _ = await undo.UndoAsync();
        Assert.Equal(1, disk["a"]!.GetValue<int>());

        // External write causes icicle.conflict on redo unless forced.
        disk = new JsonObject { ["a"] = 99, ["b"] = 2 };
        var ex = await Assert.ThrowsAsync<IcicleError>(() => undo.RedoAsync(force: false));
        Assert.Equal(IcicleErrorCodes.Conflict, ex.Code);

        _ = await undo.RedoAsync(force: true);
        Assert.Equal(5, disk["a"]!.GetValue<int>());
    }

    [Fact]
    public async Task AssetDocumentCommitIsolatesThrowingAppliedAndUndoCallbacksAfterSave()
    {
        var disk = new JsonObject { ["a"] = 1, ["b"] = 2 };
        var generation = 1;
        var reloadCalls = 0;
        var toasts = new List<EditorToast>();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, p) => method switch
            {
                "asset.load" => Task.FromResult<JsonNode?>(null),
                "asset.info" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["ref"] = "icicle.material:mat/steel.material",
                    ["pending"] = false,
                    ["generation"] = generation,
                }),
                "asset.read" => Task.FromResult<JsonNode?>(new JsonObject { ["json"] = disk.DeepClone() }),
                "asset.write" => Task.FromResult<JsonNode?>(WriteDisk(p)),
                "asset.reload" => Task.FromResult<JsonNode?>(CountReload()),
                _ => Task.FromResult<JsonNode?>(null),
            }),
            Selection: sel,
            Now: () => 0.0));

        JsonNode? CountReload()
        {
            reloadCalls++;
            return null;
        }

        JsonNode WriteDisk(JsonObject p)
        {
            disk = (JsonObject)p["json"]!.DeepClone();
            generation++;
            return new JsonObject
            {
                ["reloaded"] = new JsonArray((JsonNode)new JsonObject
                {
                    ["ref"] = "icicle.material:mat/steel.material",
                    ["generation"] = generation,
                }),
            };
        }

        var docs = new AssetDocuments<int>(new AssetDocumentsOptions<int>(
            Main: main,
            Kind: "icicle.material",
            Extension: ".material",
            Decode: (_, json) => Task.FromResult(json?["a"]?.GetValue<int>() ?? 0),
            NameOf: Paths.BaseName,
            Encode: v => new JsonObject { ["a"] = v, ["b"] = 2 },
            Toast: t => toasts.Add(t),
            Rebuild: () => { }));

        var doc = docs.At("mat/steel.material");
        await doc.RefreshAsync();
        Assert.Equal(1, doc.Doc);

        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        var committed = false;
        await undo.GroupAsync(_ => "Edit Material", async g =>
        {
            committed = await doc.CommitAsync(7, g, new CommitOptions(
                Applied: () => throw new InvalidOperationException("ui applied hook threw"),
                Undone: () => throw new InvalidOperationException("ui undone hook threw"),
                Redone: () => throw new InvalidOperationException("ui redone hook threw")));
        });

        Assert.True(committed);
        Assert.Equal(7, disk["a"]!.GetValue<int>());
        Assert.Equal(7, doc.Doc);
        Assert.Equal(AssetDocumentState.Saved, doc.State);
        Assert.Empty(toasts);
        Assert.Equal(0, reloadCalls);

        // Undo and Redo also complete on disk without failing when their post-commit UI callbacks throw.
        _ = await undo.UndoAsync();
        Assert.Equal(1, disk["a"]!.GetValue<int>());
        Assert.Equal(1, doc.Doc);
        Assert.Equal(0, reloadCalls);

        _ = await undo.RedoAsync();
        Assert.Equal(7, disk["a"]!.GetValue<int>());
        Assert.Equal(7, doc.Doc);
        Assert.Equal(0, reloadCalls);
    }

    private static JsonArray HierarchyEntities(ulong[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)new JsonObject { ["entity"] = v, ["parent"] = null, ["components"] = new JsonArray() });
        return arr;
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

            var server = app.Inspection ?? new InspectionServer(app);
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
            var server = app.Inspection ?? new InspectionServer(app);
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

    private static (AppSession Session, List<(string Method, JsonObject Params)> Calls) LeaseApp(
        string id,
        Func<string, JsonObject, int, Task<JsonNode?>>? answer = null)
    {
        var calls = new List<(string Method, JsonObject Params)>();
        var session = new AppSession(new AppSessionOptions(
            Id: id,
            Connect: _ => FakeTransport((method, p) =>
            {
                int nth;
                lock (calls)
                {
                    calls.Add((method, (JsonObject)p.DeepClone()));
                    nth = calls.Count(c => c.Method == method);
                }
                return answer?.Invoke(method, p, nth) ?? Task.FromResult<JsonNode?>(null);
            }),
            Selection: new SelectionModel(),
            Now: () => 0.0));
        return (session, calls);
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

    private static readonly EditorCamera LeaseCamera =
        new(new Vec3D(0.0, 2.0, 10.0), 0.0, 0.0, 10.0, CameraProjection.Perspective, Math.PI / 3.0, 0.1, 500.0, 5.0);

    [Fact]
    public void WindowLeaseSendsEachStateOnceAndEverythingAgainToAReplacedApp()
    {
        var (session, calls) = LeaseApp("play");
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
        Assert.All(calls, static c => Assert.Equal("viewport", c.Params["window"]!.GetValue<string>()));
        Assert.False(calls[1].Params["enabled"]!.GetValue<bool>());
        Assert.Equal(1, calls[0].Params["width"]!.GetValue<int>());
        Assert.Equal(64.0, calls[6].Params["inset"]!["bottom"]!.GetValue<double>());
        Assert.Null(calls[6].Params["inset"]!["left"]);
        Assert.Same(lease, session.LeaseWindow("viewport", "viewport", add: true));

        calls.Clear();
        session.Forget();
        Drive();
        Assert.Equal(all, calls.Select(static c => c.Method));
    }

    [Fact]
    public void WindowLeaseDoesNotSendBackTheViewTheAppAlreadyShows()
    {
        var (session, calls) = LeaseApp("main");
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
    public void LeaseResendsAStateOnlyAfterATransientFailure(string code, int expectedCalls)
    {
        var failing = new TaskCompletionSource();
        var (session, calls) = LeaseApp("main", async (method, _, nth) =>
        {
            if (nth > 1) return null;
            await failing.Task;
            throw new IcicleError(code, "the first call fails");
        });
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
    public void ClearingALayerIsSentAgainOnlyAfterATransientFailure(string code, int expectedClears)
    {
        var failing = new TaskCompletionSource();
        var cleared = 0;
        var (session, calls) = LeaseApp("main", async (_, p, _) =>
        {
            if (p["shapes"] is not JsonArray { Count: 0 } || Interlocked.Increment(ref cleared) > 1) return null;
            await failing.Task;
            throw new IcicleError(code, "the first clear fails");
        });
        var marker = session.LeaseLayer("drops", "editor.drop:main");
        int Clears()
        {
            lock (calls) return calls.Count(static c => c.Params["shapes"] is JsonArray { Count: 0 });
        }

        Inline(() =>
        {
            marker.Draw(["main"], new MarkerKey(1.0), static k => new JsonArray(k.X));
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
    public void AWindowAddedAgainAfterATransientFailureGetsAllItsStateAgain()
    {
        var failing = new TaskCompletionSource();
        var (session, calls) = LeaseApp("main", async (method, _, nth) =>
        {
            if (method != "render.add_window" || nth > 1) return null;
            await failing.Task;
            throw new IcicleError(IcicleErrorCodes.Busy, "The GPU device was lost; the render side is rebuilding on a new one.");
        });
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
    public void ASecondOwnerOfTheSameRenderStateThrows()
    {
        var (session, _) = LeaseApp("play");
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
    public void LayerAndAppLeasesSendOnlyWhatDiffersFromTheAppsDefaultAndResendToAReplacedApp()
    {
        var (session, calls) = LeaseApp("main");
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
        Assert.Equal("editor.drop:main", calls[0].Params["layer"]!.GetValue<string>());
        Assert.Equal(1.0, calls[0].Params["shapes"]![0]!.GetValue<double>());
        Assert.Equal([3UL, 4UL], calls[1].Params["entities"]!.AsArray().Select(static e => e!.GetValue<ulong>()));

        calls.Clear();
        marker.Clear();
        marker.Clear();
        outline.Highlight(windows, [], 1, UiColor.White);
        outline.Highlight(windows, [], 1, UiColor.White);
        hidden.Hide([]);
        Assert.Equal(["render.debug_draw", "render.set_highlight", "render.set_hidden"], calls.Select(static c => c.Method));
        Assert.Empty(calls[0].Params["shapes"]!.AsArray());
        Assert.Empty(calls[1].Params["entities"]!.AsArray());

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

    [Fact]
    public async Task EntityIndexReusesWorldCacheHierarchyWithoutDuplicateRpc()
    {
        var hierarchyCalls = 0;
        var session = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport((method, _) =>
            {
                if (method == "world.hierarchy")
                {
                    hierarchyCalls++;
                    return Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["entities"] = new JsonArray(
                            new JsonObject { ["entity"] = 10UL, ["parent"] = null, ["sceneId"] = "root", ["components"] = new JsonArray("icicle.SceneId") },
                            new JsonObject { ["entity"] = 20UL, ["parent"] = 10UL, ["sceneId"] = "child", ["components"] = new JsonArray("icicle.ChildOf", "icicle.SceneId") }),
                    });
                }
                return Task.FromResult<JsonNode?>(method switch
                {
                    "app.info" => new JsonObject { ["instance"] = "i1" },
                    "world.changes" => new JsonObject { ["cursor"] = "1.1", ["structural"] = new JsonArray(), ["changed"] = new JsonArray() },
                    "log.read" => new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() },
                    _ => new JsonObject(),
                });
            }),
            Selection: new SelectionModel(),
            Now: () => 0.0));

        await session.Cache.PullAsync();
        Assert.Equal(1, hierarchyCalls);

        var index = await session.IndexAsync();
        Assert.Equal(1, hierarchyCalls);
        Assert.Equal<ulong>([10UL, 20UL], index.Order);
        Assert.Equal<ulong>([20UL], index.ChildrenOf(10UL));
    }

    [Fact]
    public async Task EntityIndexReusesInFlightWorldCachePullAndKeepsStandaloneFallback()
    {
        var hierarchyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hierarchyCalls = 0;
        Task<JsonNode?> Handle(string method, JsonObject? _)
        {
            if (method == "world.hierarchy")
            {
                Interlocked.Increment(ref hierarchyCalls);
                return WaitHierarchyAsync();
            }
            return Task.FromResult<JsonNode?>(method switch
            {
                "app.info" => new JsonObject { ["instance"] = "i1" },
                "world.changes" => new JsonObject { ["cursor"] = "1.1", ["structural"] = new JsonArray(), ["changed"] = new JsonArray() },
                "log.read" => new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() },
                _ => new JsonObject(),
            });

            async Task<JsonNode?> WaitHierarchyAsync()
            {
                await hierarchyGate.Task;
                return new JsonObject
                {
                    ["entities"] = new JsonArray(
                        new JsonObject { ["entity"] = 1UL, ["parent"] = null, ["sceneId"] = "a", ["components"] = new JsonArray("icicle.SceneId") },
                        new JsonObject { ["entity"] = 2UL, ["parent"] = 1UL, ["sceneId"] = "b", ["components"] = new JsonArray("icicle.ChildOf", "icicle.SceneId") }),
                };
            }
        }

        var session = new AppSession(new AppSessionOptions(
            Id: "main",
            Connect: _ => FakeTransport(Handle),
            Selection: new SelectionModel(),
            Now: () => 0.0));

        // Overlap PullAsync and IndexAsync before HasHierarchy becomes true.
        var pullTask = session.Cache.PullAsync();
        var indexTask = session.IndexAsync();
        hierarchyGate.SetResult();
        await pullTask;
        var index = await indexTask;

        Assert.Equal(1, hierarchyCalls);
        Assert.Equal<ulong>([1UL, 2UL], index.Order);
        Assert.Equal<ulong>([2UL], index.ChildrenOf(1UL));

        // Standalone EntityIndexReader without any WorldCache pull still falls back to world.hierarchy.
        var standaloneCalls = 0;
        var standaloneCache = new WorldCache((m, p) => Handle(m, p));
        var reader = new EntityIndexReader((m, p) =>
        {
            if (m == "world.hierarchy") standaloneCalls++;
            return Handle(m, p);
        }, standaloneCache);
        var standaloneIndex = await reader.IndexAsync();
        Assert.Equal(1, standaloneCalls);
        Assert.Equal<ulong>([1UL, 2UL], standaloneIndex.Order);
    }
    [Fact]
    public async Task HierarchyAndSelectionRoundTripHighGenerationEntitiesWithoutAliasingZero()
    {
        const ulong parent = 9_007_199_254_740_992UL;
        const ulong child = parent + 1;
        AppCall call = (method, _) => Task.FromResult<JsonNode?>(method == "world.hierarchy"
            ? JsonNode.Parse("""
                {"entities":[
                    {"entity":0,"parent":null},
                    {"entity":"9007199254740992","parent":null},
                    {"entity":"9007199254740993","parent":"9007199254740992"}
                ]}
                """)
            : new JsonObject());
        var reader = new EntityIndexReader(call, new WorldCache(call));
        var index = await reader.IndexAsync();
        Assert.Equal<ulong>([0, parent, child], index.Order);
        Assert.Equal(parent, index.ParentOf(child));
        var args = SelectionIds.WithEntityRefs(new JsonObject { ["entity"] = index.IdOf(child), ["parent"] = parent });
        Assert.Equal("9007199254740993", args!["entity"]!.GetValue<string>());
        Assert.Equal("9007199254740992", args["parent"]!.GetValue<string>());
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
            var client = new ProtocolClient((app.Inspection ?? new InspectionServer(app)).CreateDirectTransport());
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
        var hierarchyCalls = 0;
        AppCall call = (m, _) =>
        {
            if (m != "world.hierarchy") return Task.FromResult<JsonNode?>(new JsonObject());
            if (++hierarchyCalls == 1) throw new IcicleError(IcicleErrorCodes.Timeout, "The App did not answer in time.");
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["entities"] = new JsonArray(new JsonObject { ["entity"] = 7UL, ["parent"] = null, ["components"] = new JsonArray("icicle.SceneId"), ["sceneId"] = "a" }),
            });
        };
        var reader = new EntityIndexReader(call, new WorldCache(call));

        await Assert.ThrowsAsync<IcicleError>(reader.IndexAsync);
        var index = await reader.IndexAsync();
        Assert.Equal(7UL, index.EntityOf("a"));
        Assert.Same(index, reader.Last);
    }
}
