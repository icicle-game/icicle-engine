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
            InspectionPlugin.Instance,
        };
        if (source is not null)
            plugins.Add(new PluginDefinition("test.mem", register: [source]));
        foreach (var p in extra) plugins.Add(p);
        return App.Create(new AppOptions(
            Plugins: plugins,
            Mode: mode));
    }

    private sealed class CountingRedraw : IRedrawRequest
    {
        public int Requests;
        public void Request() => Requests++;
    }

    [Fact]
    public async Task AppPaysForItsProtocolServerOnlyOnceSomebodyAsks_EvenFromAStepListener()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        InspectionServer? fromListener = null;
        app.OnStep(() => fromListener ??= app.Inspection);
        Assert.Null(app.World.Observe);

        app.Step(.01);

        Assert.NotNull(app.World.Observe);
        Assert.Same(fromListener, app.Inspection);
        var version = app.Inspection.ChangeVersion;
        app.Step(.01);
        Assert.True(app.Inspection.ChangeVersion > version);
    }

    [Fact]
    public async Task AppWithoutTheProtocolPluginNamesItWhenAsked()
    {
        await using var app = App.Create(new AppOptions([]));
        Assert.Contains(InspectionPlugin.Name, Assert.Throws<InvalidOperationException>(() => app.Inspection).Message);
    }

    [Fact]
    public async Task InputSendQueuesEveryEventOrNone()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        static JsonObject Key(string phase) => new() { ["code"] = "Space", ["kind"] = "key", ["phase"] = phase };
        var down = Key("down");
        var up = Key("up");
        await client.CallAsync("input.send", new JsonObject { ["events"] = new JsonArray(down, up) });
        app.Step(.01);
        var frame = app.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        Assert.Collection(frame.Events,
            ev => Assert.Equal(KeyPhase.Down, Assert.IsType<KeyInputEvent>(ev).Phase),
            ev => Assert.Equal(KeyPhase.Up, Assert.IsType<KeyInputEvent>(ev).Phase));

        var ended = new JsonObject { ["kind"] = "touch", ["phase"] = "ended", ["x"] = 1, ["y"] = 2 };
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("input.send",
            new JsonObject { ["events"] = new JsonArray(Key("down"), ended.DeepClone()) }));
        Assert.Equal("events[1].phase", error.Path);

        var script = new RunScript(RunScript.CurrentFormat, [new RunScriptStep(1, "input.send", new JsonObject { ["events"] = new JsonArray(ended.DeepClone()) })]);
        var runner = new ScriptRunner(app, script);
        await runner.StepFrameAsync();
        Assert.Contains("ended", Assert.Single(runner.GetReport().Steps).Error?.Message);
        Assert.Empty(frame.Events);
    }


    [Fact]
    public async Task WriteCallRejectedBeforeItRunsAsksForNoFrame_AndOneThatRunsAsksForOne()
    {
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance], Mode: AppMode.Edit));
        await using (app)
        {
            await app.StartAsync();
            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            var client = new ProtocolClient(app.Inspection.CreateHandler());
            var readOnly = new ProtocolClient(app.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: true)));

            await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.spawn_entity", new JsonObject { ["bogus"] = 1 }));
            await Assert.ThrowsAsync<IcicleError>(() => readOnly.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() }));
            Assert.Equal(0, redraw.Requests);

            await client.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() });
            Assert.Equal(1, redraw.Requests);
        }
    }

    [Fact]
    public async Task AppInfoFrameIsTheSimulationFrameThatEditModeStepsDoNotAdvance_AndItsSummarySaysSo()
    {
        await using var app = CreateApp(AppMode.Edit);
        await app.StartAsync();
        for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        var info = (JsonObject)(await client.CallAsync("app.info"))!;
        Assert.Equal(0u, info["frame"]!.GetValue<uint>());
        foreach (var method in new[] { "app.info", "app.step" })
            Assert.Contains("Edit Mode", app.Registry.GetEntry(InspectionMethodDefinition.Kind, method)!.Value.Summary);
    }

    [Fact]
    public void JsonSchemaValidatorCoversCoreKeywordsAndReplacingLocksMethodContract()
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

        // Another handler may take the place of one with the same contract, another effect or schema may not.
        var m1 = InspectionMethodDefinition.DefineSync("game.ping", "Ping.", InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject { ["v"] = 1 });
        var m2 = InspectionMethodDefinition.DefineSync("game.ping", "Ping v2.", InspectionEffect.Read, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject { ["v"] = 2 });
        var mBadEffect = InspectionMethodDefinition.DefineSync("game.ping", "Ping.", InspectionEffect.Write, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), static (_, _) => new JsonObject());

        IRegistryKind kind = InspectionMethodDefinition.Kind;
        Assert.Null(kind.CheckReplaceUntyped(m1, m2));
        Assert.NotNull(kind.CheckReplaceUntyped(m1, mBadEffect));
    }

    [Fact]
    public void JsonSchemaValidatorHandlesInt64BoundsExactIntegerEqualityAndPatternCache()
    {
        // 2^63 must never overflow (long)d into long.MinValue.
        const double twoPow63 = 9_223_372_036_854_775_808.0;
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonValue.Create(twoPow63), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("9223372036854775808"), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("9223372036854775808.0"), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonValue.Create(9_223_372_036_854_775_808UL), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonValue.Create(9_223_372_036_854_775_808m), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("-9223372036854775809"), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("1e-30"), out _));
        Assert.False(JsonSchemaValidator.TryGetInt64(JsonValue.Create(1.5m), out _));

        Assert.True(JsonSchemaValidator.TryGetInt64(JsonValue.Create(long.MaxValue), out var maxL));
        Assert.Equal(long.MaxValue, maxL);
        Assert.True(JsonSchemaValidator.TryGetInt64(JsonValue.Create((decimal)long.MaxValue), out var maxDec));
        Assert.Equal(long.MaxValue, maxDec);
        Assert.True(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("9223372036854775807.0"), out var maxParsed));
        Assert.Equal(long.MaxValue, maxParsed);
        Assert.True(JsonSchemaValidator.TryGetInt64(JsonValue.Create(-twoPow63), out var minD));
        Assert.Equal(long.MinValue, minD);
        Assert.True(JsonSchemaValidator.TryGetInt64(JsonNode.Parse("-9223372036854775808"), out var minParsed));
        Assert.Equal(long.MinValue, minParsed);

        // Exact integer equality distinguishes 2^53 from 2^53 + 1 while keeping 1 == 1.0.
        Assert.False(JsonSchemaValidator.NodesEqual(JsonValue.Create(9_007_199_254_740_992L), JsonValue.Create(9_007_199_254_740_993L)));
        Assert.False(JsonSchemaValidator.NodesEqual(JsonNode.Parse("9007199254740992"), JsonNode.Parse("9007199254740993")));
        Assert.False(JsonSchemaValidator.NodesEqual(JsonValue.Create(9_007_199_254_740_993L), JsonValue.Create(9_007_199_254_740_992.0)));
        Assert.True(JsonSchemaValidator.NodesEqual(JsonValue.Create(9_007_199_254_740_992L), JsonValue.Create(9_007_199_254_740_992.0)));
        Assert.True(JsonSchemaValidator.NodesEqual(JsonValue.Create(1), JsonValue.Create(1.0)));
        Assert.True(JsonSchemaValidator.NodesEqual(JsonNode.Parse("1"), JsonNode.Parse("1.0")));
        Assert.False(JsonSchemaValidator.NodesEqual(JsonValue.Create(long.MaxValue), JsonValue.Create(twoPow63)));
        Assert.False(JsonSchemaValidator.NodesEqual(JsonValue.Create(ulong.MaxValue), JsonValue.Create(ulong.MaxValue - 1UL)));
        Assert.False(JsonSchemaValidator.NodesEqual(JsonValue.Create(-1L), JsonValue.Create(ulong.MaxValue)));
        Assert.NotNull(JsonSchemaValidator.Validate(
            JsonValue.Create(9_007_199_254_740_993L),
            new JsonObject { ["const"] = 9_007_199_254_740_992L }));

        // Pattern cache remains bounded and validates repeated + overflow patterns.
        for (var i = 0; i < 300; i++)
        {
            var patSchema = new JsonObject { ["type"] = "string", ["pattern"] = $"^item_{i}$" };
            Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create($"item_{i}"), patSchema));
            Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create($"other_{i}"), patSchema));
        }
    }

    [Fact]
    public async Task WrapJsonRpcReparentsUnparentedResultClonesParentedAndJsonUtilHandlesOversizedPayloads()
    {
        var unparented = new JsonObject { ["ok"] = true };
        var holder = new JsonObject { ["child"] = new JsonObject { ["v"] = 7 } };
        var shared = new JsonObject { ["s"] = 9 };

        var send = InspectionServer.WrapJsonRpc((method, _) => method switch
        {
            "fresh" => ValueTask.FromResult<JsonNode?>(unparented),
            "parented" => ValueTask.FromResult<JsonNode?>(holder["child"]),
            "shared" => ValueTask.FromResult<JsonNode?>(shared),
            _ => ValueTask.FromResult<JsonNode?>(null),
        });

        var r1 = await send("{\"jsonrpc\":\"2.0\",\"method\":\"fresh\",\"id\":1}");
        Assert.Contains("\"ok\":true", r1!, StringComparison.Ordinal);
        Assert.NotNull(unparented.Parent);

        var r2 = await send("{\"jsonrpc\":\"2.0\",\"method\":\"parented\",\"id\":2}");
        Assert.Contains("\"v\":7", r2!, StringComparison.Ordinal);
        Assert.Same(holder, holder["child"]!.Parent);

        var r3a = await send("{\"jsonrpc\":\"2.0\",\"method\":\"shared\",\"id\":3}");
        var r3b = await send("{\"jsonrpc\":\"2.0\",\"method\":\"shared\",\"id\":4}");
        Assert.Contains("\"s\":9", r3a!, StringComparison.Ordinal);
        Assert.Contains("\"s\":9", r3b!, StringComparison.Ordinal);

        // Oversized payload (> 1 MiB) followed by small payload leaves no stale bytes.
        var big = new string('x', 1_100_000);
        var bigJson = JsonUtil.ToCompactJson(new JsonObject { ["b"] = big });
        Assert.Equal(big.Length + 8, bigJson.Length);
        Assert.Equal("{\"a\":1}", JsonUtil.ToCompactJson(new JsonObject { ["a"] = 1 }));
        Assert.Equal("null", JsonUtil.ToCompactJson(null));
    }

    [Fact]
    public async Task EntityJsonBoundaryRoundTripsSafeNumbersAndHighGenerationStrings()
    {
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef.Default(Entity.None))));
        await using var app = CreateApp(extra: new PluginDefinition("game.link", register: [link]));
        await app.StartAsync();

        // Values <= 2^53 - 1 stay JSON numbers; values > 2^53 - 1 encode as exact decimal strings.
        var safe = Entity.FromParts(42u, (1u << 21) - 1u);
        var safeJson = ValueCodec.EncodeEntityId(safe);
        Assert.Equal(System.Text.Json.JsonValueKind.Number, safeJson.GetValueKind());
        Assert.Equal(safe.Raw, safeJson.GetValue<ulong>());
        Assert.True(ValueCodec.TryDecodeEntityId(safeJson, out var safeBack) && safeBack == safe);

        var noneJson = ValueCodec.EncodeEntityId(Entity.None);
        Assert.Equal(System.Text.Json.JsonValueKind.String, noneJson.GetValueKind());
        Assert.Equal(Entity.None.Raw.ToString(System.Globalization.CultureInfo.InvariantCulture), noneJson.GetValue<string>());
        Assert.True(ValueCodec.TryDecodeEntityId(noneJson, out var noneBack) && noneBack == Entity.None);

        var refSchema = FieldSchema.EntityRef.JsonSchema;
        Assert.Null(JsonSchemaValidator.Validate(safeJson, refSchema));
        Assert.Null(JsonSchemaValidator.Validate(noneJson, refSchema));

        // Seed two slots at generation 2^21 -> Raw = 2^53 and 2^53 + 1 (indistinguishable as double!).
        var s0 = app.World.Spawn();
        var s1 = app.World.Spawn();
        app.World.Despawn(s0);
        app.World.Despawn(s1);
        app.World.SetDeadSlotGeneration(0u, 1u << 21);
        app.World.SetDeadSlotGeneration(1u, 1u << 21);
        var hi0 = app.World.Spawn();
        var hi1 = app.World.Spawn(link.Init(("to", hi0)));
        Assert.Equal(9_007_199_254_740_992UL, hi0.Raw);
        Assert.Equal(9_007_199_254_740_993UL, hi1.Raw);

        var detail = SceneCodec.GetWorldDetail(app.World).ToJson();
        Assert.Contains(detail["entities"]!.AsArray(), item => item!["entity"]!.ToJsonString() == "\"9007199254740993\"");
        var changes = new WorldChanges("1.0", [new StructuralChangeRecord("spawn", hi0, null, [])],
            [new ChangedComponentsRecord(hi1, ["game.Link"])]).ToJson();
        Assert.Equal("9007199254740992", changes["structural"]![0]!["entity"]!.GetValue<string>());
        Assert.Equal("9007199254740993", changes["changed"]![0]!["entity"]!.GetValue<string>());
        Assert.Equal("9007199254740993", new SceneInstanceState(hi1, "ready").ToJson()["entity"]!.GetValue<string>());

        // Both string and exact integer forms resolve distinctly.
        Assert.Equal(hi0, ValueCodec.ResolveEntity(app.World, JsonValue.Create("9007199254740992"), "entity"));
        Assert.Equal(hi1, ValueCodec.ResolveEntity(app.World, JsonValue.Create("9007199254740993"), "entity"));
        Assert.Equal(hi1, ValueCodec.ResolveEntity(app.World, JsonNode.Parse("9007199254740993"), "entity"));

        // Numeric SceneId still takes precedence over raw handle string parsing.
        var named = app.World.Spawn(CoreComponents.SceneId.Init("9007199254740992"));
        Assert.Equal(named, ValueCodec.ResolveEntity(app.World, JsonValue.Create("9007199254740992"), "entity"));
        app.World.Despawn(named);

        // RPC world.get_components & world.apply round-trip high-gen entities via string form and inverse ops.
        var send = app.Inspection.CreateHandler();
        var gotRaw = await send("{\"jsonrpc\":\"2.0\",\"method\":\"world.get_components\",\"params\":{\"entity\":\"9007199254740993\"},\"id\":1}");
        var got = JsonNode.Parse(gotRaw!)!["result"]!;
        Assert.Equal("9007199254740993", got["entity"]!.GetValue<string>());
        Assert.Equal("9007199254740992", got["components"]!["game.Link"]!["to"]!.GetValue<string>());

        // Exact integer form on JSON wire also works.
        var gotNumRaw = await send("{\"jsonrpc\":\"2.0\",\"method\":\"world.get_components\",\"params\":{\"entity\":9007199254740993},\"id\":2}");
        var gotNum = JsonNode.Parse(gotNumRaw!)!["result"]!;
        Assert.Equal("9007199254740993", gotNum["entity"]!.GetValue<string>());

        // world.apply insert + inverse restoring Entity.None / high-gen Entity works without precision loss.
        var applyRaw = await send("{\"jsonrpc\":\"2.0\",\"method\":\"world.apply\",\"params\":{\"ops\":[{\"op\":\"insert\",\"entity\":\"9007199254740993\",\"components\":{\"game.Link\":{\"to\":null}}}]},\"id\":3}");
        var inv = JsonNode.Parse(applyRaw!)!["result"]!["inverse"]!;
        Assert.Equal(Entity.None, (Entity)app.World.Get(hi1, link)!["to"]!);
        var undoReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "world.apply",
            ["params"] = new JsonObject { ["ops"] = inv.DeepClone() },
            ["id"] = 4,
        };
        await send(JsonUtil.ToCompactJson(undoReq));
        Assert.Equal(hi0, (Entity)app.World.Get(hi1, link)!["to"]!);
    }

    [Fact]
    public async Task InspectionServerHandlesJsonRpc2BatchNotificationsDiscoverReadOnlyAndSubscriptions()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var server = app.Inspection;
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

        // Who may only read may read and save a Scene without a path, but not write a file or the World, nor control the App.
        var ro = new ProtocolClient(server.CreateHandler(new InspectionServeOptions(ReadOnly: true)));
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
    public async Task AWriteAfterACursorWasReadIsAfterThatCursorWithoutAStepBetween()
    {
        await using var app = CreateApp(AppMode.Edit);
        await app.StartAsync();
        app.World.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init());
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        async Task<(string Cursor, string[] Changed)> ReadAsync(string? since)
        {
            var read = (await client.CallAsync("world.changes", since is null ? null : new JsonObject { ["since"] = since }))!;
            return (read["cursor"]!.GetValue<string>(),
                [.. read["changed"]!.AsArray().SelectMany(static c => c!["components"]!.AsArray()).Select(static c => c!.GetValue<string>())]);
        }
        app.Step(0);
        var (cursor, _) = await ReadAsync(null);
        for (var x = 1; x <= 2; x++)
        {
            Assert.Empty((await ReadAsync(cursor)).Changed);
            await client.CallAsync("world.mutate_components", new JsonObject
            {
                ["entity"] = "hero",
                ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(x, 0, 0) } },
            });
            (cursor, var changed) = await ReadAsync(cursor);
            Assert.Contains("icicle.Transform", changed);
        }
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
        var client = new ProtocolClient(app.Inspection.CreateHandler());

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
    public async Task ScenePasteComponentsReturnsInverseThatRestoresTargets()
    {
        await using var app = CreateApp(AppMode.Edit, new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>()));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        var src = app.World.Spawn(CoreComponents.SceneId.Init("src"), CoreComponents.Transform.Init(("translation", new[] { 5f, 6f, 7f })));
        var had = app.World.Spawn(CoreComponents.SceneId.Init("had"), CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })));
        var lacked = app.World.Spawn(CoreComponents.SceneId.Init("lacked"));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        var copied = (JsonObject)(await client.CallAsync("scene.copy_components", new JsonObject
        {
            ["entity"] = src.Raw,
            ["components"] = new JsonArray("icicle.Transform"),
        }))!;
        var pasted = (JsonObject)(await client.CallAsync("scene.paste_components", new JsonObject
        {
            ["entities"] = new JsonArray(had.Raw, lacked.Raw),
            ["text"] = copied["text"]!.GetValue<string>(),
        }))!;
        Assert.Equal([5f, 6f, 7f], (float[])app.World.Get(had, CoreComponents.Transform)!["translation"]!);
        Assert.Equal([5f, 6f, 7f], (float[])app.World.Get(lacked, CoreComponents.Transform)!["translation"]!);

        var inverse = Assert.IsType<JsonArray>(pasted["inverse"]);
        await client.ApplyWorldOpsAsync(inverse.DeepClone().AsArray());
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
        Assert.Equal([1f, 2f, 3f], (float[])app.World.Get(had, CoreComponents.Transform)!["translation"]!);
        Assert.Null(app.World.Get(lacked, CoreComponents.Transform));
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
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        Assert.NotNull(await client.CallAsync("app.info"));
        Assert.NotNull(await client.CallAsync("app.step", new JsonObject { ["frames"] = 2, ["dt"] = 1.0 / 60.0 }));
        Assert.NotNull(await client.CallAsync("registry.report"));
        Assert.NotNull(await client.CallAsync("schedule.report"));
        Assert.NotNull(await client.CallAsync("perf.read"));
        Assert.NotNull(await client.CallAsync("perf.profile"));
        var memory = (JsonObject)(await client.CallAsync("perf.memory"))!;
        Assert.True(memory["gcHeapBytes"]!.GetValue<long>() > 0);
        Assert.True(memory["allocatedBytes"]!.GetValue<long>() > 0);
        Assert.Equal(3, memory["gcCounts"]!.AsArray().Count);
        Assert.True(memory["gcPauseMs"]!.GetValue<double>() >= 0.0);
        Assert.True(memory["workingSetBytes"]!.GetValue<long>() > 0);
        Assert.NotNull(await client.CallAsync("screen.print", new JsonObject { ["text"] = "ok", ["key"] = "k" }));
        Assert.NotNull(await client.CallAsync("screen.clear", new JsonObject { ["key"] = "k" }));
        Assert.NotNull(await client.CallAsync("world.hierarchy"));
        Assert.NotNull(await client.CallAsync("world.query", new JsonObject { ["with"] = new JsonArray("icicle.Transform") }));
        Assert.NotNull(await client.CallAsync("world.detail"));
        Assert.NotNull(await client.CallAsync("world.get_resources"));
        var assetList = (JsonObject)(await client.CallAsync("asset.list"))!;
        var listedFiles = Assert.IsType<JsonArray>(assetList["files"]);
        Assert.Contains(listedFiles, static f => string.Equals(f?["path"]?.GetValue<string>(), "scripts/hello.cs", StringComparison.Ordinal));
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
        Assert.NotNull(await client.CallAsync("asset.read", new JsonObject { ["path"] = "scripts/hello.cs", ["encoding"] = "text" }));
        Assert.NotNull(await client.CallAsync("asset.release", new JsonObject { ["ref"] = "icicle.script:scripts/hello.cs" }));
    }

    [Fact]
    public void TheStandardNamesAreTheMethodsOfAHostThatHandlesEverything()
    {
        Func<JsonFields, ValueTask<JsonNode?>> unused = static _ => default;
        var handlers = new HostHandlers { Apps = unused, Project = unused };
        foreach (var handler in typeof(HostHandlers).GetProperties()) handler.SetValue(handlers, unused);

        Assert.Equal(HostMethods.StandardNames, HostMethods.Create(handlers).Select(static method => method.Id));
    }

    [Fact]
    public async Task HostMethodsProtocolClientAndEndpointFileWorkCorrectly()
    {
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
            CreateApp = p => ValueTask.FromResult<JsonNode?>(new JsonObject { ["appId"] = p.String("appId") }),
        });

        var served = HostMethods.ServeHost(hostDefs, app.Inspection.CreateHandler());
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
        var roServed = HostMethods.ServeHost(hostDefs, app.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: true)), readOnly: true);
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

    [Theory]
    [InlineData("host.set_input_focus", """{"appId":"play","window":"main","rect":{"x":10.5,"y":20,"width":640,"height":360}}""")]
    [InlineData("host.set_input_focus", """{"appId":"editor","window":"main"}""")]
    [InlineData("host.set_input_focus", """{"appId":null}""")]
    [InlineData("host.import_files", """{"paths":["/tmp/hero.glb"],"folder":"assets/props"}""")]
    [InlineData("host.window", "{}")]
    [InlineData("host.window_control", """{"action":"start_resize","edge":"se"}""")]
    [InlineData("host.open_code", """{"path":"src/Game.cs"}""")]
    [InlineData("host.rebuild_app", """{"appId":"main"}""")]
    [InlineData("host.rebuild_app", """{"appId":"main","executor":"single"}""")]
    [InlineData("host.continue_app", """{"appId":"play"}""")]
    public async Task AHostMethodHandsWhatTheEditorSendsToTheHost(string method, string parameters)
    {
        var seen = new List<string>();
        await HostRecordingInto(seen).CallAsync(method, JsonNode.Parse(parameters)!.AsObject());
        Assert.Equal([parameters], seen);
    }

    [Theory]
    [InlineData("host.set_input_focus", """{"appId":"play"}""", "window")]
    [InlineData("host.set_input_focus", """{"appId":null,"window":"main"}""", "window")]
    [InlineData("host.set_input_focus", """{"appId":null,"rect":{"x":0,"y":0,"width":1,"height":1}}""", "rect")]
    [InlineData("host.set_input_focus", """{"appId":"play","window":"main","rect":{"x":0,"y":0,"width":1}}""", "rect.height")]
    [InlineData("host.import_files", """{"paths":["/tmp/hero.glb"]}""", "folder")]
    [InlineData("host.import_files", """{"paths":["/tmp/hero.glb"],"destination":"assets"}""", "destination")]
    [InlineData("host.window", """{"appId":"main"}""", "appId")]
    [InlineData("host.window_control", """{"action":"minimize","window":"main"}""", "window")]
    [InlineData("host.window_control", """{"action":"start_resize","edge":"corner"}""", "edge")]
    [InlineData("host.open_code", """{"path":"src/Game.cs","line":3}""", "line")]
    [InlineData("host.rebuild_app", """{"appId":"main","executor":"fast"}""", "executor")]
    [InlineData("host.create_app", """{"appId":"play","mode":"play","executor":{"module":"a","export":"b"}}""", "executor")]
    public async Task AHostMethodRefusesAParamTheHostWouldNotRead(string method, string parameters, string path)
    {
        var seen = new List<string>();
        var refused = await Assert.ThrowsAsync<IcicleError>(() =>
            HostRecordingInto(seen).CallAsync(method, JsonNode.Parse(parameters)!.AsObject()));
        Assert.Equal(IcicleErrorCodes.InvalidParams, refused.Code);
        Assert.Contains($"\"{path}\"", refused.Message, StringComparison.Ordinal);
        Assert.Empty(seen);
    }

    [Fact]
    public void AHostMethodShowsTheValueAParamHasWhenItIsLeftOut()
    {
        Func<JsonFields, ValueTask<JsonNode?>> unused = static _ => default;
        var methods = HostMethods.Create(new HostHandlers { Apps = unused, Project = unused, RebuildApp = unused, Reveal = unused, PickFiles = unused })
            .ToDictionary(static m => m.Id, static m => new JsonFields([], m.ParamsSchema));
        Assert.True(methods["host.rebuild_app"].Bool("keepWorld"));
        Assert.Equal("project", methods["host.reveal"].String("root"));
        Assert.Equal((false, false), (methods["host.pick_files"].Bool("folder"), methods["host.pick_files"].Bool("multiple")));
    }

    private static ProtocolClient HostRecordingInto(List<string> seen)
    {
        ValueTask<JsonNode?> Take(JsonFields p)
        {
            seen.Add(new JsonObject(p.Names.Select(name => KeyValuePair.Create(name, p.Json(name)?.DeepClone()))).ToJsonString());
            return ValueTask.FromResult<JsonNode?>(null);
        }
        return new ProtocolClient(HostMethods.ServeHost(HostMethods.Create(new HostHandlers
        {
            Apps = Take,
            Project = Take,
            CreateApp = Take,
            RebuildApp = Take,
            ContinueApp = Take,
            Window = Take,
            WindowControl = Take,
            SetInputFocus = Take,
            ImportFiles = Take,
            OpenCode = Take,
        }), app: null));
    }

    [Fact]
    public async Task RunScriptParsesAllRealExampleScriptsSupportsMatchersAndRunsFrames()
    {
        var root = FindRepoRoot();
        var runFiles = Directory.GetFiles(Path.Combine(root, "Examples"), "*.run", SearchOption.AllDirectories);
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
        var client = new ProtocolClient(app.Inspection.CreateHandler());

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
        var client = new ProtocolClient(app.Inspection.CreateHandler());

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

    [Fact]
    public async Task ReadingMessagesTellsHowManyExpiredUnreadAndNeverGoesBack()
    {
        var ping = MessageDefinition.Define("test.Ping", ComponentSchema.Create(("count", FieldSchema.U32)));
        await using var app = CreateApp(extra: new PluginDefinition("test.msg", register: [ping]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        void Send(uint count) => app.World.Messages.Write(ping, new Dictionary<string, object?> { ["count"] = count });
        async Task<(uint[] Counts, long Cursor, long Dropped)> ReadAsync(long? since, int? limit = null)
        {
            var parameters = new JsonObject { ["message"] = "test.Ping" };
            if (since is { } from) parameters["since"] = from;
            if (limit is { } max) parameters["limit"] = max;
            var read = (await client.CallAsync("world.read_messages", parameters))!;
            return ([.. read["messages"]!.AsArray().Select(static m => m!["count"]!.GetValue<uint>())], read["cursor"]!.GetValue<long>(), read["dropped"]!.GetValue<long>());
        }

        for (var i = 0u; i < 3; i++) Send(i);
        Assert.Equal(([0u], 1, 0), await ReadAsync(null, limit: 1), ReadsAreEqual);
        Assert.Equal(([1u, 2u], 3, 0), await ReadAsync(1), ReadsAreEqual);
        Assert.Equal(([], 3, 0), await ReadAsync(9), ReadsAreEqual);

        while (app.World.Messages.Live(ping).First < 3) app.Step(0.01);
        Send(3);
        Assert.Equal(([3u], 4, 2), await ReadAsync(1), ReadsAreEqual);
        Assert.Equal(([3u], 4, 0), await ReadAsync(null), ReadsAreEqual);

        static bool ReadsAreEqual((uint[] Counts, long Cursor, long Dropped) a, (uint[] Counts, long Cursor, long Dropped) b) =>
            a.Counts.SequenceEqual(b.Counts) && a.Cursor == b.Cursor && a.Dropped == b.Dropped;
    }

    [Fact]
    public async Task WorldReadsCheckEveryParamAndPageToTheEnd()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        for (var i = 0; i < 3; i++) app.World.Spawn();

        var unknown = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.changes", new JsonObject { ["components"] = new JsonArray("game.Nope") }));
        Assert.Equal((IcicleErrorCodes.UnknownName, "components[0]"), (unknown.Code, unknown.Path));

        // Both are more than an int holds.
        var all = (await client.CallAsync("world.query", new JsonObject { ["cursor"] = 1, ["limit"] = 1L << 32 }))!.AsObject();
        Assert.Equal(2, all["entities"]!.AsArray().Count);
        Assert.False(all.ContainsKey("cursor"));
        var past = (await client.CallAsync("world.query", new JsonObject { ["cursor"] = 1L << 32 }))!.AsObject();
        Assert.Empty(past["entities"]!.AsArray());
        Assert.False(past.ContainsKey("cursor"));
    }
}
