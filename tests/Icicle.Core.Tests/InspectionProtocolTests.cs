using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class InspectionProtocolTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx.");
    }

    private static App CreateApp(AppMode mode = AppMode.Play, MemoryAssetSource? source = null, params PluginDefinition[] extra)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            HostInputPlugin.Instance,
            VolumePlugin.Instance,
            AnimationPlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.mem", register: [source]));
        foreach (var p in extra) plugins.Add(p);
        return App.Create(new AppOptions(
            Plugins: plugins,
            Mode: mode));
    }

    [Fact]
    public void JsonSchemaValidatorCoversCoreKeywordsAndCheckReplaceLocksMethodContract()
    {
        var schema = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["name"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[a-z]+$" },
                ["mode"] = JsonSchemaValidator.EnumSchema("fast", "slow"),
                ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 5 },
                ["tags"] = new JsonObject { ["type"] = "array", ["items"] = JsonSchemaValidator.StringSchema(), ["minItems"] = 1, ["maxItems"] = 2 },
            },
            required: ["name", "count"]);

        var valid = new JsonObject
        {
            ["name"] = "hero",
            ["mode"] = "fast",
            ["count"] = 3,
            ["tags"] = new JsonArray("a", "b"),
        };
        Assert.Null(JsonSchemaValidator.Validate(valid, schema));

        Assert.NotNull(JsonSchemaValidator.Validate(new JsonObject { ["name"] = "Hero1", ["count"] = 3 }, schema));
        Assert.NotNull(JsonSchemaValidator.Validate(new JsonObject { ["name"] = "hero", ["mode"] = "turbo", ["count"] = 3 }, schema));
        Assert.NotNull(JsonSchemaValidator.Validate(new JsonObject { ["name"] = "hero", ["count"] = 9 }, schema));
        Assert.NotNull(JsonSchemaValidator.Validate(new JsonObject { ["name"] = "hero", ["count"] = 3, ["tags"] = new JsonArray() }, schema));
        Assert.NotNull(JsonSchemaValidator.Validate(new JsonObject { ["name"] = "hero", ["count"] = 3, ["extra"] = true }, schema));

        // InspectionMethodDefinition.CheckReplace permits handler swap with same contract, rejects effect/schema change.
        var m1 = InspectionMethodDefinition.DefineSync("game.ping", "Ping.", InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject { ["v"] = 1 });
        var m2 = InspectionMethodDefinition.DefineSync("game.ping", "Ping v2.", InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject { ["v"] = 2 });
        var mBadEffect = InspectionMethodDefinition.DefineSync("game.ping", "Ping.", InspectionEffect.Write, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject());

        var check = InspectionMethodDefinition.Kind.CheckReplace!;
        Assert.Null(check(m1, m2));
        Assert.NotNull(check(m1, mBadEffect));
    }

    [Fact]
    public async Task InspectionServerHandlesJsonRpc2BatchNotificationsDiscoverReadOnlyAndSubscriptions()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var server = app.Inspection!;
        var handler = server.CreateHandler();

        // Parse error -> -32700
        var parseErr = JsonNode.Parse((await handler("{not json"))!)!.AsObject();
        Assert.Equal(-32700, parseErr["error"]!["code"]!.GetValue<int>());

        // Empty batch -> -32600
        var emptyBatch = JsonNode.Parse((await handler("[]"))!)!.AsObject();
        Assert.Equal(-32600, emptyBatch["error"]!["code"]!.GetValue<int>());

        // Notification returns null
        Assert.Null(await handler("""{"jsonrpc":"2.0","method":"app.pause"}"""));

        // Unknown method -> -32601 with Levenshtein candidate
        var unk = JsonNode.Parse((await handler("""{"jsonrpc":"2.0","id":1,"method":"app.inf"}"""))!)!.AsObject();
        Assert.Equal(-32601, unk["error"]!["code"]!.GetValue<int>());
        var candidates = unk["error"]!["data"]!["candidates"]!.AsArray().Select(static n => n!.GetValue<string>()).ToList();
        Assert.Contains("app.info", candidates);

        // Batch runs sequentially and omits notifications from reply array
        var batchRaw = await handler("""
            [
              {"jsonrpc":"2.0","id":1,"method":"app.step","params":{"frames":1}},
              {"jsonrpc":"2.0","method":"screen.print","params":{"text":"hi"}},
              {"jsonrpc":"2.0","id":2,"method":"app.info"}
            ]
            """);
        var batch = JsonNode.Parse(batchRaw!)!.AsArray();
        Assert.Equal(2, batch.Count);
        Assert.Equal(1, batch[0]!["id"]!.GetValue<int>());
        Assert.Equal(1u, batch[1]!["result"]!["frame"]!.GetValue<uint>());

        // OpenRPC 1.3.2 rpc.discover exposes sorted methods and x-icicle-* extensions
        var client = new ProtocolClient(handler);
        var doc = (JsonObject)(await client.DiscoverAsync())!;
        Assert.Equal("1.3.2", doc["openrpc"]!.GetValue<string>());
        var methods = doc["methods"]!.AsArray();
        var names = methods.Select(static m => m!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(names.OrderBy(static s => s, StringComparer.Ordinal).ToList(), names);
        var saveMeta = methods.First(static m => m!["name"]!.GetValue<string>() == "scene.save")!.AsObject();
        Assert.Equal("read", saveMeta["x-icicle-effect"]!.GetValue<string>());
        Assert.Contains("path", saveMeta["x-icicle-write-params"]!.AsArray().Select(static x => x!.GetValue<string>()));

        // ReadOnlyClient permits read + scene.save without path, rejects scene.save with path & write/control
        var ro = new ReadOnlyClient(app);
        var saved = (JsonObject)(await ro.SaveSceneAsync())!;
        Assert.NotNull(saved["scene"]);
        var roErr1 = await Assert.ThrowsAsync<IcicleError>(() => ro.SaveSceneAsync("out.scene"));
        Assert.Equal(IcicleErrorCodes.Forbidden, roErr1.Code);
        var roErr2 = await Assert.ThrowsAsync<IcicleError>(() => ro.CallAsync("app.pause"));
        Assert.Equal(IcicleErrorCodes.Forbidden, roErr2.Code);

        // Subscriptions push rpc.notify when array payload is non-empty
        var pushed = new List<JsonObject>();
        var subHandler = server.CreateHandler(new InspectionServeOptions(
            Notify: msg => pushed.Add(JsonNode.Parse(msg)!.AsObject())));
        var subClient = new ProtocolClient(subHandler);
        var sub = (JsonObject)(await subClient.CallAsync("rpc.subscribe", new JsonObject
        {
            ["method"] = "log.read",
            ["params"] = new JsonObject(),
        }))!;
        var subId = sub["subscription"]!.GetValue<string>();

        app.Log.Write(LogLevel.Info, "test", "hello subscriber");
        app.Step(1.0 / 60.0);
        Assert.NotEmpty(pushed);
        Assert.Equal("rpc.notify", pushed[0]["method"]!.GetValue<string>());
        Assert.Equal(subId, pushed[0]["params"]!["subscription"]!.GetValue<string>());

        var beforeCount = pushed.Count;
        await subClient.CallAsync("rpc.unsubscribe", new JsonObject { ["subscription"] = subId });
        app.Log.Write(LogLevel.Info, "test", "after unsub");
        app.Step(1.0 / 60.0);
        Assert.Equal(beforeCount, pushed.Count);
    }

    [Fact]
    public async Task WorldApplySupportsForwardRefsUndoRedoRollbackAndProtectsSceneInstanceSubtrees()
    {
        var prefabScene = """
            format = "icicle.scene@1"
            [components]
            "icicle.Transform" = 1
            [[entities]]
            id = "part"
            [entities.components."icicle.Transform"]
            translation = [1, 0, 0]
            """;
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["prefabs/prop.scene"] = Encoding.UTF8.GetBytes(prefabScene),
        });

        await using var app = CreateApp(AppMode.Edit, mem);
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var baseHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var feedCursor = (await client.CallAsync("world.changes"))!["cursor"]!.GetValue<string>();

        // Atomic batch with ~0 forward ref, children, and mutate indexed array patch.
        var applied = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "parent",
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(1, 2, 3) },
                },
            },
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "c1",
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject(),
                    ["icicle.ChildOf"] = new JsonObject { ["parent"] = "~0" },
                },
            },
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "c2",
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject(),
                    ["icicle.ChildOf"] = new JsonObject { ["parent"] = "~0" },
                },
            },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = "~0",
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject
                    {
                        ["translation"] = new JsonObject { ["1"] = 9 },
                    },
                },
            })))!;

        var parentId = applied["results"]![0]!["entity"]!.GetValue<ulong>();
        var c1Id = applied["results"]![1]!["entity"]!.GetValue<ulong>();
        var c2Id = applied["results"]![2]!["entity"]!.GetValue<ulong>();
        var mutatedTf = (float[])app.World.Get(new Entity(parentId), CoreComponents.Transform)!["translation"]!;
        Assert.Equal([1f, 9f, 3f], mutatedTf);

        // ChangeFeed recorded structural spawns.
        var changes = (JsonObject)(await client.CallAsync("world.changes", new JsonObject { ["since"] = feedCursor }))!;
        Assert.True(changes["structural"]!.AsArray().Count >= 3);

        // Reorder c2 before c1, then undo back to end (before: null).
        var rep = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "reparent",
                ["entity"] = c2Id,
                ["parent"] = parentId,
                ["before"] = c1Id,
            })))!;
        Assert.Equal(new[] { c2Id, c1Id }, app.World.Children(new Entity(parentId)).Select(static e => e.Raw).ToArray());

        var undoRep = (JsonObject)(await client.ApplyWorldOpsAsync(rep["inverse"]!.AsArray().DeepClone().AsArray()))!;
        Assert.Equal(new[] { c1Id, c2Id }, app.World.Children(new Entity(parentId)).Select(static e => e.Raw).ToArray());
        // Redo reorder
        await client.ApplyWorldOpsAsync(undoRep["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Equal(new[] { c2Id, c1Id }, app.World.Children(new Entity(parentId)).Select(static e => e.Raw).ToArray());
        await client.ApplyWorldOpsAsync(rep["inverse"]!.AsArray().DeepClone().AsArray());

        // Expect conflict rolls back entire batch!
        var beforeConflictHash = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var conflict = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "spawn", ["sceneId"] = "should_rollback" },
            new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = parentId,
                ["expect"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(999, 0, 0) },
                },
                ["components"] = new JsonObject
                {
                    ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(0, 0, 0) },
                },
            })));
        Assert.Equal(IcicleErrorCodes.Conflict, conflict.Code);
        Assert.Null(app.World.FindBySceneId("should_rollback"));
        Assert.Equal(beforeConflictHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // Full Undo via inverse restores exact base WorldHash.
        await client.ApplyWorldOpsAsync(applied["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Equal(baseHash, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());

        // SceneInstance derived subtree cannot be despawned or reparented.
        var h = app.Assets.Load($"{SceneComponents.SceneAssetKind.Id}:prefabs/prop.scene");
        await app.Assets.SettledAsync();
        var inst = app.World.Spawn(
            CoreComponents.Transform.Init(),
            SceneComponents.SceneInstance.Init(("scene", h)));
        app.Step(1.0 / 60.0);
        var derivedChild = Assert.Single(app.World.Children(inst));

        var forbidDespawn = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "despawn", ["entity"] = derivedChild.Raw })));
        Assert.Equal(IcicleErrorCodes.Forbidden, forbidDespawn.Code);

        var forbidReparent = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "reparent", ["entity"] = derivedChild.Raw, ["parent"] = null })));
        Assert.Equal(IcicleErrorCodes.Forbidden, forbidReparent.Code);
    }

    [Fact]
    public async Task CoreBuiltinRpcsSmokeCheckPasses()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["scripts/hello.cs"] = Encoding.UTF8.GetBytes("// id = \"aaaaaaaaaa\"\npublic class Hello {}\n"),
        });
        await using var app = CreateApp(AppMode.Play, mem);
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        Assert.NotNull(await client.CallAsync("app.info"));
        Assert.NotNull(await client.CallAsync("app.step", new JsonObject { ["frames"] = 2, ["dt"] = 1.0 / 60.0 }));
        Assert.NotNull(await client.CallAsync("registry.report"));
        Assert.NotNull(await client.CallAsync("schedule.report"));
        Assert.NotNull(await client.CallAsync("perf.counters"));
        Assert.NotNull(await client.CallAsync("perf.step_profile"));
        Assert.NotNull(await client.CallAsync("screen.print", new JsonObject { ["text"] = "ok", ["key"] = "k" }));
        Assert.NotNull(await client.CallAsync("screen.clear", new JsonObject { ["key"] = "k" }));
        Assert.NotNull(await client.CallAsync("world.entities"));
        Assert.NotNull(await client.CallAsync("world.query", new JsonObject { ["with"] = new JsonArray("icicle.Transform") }));
        Assert.NotNull(await client.CallAsync("world.detail"));
        Assert.NotNull(await client.CallAsync("world.resources"));
        Assert.NotNull(await client.CallAsync("asset.list"));
        Assert.NotNull(await client.CallAsync("asset.ids"));
        Assert.NotNull(await client.CallAsync("input.send", new JsonObject
        {
            ["events"] = new JsonArray(new JsonObject { ["kind"] = "key", ["code"] = "Space", ["down"] = true }),
        }));

        var loaded = (JsonObject)(await client.CallAsync("asset.load", new JsonObject { ["ref"] = "icicle.script:scripts/hello.cs" }))!;
        var handle = loaded["handle"]!.GetValue<uint>();
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        Assert.True(handle > 0u);
        Assert.NotNull(await client.CallAsync("asset.info", new JsonObject { ["ref"] = "icicle.script:scripts/hello.cs" }));
        Assert.NotNull(await client.CallAsync("asset.referrers", new JsonObject { ["ref"] = "icicle.script:scripts/hello.cs" }));
        Assert.NotNull(await client.CallAsync("asset.read", new JsonObject { ["path"] = "scripts/hello.cs" }));
        Assert.NotNull(await client.CallAsync("asset.release", new JsonObject { ["ref"] = "icicle.script:scripts/hello.cs" }));
    }

    [Fact]
    public async Task HostMethodsProtocolClientAndEndpointFileWorkCorrectly()
    {
        Assert.Equal(16, HostMethods.StandardNames.Count);
        Assert.Equal(".icicle/endpoint.json", ProtocolClient.EndpointFileName);

        var ep = new EndpointFile(EndpointFile.CurrentFormat, "http://127.0.0.1:4321", ["main", "editor"]);
        var epParsed = EndpointFile.Parse(ep.ToJsonString());
        Assert.Equal(ep.Format, epParsed.Format);
        Assert.Equal(ep.Url, epParsed.Url);
        Assert.Equal(ep.Apps, epParsed.Apps);

        var sampleApp = new HostAppInfo("main", "edit", "game", "demo", "serial", 1, "inst-1", "running");
        await using var app = CreateApp();
        await app.StartAsync();
        var hostDefs = HostMethods.Create(new HostHandlers
        {
            Apps = _ => ValueTask.FromResult<JsonNode?>(new JsonObject
            {
                ["apps"] = new JsonArray(sampleApp.ToJson()),
            }),
            Project = _ => ValueTask.FromResult<JsonNode?>(new JsonObject { ["open"] = true }),
            CreateApp = p => ValueTask.FromResult<JsonNode?>(new JsonObject { ["appId"] = p["appId"]?.DeepClone() ?? "play" }),
        });

        var served = HostMethods.ServeHost(hostDefs, app.Inspection!.CreateHandler());
        var client = new ProtocolClient(served);

        // Merged rpc.discover includes host.* methods tagged with x-icicle-plugin: "icicle.host".
        var disc = (JsonObject)(await client.DiscoverAsync())!;
        var hostAppsMeta = disc["methods"]!.AsArray().First(static m => m!["name"]!.GetValue<string>() == "host.apps")!.AsObject();
        Assert.Equal("icicle.host", hostAppsMeta["x-icicle-plugin"]!.GetValue<string>());

        // scene + sceneFrom mutual exclusion on host.create_app.
        var badCreate = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.create_app", new JsonObject
        {
            ["appId"] = "p",
            ["scene"] = "a.scene",
            ["sceneFrom"] = "main",
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, badCreate.Code);

        // ReadOnly ServeHost blocks control host methods.
        var roServed = HostMethods.ServeHost(hostDefs, app.Inspection!.CreateHandler(new InspectionServeOptions(ReadOnly: true)), readOnly: true);
        var roClient = new ProtocolClient(roServed);
        Assert.NotNull(await roClient.CallAsync("host.apps"));
        var blocked = await Assert.ThrowsAsync<IcicleError>(() => roClient.CallAsync("host.create_app", new JsonObject { ["appId"] = "p" }));
        Assert.Equal(IcicleErrorCodes.Forbidden, blocked.Code);

        // Notification helper produces valid JSON-RPC 2.0 notification.
        var note = JsonNode.Parse(HostMethods.AppsChangedNotification([sampleApp]))!.AsObject();
        Assert.Equal("host.apps_changed", note["method"]!.GetValue<string>());

        // No-app fallback returns -32601 for non-host methods.
        var hostOnly = new ProtocolClient(HostMethods.ServeHost(hostDefs, app: null));
        var missing = await Assert.ThrowsAsync<IcicleError>(() => hostOnly.CallAsync("app.info"));
        Assert.Equal(IcicleErrorCodes.MethodNotFound, missing.Code);

        // Timeout rejects with icicle.timeout.
        var slowClient = new ProtocolClient(
            async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(5), ct); return null; },
            timeout: TimeSpan.FromMilliseconds(30));
        var timedOut = await Assert.ThrowsAsync<IcicleError>(() => slowClient.CallAsync("app.info"));
        Assert.Equal(IcicleErrorCodes.Timeout, timedOut.Code);
    }

    [Fact]
    public async Task RunScriptParsesAllRealExampleScriptsSupportsMatchersAndRunsFrames()
    {
        var root = FindRepoRoot();
        var runFiles = Directory.EnumerateFiles(Path.Combine(root, "examples"), "*.run", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(runFiles);
        foreach (var file in runFiles)
        {
            var parsed = RunScriptCodec.Read(File.ReadAllText(file));
            Assert.Equal(RunScript.CurrentFormat, parsed.Format);
            var reEmitted = RunScriptCodec.Emit(parsed);
            var reparsed = RunScriptCodec.Read(reEmitted);
            Assert.Equal(parsed.Steps.Count, reparsed.Steps.Count);
        }

        // $null round-trip + $approx / $gte / $lte matchers + unknown $op rejection.
        var toml = """
            format = "icicle.run@1"

            [[steps]]
            frame = 0
            call = "app.info"
            [steps.expect]
            frame = { "$gte" = 0 }
            mode = "play"

            [[steps]]
            frame = 2
            call = "world.apply"
            [steps.params]
            ops = [{ op = "spawn", sceneId = "box" }]
            """;
        var script = RunScriptCodec.Read(toml);
        Assert.Empty(RunScriptCodec.Match(new JsonObject { ["$approx"] = new JsonArray(1.0, 0.05) }, JsonValue.Create(1.02)));
        Assert.NotEmpty(RunScriptCodec.Match(new JsonObject { ["$approx"] = new JsonArray(1.0, 0.01) }, JsonValue.Create(1.05)));
        Assert.Empty(RunScriptCodec.Match(new JsonObject { ["$lte"] = 5.0 }, JsonValue.Create(5.0)));
        Assert.Empty(RunScriptCodec.Match(null, null));

        // $null sentinel restores to JSON null and re-emits as { "$null" = true }.
        var nullScript = RunScriptCodec.Read("""
            format = "icicle.run@1"
            [[steps]]
            frame = 0
            call = "app.info"
            [steps.params]
            empty = { "$null" = true }
            """);
        Assert.True(nullScript.Steps[0].Params!.ContainsKey("empty"));
        Assert.Null(nullScript.Steps[0].Params!["empty"]);
        Assert.Contains("$null", RunScriptCodec.Emit(nullScript), StringComparison.Ordinal);

        var badOp = Assert.Throws<IcicleError>(() => RunScriptCodec.ValidateExpect(new JsonObject { ["$bogus"] = 1 }, "expect"));
        Assert.Equal(IcicleErrorCodes.InvalidScript, badOp.Code);

        // Run in read-write mode => passes.
        await using var app = CreateApp();
        await app.StartAsync();
        var runner = new ScriptRunner(app, script);
        var report = await runner.RunToAsync(2);
        Assert.True(report.Ok);
        Assert.NotNull(app.World.FindBySceneId("box"));

        // Run in read-only mode => rejects write step with icicle.forbidden.
        await using var appRo = CreateApp();
        await appRo.StartAsync();
        var roRunner = new ScriptRunner(appRo, script, new RunScriptOptions(ReadOnly: true));
        var roReport = await roRunner.RunToAsync(2);
        Assert.False(roReport.Ok);
        Assert.Equal(IcicleErrorCodes.Forbidden, roReport.Steps[1].Error?.Kind);
    }

    [Fact]
    public async Task ReparentReordersRootEntitiesAndUndoesToOriginalOrder()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var r1 = app.World.Spawn().Raw;
        var r2 = app.World.Spawn().Raw;
        var r3 = app.World.Spawn().Raw;
        Assert.Equal(new[] { r1, r2, r3 }, app.World.Roots().Select(static e => e.Raw).ToArray());

        // Move r1 to the end of roots (parent: null, before: null).
        var toEnd = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "reparent", ["entity"] = r1, ["parent"] = null, ["before"] = null })))!;
        Assert.Equal(new[] { r2, r3, r1 }, app.World.Roots().Select(static e => e.Raw).ToArray());

        // Undo puts r1 back before r2.
        await client.ApplyWorldOpsAsync(toEnd["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Equal(new[] { r1, r2, r3 }, app.World.Roots().Select(static e => e.Raw).ToArray());

        // Move r3 before r2, then undo puts r3 back at the end.
        var toMid = (JsonObject)(await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject { ["op"] = "reparent", ["entity"] = r3, ["parent"] = null, ["before"] = r2 })))!;
        Assert.Equal(new[] { r1, r3, r2 }, app.World.Roots().Select(static e => e.Raw).ToArray());

        await client.ApplyWorldOpsAsync(toMid["inverse"]!.AsArray().DeepClone().AsArray());
        Assert.Equal(new[] { r1, r2, r3 }, app.World.Roots().Select(static e => e.Raw).ToArray());
    }

    [Fact]
    public async Task WriteMessagesAcceptsValuesFieldAndBoolFieldSchemaRoundTrips()
    {
        var ping = MessageDefinition.Define(
            "test.Ping",
            ComponentSchema.Create(("active", FieldSchema.Bool.Default(false)), ("count", FieldSchema.U32.Default(0u))));
        var cfg = ResourceDefinition.Define(
            "test.Toggle",
            ComponentSchema.Create(("enabled", FieldSchema.Bool.Default(false))));
        var extra = new PluginDefinition("test.msg", register: [ping, cfg]);

        await using var app = CreateApp(extra: extra);
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var res = (await client.CallAsync("world.write_messages", new JsonObject
        {
            ["message"] = "test.Ping",
            ["values"] = new JsonArray(new JsonObject { ["active"] = true, ["count"] = 3 }),
        }))!.AsObject();
        Assert.Equal(1, res["written"]!.GetValue<int>());

        var readRes = (await client.CallAsync("world.read_messages", new JsonObject
        {
            ["message"] = "test.Ping",
        }))!.AsObject();
        var msgs = readRes["messages"]!.AsArray();
        Assert.Single(msgs);
        Assert.True(msgs[0]!["active"]!.GetValue<bool>());
        Assert.Equal(3, msgs[0]!["count"]!.GetValue<int>());

        app.World.InsertResource(cfg, ("enabled", 1u));
        Assert.Equal(true, app.World.GetResource(cfg)["enabled"]);
        Assert.Equal("boolean", FieldSchema.Bool.JsonSchema["type"]!.GetValue<string>());
    }
}
