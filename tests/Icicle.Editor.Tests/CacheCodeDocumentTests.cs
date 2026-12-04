using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;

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
                    ["order"] = UlongArray(order),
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
        var s1 = cache.Structure;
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
        var touched = cache.TouchedSince(s1);
        Assert.NotNull(touched);
        Assert.Contains(1UL, touched!);
        Assert.Contains(2UL, touched!);
        Assert.Single(cache.Log);
        Assert.Equal("watch out", cache.Log[0].Message);

        // App instance changes -> onReplaced fires strictly before onChange, touchedSince old structure is null.
        events.Clear();
        instance = "inst-2";
        nextStructural = new JsonArray();
        logs = new JsonArray();
        logCursor = 0;
        order = [10UL];
        await cache.PullAsync();
        Assert.Equal(["replaced", "change"], events);
        Assert.Equal("inst-2", cache.Instance);
        Assert.Null(cache.TouchedSince(s1));
    }

    [Fact]
    public async Task AppSessionRewritesEntityRefsCachesViewInfoAndResetsOnReplace()
    {
        var now = 0.0;
        var instance = "a1";
        var viewCalls = 0;
        var deviceCalls = 0;
        var syncCalls = 0;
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
                        return Task.FromResult<JsonNode?>(new JsonObject { ["order"] = UlongArray([1UL, 2UL]) });
                    case "log.read":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["cursor"] = 0, ["records"] = new JsonArray() });
                    case "world.query":
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["entities"] = new JsonArray(
                                (JsonNode)new JsonObject
                                {
                                    ["entity"] = 1UL,
                                    ["sceneId"] = "prefab-root",
                                    ["components"] = new JsonObject(),
                                    ["names"] = new JsonArray("icicle.SceneInstance", "icicle.Transform"),
                                },
                                (JsonNode)new JsonObject
                                {
                                    ["entity"] = 2UL,
                                    ["sceneId"] = "inner-child",
                                    ["components"] = new JsonObject { ["icicle.ChildOf"] = new JsonObject { ["parent"] = 1UL } },
                                    ["names"] = new JsonArray("icicle.ChildOf", "icicle.MeshRenderer"),
                                }),
                        });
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
                    case "render.set_show":
                        syncCalls++;
                        return Task.FromResult<JsonNode?>(null);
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
        _ = await session.CallAsync("render.set_upscaling", new JsonObject());
        _ = await session.CallAsync("render.view_info");
        Assert.Equal(2, viewCalls);

        // OnceAsync caches until replace.
        _ = await session.OnceAsync("render.device_info");
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(1, deviceCalls);

        // Sync deduplicates identical params.
        session.Sync("show", "render.set_show", new JsonObject { ["grid"] = true });
        session.Sync("show", "render.set_show", new JsonObject { ["grid"] = true });
        Assert.True(session.IsSynced("show"));
        Assert.Equal(1, syncCalls);

        // EntityIndex promotes derived SceneInstance child to outermost SceneInstance.
        var idx = await session.IndexAsync();
        Assert.Equal(1UL, idx.Promoted(2UL));
        Assert.Equal([2UL], idx.Derived(1UL).ToArray());
        Assert.Equal(["prefab-root"], idx.Selectable.ToArray());

        // Forget clears facts/sync/undo and fires OnReplaced.
        session.Forget();
        Assert.Equal(1, replacedCount);
        Assert.False(session.IsSynced("show"));
        _ = await session.OnceAsync("render.device_info");
        Assert.Equal(2, deviceCalls);
    }

    [Fact]
    public async Task GameCodeRebuildsOnCodeChangeAndReportsLastError()
    {
        var codeChanges = 1;
        var failBuild = true;
        var rebuilds = 0;
        var toasts = new List<EditorToast>();
        var dismissed = new List<string>();
        var receipts = new List<string>();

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
                        ["lastError"] = failBuild ? "CS1002: ; expected" : null,
                    })),
                "host.rebuild_app" => failBuild
                    ? throw new IcicleError(IcicleErrorCodes.MethodFailed, "build failed")
                    : Task.FromResult<JsonNode?>(JsonValue.Create(++rebuilds)),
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

        await code.CurrentAsync();
        Assert.Single(toasts);
        Assert.Equal("CS1002: ; expected", toasts[0].Detail);
        Assert.Equal("rebuild", toasts[0].Key);

        // Same codeChanges not retried automatically.
        await code.CurrentAsync();
        Assert.Single(toasts);

        // Next change succeeds, dismisses error toast, emits receipt.
        codeChanges = 2;
        failBuild = false;
        await code.CurrentAsync();
        Assert.Equal(1, rebuilds);
        Assert.Contains("rebuild", dismissed);
        Assert.Single(receipts);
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

    private static JsonArray UlongArray(ulong[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }
}
