using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.IO;
using Icicle.Mcp;

namespace Icicle.Cli.Tests;

public sealed class McpTests : IDisposable
{
    private readonly string _tempRoot;

    public McpTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-mcp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore best-effort cleanup errors.
        }
    }

    private string MakeDir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static PluginDefinition MakeProbePlugin()
    {
        var counter = ComponentDefinition.Define("game.Counter", ComponentSchema.Create(("n", FieldSchema.I32)));
        var tick = SystemDefinition.Define(
            "game.tick",
            ctx =>
            {
                foreach (var arch in ctx.World.Archetypes)
                {
                    if (!arch.Has(counter)) continue;
                    foreach (var chunk in arch.Chunks)
                    {
                        foreach (var e in chunk.Entities)
                        {
                            var cur = Convert.ToInt32(ctx.World.Get(e, counter)!["n"]!);
                            ctx.World.Insert(e, counter, new Dictionary<string, object?> { ["n"] = cur + 1 });
                        }
                    }
                }
            },
            paramsMap: new() { ["world"] = SystemParam.World() });

        return new PluginDefinition(
            "game.probe",
            register: [counter],
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [tick]));
    }

    private static PluginDefinition MakeFakeRenderPlugin()
    {
        var screenshot = InspectionMethodDefinition.DefineAsync(
            "render.screenshot",
            "Writes a solid 2x2 PNG.",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["path"] = new JsonObject { ["type"] = "string" },
                    ["view"] = new JsonObject { ["type"] = "string" },
                    ["window"] = new JsonObject { ["type"] = "string" },
                    ["messages"] = new JsonObject { ["type"] = "boolean" },
                    ["inline"] = new JsonObject { ["type"] = "string" },
                },
            },
            JsonSchemaValidator.OpenObjectSchema(),
            async (p, ctx) =>
            {
                var name = p["name"]?.GetValue<string>() ?? "frame-0";
                var relPath = p["path"]?.GetValue<string>() ?? $".icicle/out/{name}.png";
                var png = NativePng.Encode(new RgbaImage(2, 2, new byte[2 * 2 * 4]));
                if (ctx.App.Host.Files is not null)
                    await ctx.App.Host.Files.WriteAsync(relPath, png, ctx.Connection.CancellationToken);
                var result = new JsonObject
                {
                    ["name"] = name,
                    ["path"] = relPath,
                    ["width"] = 2,
                    ["height"] = 2,
                    ["preview"] = new JsonObject { ["base64"] = "cHJldmlldw==" },
                };
                if (p["window"] is not null) result["window"] = p["window"]!.DeepClone();
                if (p["messages"] is not null) result["messages"] = p["messages"]!.DeepClone();
                return result;
            },
            writeParams: ["path"]);

        var thumbnail = InspectionMethodDefinition.DefineAsync(
            "render.thumbnail",
            "Draws a 1x1 thumbnail PNG.",
            InspectionEffect.Read,
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["ref"] = new JsonObject { ["type"] = "string" },
                    ["size"] = new JsonObject { ["type"] = "integer" },
                    ["file"] = new JsonObject { ["type"] = "boolean" },
                    ["inline"] = new JsonObject { ["type"] = "string" },
                },
                ["required"] = JsonUtil.StringArray(["ref"]),
            },
            JsonSchemaValidator.OpenObjectSchema(),
            async (p, ctx) =>
            {
                var assetRef = p["ref"]!.GetValue<string>();
                var writeFile = p["file"]?.GetValue<bool>() ?? true;
                var result = new JsonObject
                {
                    ["ref"] = assetRef,
                    ["generation"] = 1,
                    ["width"] = 1,
                    ["height"] = 1,
                    ["preview"] = new JsonObject { ["base64"] = "dGh1bWI=" },
                };
                if (writeFile)
                {
                    var relPath = ".icicle/thumbnails/game.text/a.txt.png";
                    var png = NativePng.Encode(new RgbaImage(1, 1, new byte[4]));
                    if (ctx.App.Host.Files is not null)
                        await ctx.App.Host.Files.WriteAsync(relPath, png, ctx.Connection.CancellationToken);
                    result["path"] = relPath;
                }
                return result;
            });

        return new PluginDefinition("icicle.render_fake", register: [screenshot, thumbnail]);
    }

    private static AppLaunchInputs ProbeLaunch(string root) =>
        new()
        {
            GamePlugin = MakeProbePlugin(),
            ExtraPlugins = [PluginRef.From(MakeFakeRenderPlugin())],
            Root = root,
        };

    private static async Task<JsonObject> CallToolAsync(McpServer server, string name, JsonObject? arguments = null)
    {
        var parameters = new JsonObject { ["name"] = name };
        if (arguments is not null) parameters["arguments"] = arguments;
        var resp = await SendAsync(server, 1, "tools/call", parameters);
        Assert.Null(resp["error"]);
        return resp["result"]!.AsObject();
    }

    private static JsonNode? TextJsonOf(JsonObject toolResult)
    {
        var content = toolResult["content"]!.AsArray();
        var textItem = content.First(c => c!["type"]!.GetValue<string>() == "text")!.AsObject();
        return JsonNode.Parse(textItem["text"]!.GetValue<string>());
    }
    private static ProtocolClient EchoClient(Func<JsonObject, JsonNode?> handler) =>
        new((raw, _) =>
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var result = handler(req);
            var resp = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = req["id"]?.DeepClone(),
                ["result"] = result,
            };
            return Task.FromResult<string?>(JsonUtil.ToCompactJson(resp));
        });

    private static async Task<JsonObject> SendAsync(McpServer server, object? id, string method, JsonObject? parameters = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (id is int i) req["id"] = i;
        else if (id is string s) req["id"] = s;
        if (parameters is not null) req["params"] = parameters;

        var raw = await server.HandleMessageAsync(JsonUtil.ToCompactJson(req));
        Assert.NotNull(raw);
        return JsonNode.Parse(raw)!.AsObject();
    }

    [Theory]
    [InlineData("2025-03-26", "2025-03-26")]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("2099-01-01", "2025-03-26")]
    public async Task Initialize_NegotiatesProtocolVersionAndCapabilities(string requested, string expected)
    {
        var server = new McpServer(EchoClient(_ => new JsonObject()));
        var resp = await SendAsync(server, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = requested,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1.0.0" },
        });

        Assert.Equal("2.0", resp["jsonrpc"]!.GetValue<string>());
        Assert.Equal(1, resp["id"]!.GetValue<int>());
        var result = resp["result"]!.AsObject();
        Assert.Equal(expected, result["protocolVersion"]!.GetValue<string>());
        var caps = result["capabilities"]!.AsObject();
        Assert.Single(caps);
        Assert.IsType<JsonObject>(caps["tools"]);
        var info = result["serverInfo"]!.AsObject();
        Assert.Equal("icicle-engine", info["name"]!.GetValue<string>());
        Assert.Equal("1.2.0", info["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task NotificationsInitialized_ReturnsNoReply_AndPingReturnsEmptyObject()
    {
        var server = new McpServer(EchoClient(_ => new JsonObject()));
        var notif = await server.HandleMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        Assert.Null(notif);

        var ping = await SendAsync(server, "p1", "ping");
        Assert.Equal("p1", ping["id"]!.GetValue<string>());
        Assert.Empty(ping["result"]!.AsObject());
    }

    [Fact]
    public async Task ProtocolErrors_MalformedJsonInvalidRequestAndUnknownMethod()
    {
        var server = new McpServer(EchoClient(_ => new JsonObject()));

        var parseErr = JsonNode.Parse((await server.HandleMessageAsync("{broken"))!)!.AsObject();
        Assert.Equal(-32700, parseErr["error"]!["code"]!.GetValue<int>());
        Assert.Null(parseErr["id"]);

        var badReq = JsonNode.Parse((await server.HandleMessageAsync("{\"jsonrpc\":\"1.0\",\"id\":2,\"method\":\"ping\"}"))!)!.AsObject();
        Assert.Equal(-32600, badReq["error"]!["code"]!.GetValue<int>());

        var unknown = await SendAsync(server, 3, "resources/list");
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());

        var unknownTool = await SendAsync(server, 4, "tools/call", new JsonObject { ["name"] = "nope" });
        Assert.Equal(-32602, unknownTool["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ToolsList_IncludesSixToolsWithProjectAndFiveWithoutProject()
    {
        var withProject = new McpServer(EchoClient(_ => new JsonObject()), new McpServerOptions { Project = "demo" });
        var toolsWith = (await SendAsync(withProject, 1, "tools/list"))["result"]!["tools"]!.AsArray();
        Assert.Equal(
            ["icicle_apps", "icicle_discover", "icicle_call", "icicle_screenshot", "icicle_thumbnail", "icicle_run"],
            toolsWith.Select(t => t!["name"]!.GetValue<string>()).ToArray());

        var byName = toolsWith.ToDictionary(t => t!["name"]!.GetValue<string>(), t => t!.AsObject());
        Assert.True(byName["icicle_apps"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_apps"]["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(byName["icicle_discover"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_discover"]["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_call"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(byName["icicle_call"]["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(byName["icicle_screenshot"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_screenshot"]["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(byName["icicle_thumbnail"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_thumbnail"]["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.False(byName["icicle_run"]["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(byName["icicle_run"]["annotations"]!["destructiveHint"]!.GetValue<bool>());

        Assert.False(byName["icicle_screenshot"]["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
        Assert.False(byName["icicle_thumbnail"]["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
        Assert.False(byName["icicle_thumbnail"]["inputSchema"]!["properties"]!["file"]!["const"]!.GetValue<bool>());
        Assert.Equal(
            ["object", "string"],
            byName["icicle_run"]["inputSchema"]!["properties"]!["script"]!["type"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var withoutProject = new McpServer(EchoClient(_ => new JsonObject()));
        var toolsWithout = (await SendAsync(withoutProject, 2, "tools/list"))["result"]!["tools"]!.AsArray();
        Assert.Equal(
            ["icicle_apps", "icicle_discover", "icicle_call", "icicle_screenshot", "icicle_thumbnail"],
            toolsWithout.Select(t => t!["name"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task ReadOnlyServerCachesRpcDiscoverUntilInvalidatedAndDispatchesReadsConcurrently()
    {
        var discoverCalls = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastWhileSlowBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ProtocolSend send = async (raw, ct) =>
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var id = req["id"]!.DeepClone();
            var method = req["method"]!.GetValue<string>();
            JsonNode result;
            if (method == "rpc.discover")
            {
                Interlocked.Increment(ref discoverCalls);
                result = new JsonObject
                {
                    ["methods"] = new JsonArray
                    {
                        (JsonNode?)new JsonObject { ["name"] = "demo.slow", ["x-icicle-effect"] = "read" },
                        (JsonNode?)new JsonObject { ["name"] = "demo.fast", ["x-icicle-effect"] = "read" },
                        (JsonNode?)new JsonObject { ["name"] = "demo.write", ["x-icicle-effect"] = "write" },
                    },
                };
            }
            else if (method == "demo.slow")
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
                result = new JsonObject { ["ok"] = "slow" };
            }
            else
            {
                if (method == "demo.fast" && firstEntered.Task.IsCompleted)
                    fastWhileSlowBlocked.TrySetResult();
                result = new JsonObject { ["ok"] = method };
            }
            return JsonUtil.ToCompactJson(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
        };

        // The calls below reach the App named play, so its methods decide what may run at the same time.
        var main = EchoClient(static _ => new JsonObject { ["methods"] = new JsonArray() });
        var server = new McpServer(main, new McpServerOptions { ReadOnly = true, ConnectApp = _ => new ProtocolClient(send) });
        await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"icicle_call","arguments":{"appId":"play","method":"demo.fast"}}}""");
        await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"icicle_call","arguments":{"appId":"play","method":"demo.fast"}}}""");
        Assert.Equal(1, Volatile.Read(ref discoverCalls));

        server.InvalidateDiscoverCache();
        await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"icicle_call","arguments":{"appId":"play","method":"demo.fast"}}}""");
        Assert.Equal(2, Volatile.Read(ref discoverCalls));

        // Concurrent read-only stdio dispatch: demo.fast completes while demo.slow is blocked.
        var ndjson = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"icicle_call","arguments":{"appId":"play","method":"demo.slow"}}}""",
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"icicle_call","arguments":{"appId":"play","method":"demo.fast"}}}""",
        ]);
        using var reader = new StringReader(ndjson);
        var sb = new StringBuilder();
        using var writer = new StringWriter(sb);
        var runTask = server.RunStdioAsync(reader, writer);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fastWhileSlowBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseFirst.TrySetResult();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        var ids = sb.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static l => JsonNode.Parse(l)!["id"]!.GetValue<int>())
            .ToArray();
        Assert.Equal(2, ids.Length);
        Assert.Contains(10, ids);
        Assert.Contains(11, ids);
    }

    private sealed class CompletingReader(TaskCompletionSource<string?> response) : StringReader(
        """
        {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"icicle_apps","arguments":{}}}
        {"jsonrpc":"2.0","method":"notifications/initialized"}
        """)
    {
        private int _reads;

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (++_reads == 2)
                response.SetResult("""{"jsonrpc":"2.0","id":1,"result":{"apps":[]}}""");
            return base.ReadLineAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task RunStdioAsyncReportsACompletedConcurrentWriteFailure()
    {
        var response = new TaskCompletionSource<string?>();
        var server = new McpServer(new ProtocolClient((_, _) => response.Task));
        using var input = new CompletingReader(response);
        using var output = new StringWriter();
        output.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Task.Run(() => server.RunStdioAsync(input, output)));
    }

    [Fact]
    public async Task RunStdioAsync_HandlesNdjsonLinesAndSkipsNotificationsAndBlankLines()
    {
        var server = new McpServer(EchoClient(_ => new JsonObject()));
        var ndjson = string.Join("\n",
        [
            "",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "   ",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}",
            "",
        ]);
        using var reader = new StringReader(ndjson);
        var sb = new StringBuilder();
        using var writer = new StringWriter(sb);

        await server.RunStdioAsync(reader, writer);

        var lines = sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(1, JsonNode.Parse(lines[0])!["id"]!.GetValue<int>());
        Assert.Equal(2, JsonNode.Parse(lines[1])!["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task Discover_ListsSummaryWithEffectsAndDescribesSingleMethodOrErrors()
    {
        var root = MakeDir("discover");
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = ProbeLaunch(root),
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var server = new McpServer(new ProtocolClient(serving.Send), new McpServerOptions { Root = root });

        var listRes = await CallToolAsync(server, "icicle_discover", new JsonObject());
        Assert.Null(listRes["isError"]);
        var list = TextJsonOf(listRes)!.AsArray();
        var byName = list.ToDictionary(m => m!["name"]!.GetValue<string>(), m => m!.AsObject());

        Assert.Equal("control", byName["app.step"]["effect"]!.GetValue<string>());
        Assert.False(byName["app.step"].ContainsKey("writeParams"));
        Assert.Equal("write", byName["world.spawn_entity"]["effect"]!.GetValue<string>());
        Assert.Equal("read", byName["render.screenshot"]["effect"]!.GetValue<string>());
        Assert.Equal(["path"], byName["render.screenshot"]["writeParams"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var detailRes = await CallToolAsync(server, "icicle_discover", new JsonObject { ["method"] = "world.get_components" });
        var detail = TextJsonOf(detailRes)!.AsObject();
        Assert.Equal("world.get_components", detail["name"]!.GetValue<string>());
        Assert.Equal("read", detail["x-icicle-effect"]!.GetValue<string>());
        Assert.Contains(detail["params"]!.AsArray(), p => p!["name"]!.GetValue<string>() == "entity" && p["required"]!.GetValue<bool>());

        var missing = await CallToolAsync(server, "icicle_discover", new JsonObject { ["method"] = "world.nope" });
        Assert.True(missing["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.MethodNotFound, TextJsonOf(missing)!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task Call_Apps_AndInProcessAppIdRouting_IsolateEntitiesAcrossApps()
    {
        var root = MakeDir("multi-app");
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = ProbeLaunch(root),
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var server = new McpServer(
            new ProtocolClient(serving.Send),
            new McpServerOptions
            {
                Root = root,
                ConnectApp = id => new ProtocolClient(serving.Connect(id)),
            });

        var appsBefore = TextJsonOf(await CallToolAsync(server, "icicle_apps"))!.AsArray();
        Assert.Single(appsBefore);
        Assert.Equal("main", appsBefore[0]!["appId"]!.GetValue<string>());

        var created = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["method"] = "host.create_app",
            ["params"] = new JsonObject { ["appId"] = "play", ["mode"] = "play", ["paused"] = true },
        });
        Assert.Null(created["isError"]);

        var appsAfter = TextJsonOf(await CallToolAsync(server, "icicle_apps"))!.AsArray();
        Assert.Equal(["main", "play"], appsAfter.Select(a => a!["appId"]!.GetValue<string>()).ToArray());

        var spawn = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["appId"] = "play",
            ["method"] = "world.spawn_entity",
            ["params"] = new JsonObject
            {
                ["sceneId"] = "probe",
                ["components"] = new JsonObject { ["game.Counter"] = new JsonObject { ["n"] = 5 } },
            },
        });
        Assert.Null(spawn["isError"]);
        Assert.NotNull(TextJsonOf(spawn)!["entity"]);

        await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["appId"] = "play",
            ["method"] = "app.step",
            ["params"] = new JsonObject { ["frames"] = 2 },
        });

        var playRead = TextJsonOf(await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["appId"] = "play",
            ["method"] = "world.get_components",
            ["params"] = new JsonObject { ["entity"] = "probe" },
        }))!.AsObject();
        Assert.Equal(7, playRead["components"]!["game.Counter"]!["n"]!.GetValue<int>());

        var mainQuery = TextJsonOf(await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["appId"] = "main",
            ["method"] = "world.query",
            ["params"] = new JsonObject { ["with"] = JsonUtil.StringArray(["game.Counter"]) },
        }))!.AsObject();
        Assert.Equal(0, mainQuery["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task ScreenshotLinkOfAGameModuleNamesTheFileInItsFolder()
    {
        var dir = MakeDir("module");
        var gameFile = Path.Combine(dir, "Shot.cs");
        await File.WriteAllTextAsync(gameFile, "public static class Shot {}\n");

        var session = await StartPipeSessionAsync(new McpOptions
        {
            Project = gameFile,
            App = new AppLaunchInputs { GamePlugin = new PluginDefinition("game.shot", requires: [MakeFakeRenderPlugin()]) },
        });
        await using (session.Handle)
        {
            var shot = await session.CallToolAsync("icicle_screenshot", new JsonObject { ["name"] = "probe" });
            Assert.Null(shot["isError"]);
            var shotFile = Path.Combine(dir, ".icicle/out/probe.png");
            Assert.True(File.Exists(shotFile));
            Assert.Equal(new Uri(shotFile).AbsoluteUri, shot["content"]![1]!["uri"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ScreenshotAndThumbnail_ReturnImageOptionalResourceLinkAndStructuredContentWithoutPreview()
    {
        var root = MakeDir("images");
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = ProbeLaunch(root),
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var server = new McpServer(new ProtocolClient(serving.Send), new McpServerOptions { Root = root });

        var shot = await CallToolAsync(server, "icicle_screenshot", new JsonObject
        {
            ["name"] = "probe",
            ["window"] = "main",
            ["messages"] = false,
        });
        Assert.Null(shot["isError"]);
        var shotFile = Path.Combine(root, ".icicle/out/probe.png");
        Assert.True(File.Exists(shotFile));
        var shotContent = shot["content"]!.AsArray();
        Assert.Equal(["image", "resource_link", "text"], shotContent.Select(c => c!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("image/png", shotContent[0]!["mimeType"]!.GetValue<string>());
        Assert.Equal("cHJldmlldw==", shotContent[0]!["data"]!.GetValue<string>());
        Assert.Equal(new Uri(shotFile).AbsoluteUri, shotContent[1]!["uri"]!.GetValue<string>());
        Assert.Equal("probe.png", shotContent[1]!["name"]!.GetValue<string>());
        Assert.Equal("image/png", shotContent[1]!["mimeType"]!.GetValue<string>());
        var shotStruct = shot["structuredContent"]!.AsObject();
        Assert.False(shotStruct.ContainsKey("preview"));
        Assert.Equal("probe", shotStruct["name"]!.GetValue<string>());
        Assert.Equal("main", shotStruct["window"]!.GetValue<string>());
        Assert.False(shotStruct["messages"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(TextJsonOf(shot), shotStruct));

        var thumb = await CallToolAsync(server, "icicle_thumbnail", new JsonObject
        {
            ["ref"] = "game.text:a.txt",
            ["size"] = 32,
        });
        var thumbFile = Path.Combine(root, ".icicle/thumbnails/game.text/a.txt.png");
        Assert.True(File.Exists(thumbFile));
        Assert.Equal(["image", "resource_link", "text"], thumb["content"]!.AsArray().Select(c => c!["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("dGh1bWI=", thumb["content"]![0]!["data"]!.GetValue<string>());
        Assert.Equal(new Uri(thumbFile).AbsoluteUri, thumb["content"]![1]!["uri"]!.GetValue<string>());

        var thumbNoFile = await CallToolAsync(server, "icicle_thumbnail", new JsonObject
        {
            ["ref"] = "game.text:a.txt",
            ["file"] = false,
        });
        Assert.Null(thumbNoFile["isError"]);
        Assert.Equal(["image", "text"], thumbNoFile["content"]!.AsArray().Select(c => c!["type"]!.GetValue<string>()).ToArray());
        Assert.False(thumbNoFile["structuredContent"]!.AsObject().ContainsKey("path"));
    }

    [Fact]
    public async Task Call_SurfacesTransportErrorsAndMissingConnectAppAsIsError()
    {
        var broken = new ProtocolClient((_, _) =>
            Task.FromException<string?>(new IcicleError(IcicleErrorCodes.Disconnected, "Lost http://127.0.0.1:9999/__icicle/rpc.")));
        var server = new McpServer(broken);

        var res = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "app.info" });
        Assert.True(res["isError"]!.GetValue<bool>());
        var err = TextJsonOf(res)!.AsObject();
        Assert.Equal(IcicleErrorCodes.Disconnected, err["kind"]!.GetValue<string>());
        Assert.Contains("127.0.0.1:9999", err["message"]!.GetValue<string>(), StringComparison.Ordinal);

        var noRoute = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "app.info", ["appId"] = "editor" });
        Assert.True(noRoute["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.InvalidInput, TextJsonOf(noRoute)!["kind"]!.GetValue<string>());

        var extraProp = await CallToolAsync(server, "icicle_screenshot", new JsonObject { ["path"] = "escape.png" });
        Assert.True(extraProp["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.InvalidParams, TextJsonOf(extraProp)!["kind"]!.GetValue<string>());
    }

    private string CreateProbeCsProject(string folderName, string? startSceneToml = null, string? checksRunToml = null)
    {
        const string gameSource = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json.Nodes;
            using Icicle.Core;

            public sealed class Game : IPlugin
            {
                private static readonly ComponentDefinition Counter =
                    ComponentDefinition.Define("game.Counter", ComponentSchema.Create(("n", FieldSchema.I32)));

                public string Name => "game.probe";

                public void Build(IAppBuilder app, JsonObject config)
                {
                    app.Add(ComponentDefinition.Kind, Counter);
                    var tick = SystemDefinition.Define(
                        "game.tick",
                        ctx =>
                        {
                            foreach (var arch in ctx.World.Archetypes)
                            {
                                if (!arch.Has(Counter)) continue;
                                foreach (var chunk in arch.Chunks)
                                {
                                    foreach (var e in chunk.Entities)
                                    {
                                        var cur = Convert.ToInt32(ctx.World.Get(e, Counter)!["n"]!);
                                        ctx.World.Insert(e, Counter, new Dictionary<string, object?> { ["n"] = cur + 1 });
                                    }
                                }
                            }
                        },
                        paramsMap: new() { ["world"] = SystemParam.World() });
                    app.AddSystems(CoreSchedules.Update, [tick]);
                }
            }
            """;

        var dir = MakeDir(folderName);
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        var startLine = startSceneToml is null ? string.Empty : "startScene = \"icicle.scene:assets/main.scene\"\n";
        File.WriteAllText(
            Path.Combine(dir, "project.icicle"),
            $"format = \"icicle.project@2\"\ngame = \"icicle.script:src/Game.cs\"\nassets = \"assets\"\ncode = \"src\"\n{startLine}\n[settings]\nstorageId = \"0123456789abcdef0123456789abcdef\"\n");
        File.WriteAllText(Path.Combine(dir, "src", "Game.cs"), gameSource);
        if (startSceneToml is not null)
            File.WriteAllText(Path.Combine(dir, "assets", "main.scene"), startSceneToml);
        if (checksRunToml is not null)
            File.WriteAllText(Path.Combine(dir, "checks.run"), checksRunToml);
        return dir;
    }

    [Theory]
    [InlineData("auto", "editor", "auto/editor")]
    [InlineData("auto/main", "play", "auto/play")]
    [InlineData("http://127.0.0.1:15710/__icicle/rpc", "editor", "http://127.0.0.1:15710/__icicle/rpc/editor")]
    [InlineData("http://127.0.0.1:15710/__icicle/rpc/main", "play", "http://127.0.0.1:15710/__icicle/rpc/play")]
    [InlineData("http://127.0.0.1:9000/custom/", "play", "http://127.0.0.1:9000/custom/play")]
    public void AppEndpointUrl_RoutesAcrossApps(string url, string appId, string expected)
    {
        Assert.Equal(expected, McpServer.AppEndpointUrl(url, appId));
    }

    [Fact]
    public async Task Run_ExecutesTomlFileAndInlineScriptInFreshAppWithoutMutatingLiveApp()
    {
        const string checksToml = """
            format = "icicle.run@1"

            [[steps]]
            frame = 0
            call = "world.spawn_entity"
            [steps.params]
            sceneId = "probe"
            [steps.params.components."game.Counter"]
            n = 5

            [[steps]]
            frame = 2
            call = "world.get_components"
            [steps.params]
            entity = "probe"
            [steps.expect.components."game.Counter"]
            n = 7
            """;
        var projDir = CreateProbeCsProject("run-proj", checksRunToml: checksToml);
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var server = new McpServer(new ProtocolClient(serving.Send), new McpServerOptions
        {
            Project = projDir,
            Root = projDir,
        });

        var fileRun = await CallToolAsync(server, "icicle_run", new JsonObject
        {
            ["script"] = "checks.run",
            ["seed"] = 3,
        });
        Assert.Null(fileRun["isError"]);
        var sc = fileRun["structuredContent"]!.AsObject();
        Assert.True(sc["ok"]!.GetValue<bool>());
        Assert.Equal(0, sc["exitCode"]!.GetValue<int>());
        Assert.Equal(3u, sc["seed"]!.GetValue<uint>());
        Assert.Equal(2, sc["frames"]!.GetValue<int>());
        Assert.Matches("^[0-9a-f]{16}$", sc["worldHash"]!.GetValue<string>());
        Assert.Single(sc["expects"]!.AsArray());
        Assert.True(sc["expects"]![0]!["ok"]!.GetValue<bool>());
        Assert.Empty(sc["errors"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(TextJsonOf(fileRun), sc));

        // Live App remains untouched.
        var liveQuery = TextJsonOf(await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["method"] = "world.query",
            ["params"] = new JsonObject { ["with"] = JsonUtil.StringArray(["game.Counter"]) },
        }))!.AsObject();
        Assert.Equal(0, liveQuery["total"]!.GetValue<int>());

        // Inline script with dt and non-positive dt validation.
        var inlineRun = await CallToolAsync(server, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject
            {
                ["format"] = "icicle.run@1",
                ["steps"] = new JsonArray((JsonNode?)new JsonObject { ["frame"] = 0, ["call"] = "app.info" }),
            },
            ["dt"] = 0.05,
            ["mode"] = "edit",
        });
        Assert.Null(inlineRun["isError"]);
        Assert.Equal(0.05, inlineRun["structuredContent"]!["dt"]!.GetValue<double>(), 6);

        var badDt = await CallToolAsync(server, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject { ["format"] = "icicle.run@1", ["steps"] = new JsonArray() },
            ["dt"] = 0,
        });
        Assert.True(badDt["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.InvalidParams, TextJsonOf(badDt)!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReadOnlySessionJudgesACallByTheMethodsTheAppHasNow()
    {
        var instance = "first";
        var methods = new Dictionary<string, string> { ["demo.peek"] = "read", ["demo.turns"] = "read" };
        var reached = new List<string>();
        var server = new McpServer(
            EchoClient(req =>
            {
                var method = req["method"]!.GetValue<string>();
                if (method == "app.info")
                    return new JsonObject { ["instance"] = instance };
                if (method == "rpc.discover")
                {
                    return new JsonObject
                    {
                        ["methods"] = new JsonArray([.. methods.Select(static m => (JsonNode?)new JsonObject { ["name"] = m.Key, ["x-icicle-effect"] = m.Value })]),
                    };
                }
                reached.Add(method);
                return new JsonObject();
            }),
            new McpServerOptions { ReadOnly = true });
        async Task<string?> RefusalAsync(string method)
        {
            var result = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = method });
            return result["isError"] is null ? null : TextJsonOf(result)!["kind"]!.GetValue<string>();
        }

        Assert.Null(await RefusalAsync("demo.turns"));
        Assert.Equal(IcicleErrorCodes.MethodNotFound, await RefusalAsync("demo.added"));

        // A method the cached list lacks is looked up again, whatever its effect turns out to be.
        methods["demo.added"] = "write";
        Assert.Equal(IcicleErrorCodes.Forbidden, await RefusalAsync("demo.added"));
        methods["demo.later"] = "read";
        Assert.Null(await RefusalAsync("demo.later"));

        // A rebuilt App is another instance, and its methods are asked for anew.
        instance = "second";
        methods["demo.turns"] = "write";
        Assert.Equal(IcicleErrorCodes.Forbidden, await RefusalAsync("demo.turns"));
        Assert.Null(await RefusalAsync("demo.peek"));
        Assert.Equal(["demo.turns", "demo.later", "demo.peek"], reached);
    }

    [Fact]
    public async Task ReadOnly_BlocksWritesControlWriteParamsAndRunStepsLocally()
    {
        var projDir = CreateProbeCsProject("ro-proj");
        // Intentionally writable App to prove McpServer blocks mutations itself before reaching the App.
        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = ProbeLaunch(projDir),
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var server = new McpServer(new ProtocolClient(serving.Send), new McpServerOptions
        {
            Project = projDir,
            Root = projDir,
            ReadOnly = true,
            ConnectApp = id => new ProtocolClient(serving.Connect(id)),
        });

        var tools = (await SendAsync(server, 1, "tools/list"))["result"]!["tools"]!.AsArray();
        Assert.All(tools, t =>
        {
            Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
            Assert.False(t["annotations"]!["destructiveHint"]!.GetValue<bool>());
        });

        // Write method rejected.
        var spawn = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["method"] = "world.spawn_entity",
            ["params"] = new JsonObject { ["components"] = new JsonObject() },
        });
        Assert.True(spawn["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(spawn)!["kind"]!.GetValue<string>());

        // Control method rejected.
        var step = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "app.step" });
        Assert.True(step["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(step)!["kind"]!.GetValue<string>());

        // Read methods with writeParams rejected when write param is supplied, allowed without it.
        var saveToFile = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["method"] = "scene.save",
            ["params"] = new JsonObject { ["path"] = "readonly.scene" },
        });
        Assert.True(saveToFile["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(saveToFile)!["kind"]!.GetValue<string>());

        var shotToPath = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["method"] = "render.screenshot",
            ["params"] = new JsonObject { ["path"] = "readonly.png" },
        });
        Assert.True(shotToPath["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(shotToPath)!["kind"]!.GetValue<string>());

        // Plain read methods & icicle_screenshot tool (no path param) succeed.
        Assert.Null((await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "scene.save" }))["isError"]);
        Assert.Null((await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "app.info" }))["isError"]);
        var shot = await CallToolAsync(server, "icicle_screenshot", new JsonObject { ["name"] = "readonly" });
        Assert.Null(shot["isError"]);
        Assert.Equal(".icicle/out/readonly.png", shot["structuredContent"]!["path"]!.GetValue<string>());

        // An unknown method is refused with the names it may have meant.
        var unknown = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "app.inf" });
        Assert.True(unknown["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.MethodNotFound, TextJsonOf(unknown)!["kind"]!.GetValue<string>());
        Assert.Contains("app.info", TextJsonOf(unknown)!["candidates"]!.AsArray().Select(static c => c!.GetValue<string>()));

        // Targeted appId also enforces read-only.
        var targetedWrite = await CallToolAsync(server, "icicle_call", new JsonObject
        {
            ["appId"] = "main",
            ["method"] = "app.step",
        });
        Assert.True(targetedWrite["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(targetedWrite)!["kind"]!.GetValue<string>());

        // icicle_run enforces readOnly natively inside HeadlessRunner even when remote discover only lists editor methods.
        var editorOnly = EchoClient(req =>
            req["method"]!.GetValue<string>() == "rpc.discover"
                ? new JsonObject { ["methods"] = new JsonArray((JsonNode?)new JsonObject { ["name"] = "editor.state", ["x-icicle-effect"] = "read" }) }
                : new JsonObject());
        var roServer = new McpServer(editorOnly, new McpServerOptions { Project = projDir, Root = projDir, ReadOnly = true });

        var runWrite = await CallToolAsync(roServer, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject
            {
                ["format"] = "icicle.run@1",
                ["steps"] = new JsonArray((JsonNode?)new JsonObject
                {
                    ["frame"] = 0,
                    ["call"] = "world.spawn_entity",
                    ["params"] = new JsonObject { ["components"] = new JsonObject() },
                }),
            },
        });
        Assert.True(runWrite["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(runWrite)!["kind"]!.GetValue<string>());

        var runSave = await CallToolAsync(roServer, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject
            {
                ["format"] = "icicle.run@1",
                ["steps"] = new JsonArray((JsonNode?)new JsonObject
                {
                    ["frame"] = 0,
                    ["call"] = "scene.save",
                    ["params"] = new JsonObject { ["path"] = "blocked.scene" },
                }),
            },
        });
        Assert.True(runSave["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(runSave)!["kind"]!.GetValue<string>());

        var runRead = await CallToolAsync(roServer, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject
            {
                ["format"] = "icicle.run@1",
                ["steps"] = new JsonArray((JsonNode?)new JsonObject
                {
                    ["frame"] = 1,
                    ["call"] = "world.hash",
                    ["params"] = new JsonObject(),
                }),
            },
        });
        Assert.Null(runRead["isError"]);
        Assert.True(runRead["structuredContent"]!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ServeAsync_HttpAutoAndAutoAppIdRouting_PinDetectsRebuild_AndTimeout()
    {
        var projDir = CreateProbeCsProject("http-mcp");
        HttpServing? httpServer = null;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            Editor = _ => new PluginDefinition("test.editor"),
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            OnAppsChanged = () => httpServer?.AppsChanged(),
        });
        // The host runs no frames, so requests may start on the calling thread.
        httpServer = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0), static send => send);
        await using var _ = httpServer;

        var mainInst = host.Apps().Single(a => a.AppId == "main").Instance;
        var editorInst = host.Apps().Single(a => a.AppId == "editor").Instance;

        // 1. --url auto --read-only pins to main (game App, NOT editor), routes appId="editor", and fails on rebuild.
        var session = await StartPipeSessionAsync(new McpOptions
        {
            Url = "auto",
            Project = projDir,
            ReadOnly = true,
        });
        await using (session.Handle)
        {
            var mainInfo = await session.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info" });
            Assert.Null(mainInfo["isError"]);
            Assert.Equal(mainInst, TextJsonOf(mainInfo)!["instance"]!.GetValue<string>());

            var edInfo = await session.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info", ["appId"] = "editor" });
            Assert.Null(edInfo["isError"]);
            Assert.Equal(editorInst, TextJsonOf(edInfo)!["instance"]!.GetValue<string>());

            var refused = await session.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.step" });
            Assert.True(refused["isError"]!.GetValue<bool>());
            Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(refused)!["kind"]!.GetValue<string>());

            // Rebuilding main invalidates the pinned client -> icicle.disconnected.
            await host.RebuildAsync("main");
            var afterRebuild = await session.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info" });
            Assert.True(afterRebuild["isError"]!.GetValue<bool>());
            Assert.Equal(IcicleErrorCodes.Disconnected, TextJsonOf(afterRebuild)!["kind"]!.GetValue<string>());
        }

        // 2. --url auto/editor connects directly to editor, and appId="main" reaches the rebuilt main.
        var rebuiltMainInst = host.Apps().Single(a => a.AppId == "main").Instance;
        Assert.NotEqual(mainInst, rebuiltMainInst);
        var editorSession = await StartPipeSessionAsync(new McpOptions
        {
            Url = "auto/editor",
            Project = projDir,
        });
        await using (editorSession.Handle)
        {
            var directEditor = await editorSession.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info" });
            Assert.Equal(editorInst, TextJsonOf(directEditor)!["instance"]!.GetValue<string>());

            var routedMain = await editorSession.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info", ["appId"] = "main" });
            Assert.Equal(rebuiltMainInst, TextJsonOf(routedMain)!["instance"]!.GetValue<string>());
        }

        // 3. In-process ServeAsync closes its App when input reaches EOF.
        var inProc = await StartPipeSessionAsync(new McpOptions { Project = projDir });
        var info = await inProc.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info" });
        Assert.True(TextJsonOf(info)!["paused"]!.GetValue<bool>());
        inProc.CompleteInput();
        await inProc.Handle.Closed.WaitAsync(TimeSpan.FromSeconds(5));

        // 4. Timeout over a stuck loopback socket yields icicle.timeout.
        using var stuck = new TcpListener(IPAddress.Loopback, 0);
        stuck.Start();
        var stuckPort = ((IPEndPoint)stuck.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource();
        var accepted = new List<TcpClient>();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!acceptCts.IsCancellationRequested)
                    accepted.Add(await stuck.AcceptTcpClientAsync(acceptCts.Token));
            }
            catch { /* Shutdown. */ }
        });
        try
        {
            var timeoutSession = await StartPipeSessionAsync(new McpOptions
            {
                Url = $"http://127.0.0.1:{stuckPort}/__icicle/rpc",
                Timeout = TimeSpan.FromMilliseconds(100),
            });
            await using (timeoutSession.Handle)
            {
                var timedOut = await timeoutSession.CallToolAsync("icicle_call", new JsonObject { ["method"] = "app.info" });
                Assert.True(timedOut["isError"]!.GetValue<bool>());
                Assert.Equal(IcicleErrorCodes.Timeout, TextJsonOf(timedOut)!["kind"]!.GetValue<string>());
            }
        }
        finally
        {
            await acceptCts.CancelAsync();
            stuck.Stop();
            foreach (var c in accepted) c.Dispose();
            await acceptLoop;
        }
    }

    [Fact]
    public async Task ServeAsync_ThrowsInvalidInputWithoutProjectOrUrl()
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => McpServer.ServeAsync(new McpOptions()));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Fact]
    public async Task Cli_HelpPrintsUsageAndExitsZero()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await McpCli.RunAsync(["--help"], TextReader.Null, stdout, stderr);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr.ToString());
        var text = stdout.ToString();
        Assert.Contains("Usage: icicle mcp <projectDir | Game.cs> [flags]", text, StringComparison.Ordinal);
        foreach (var flag in new[] { "--url", "--read-only", "--timeout", "--mode", "--without", "--config", "--scene", "--assets", "--seed", "--executor", "--threads", "--adapter" })
            Assert.Contains(flag, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_ParseArgs_ParsesItsOwnFlagsBesideTheAppFlags()
    {
        var opts = McpCli.ParseArgs(
        [
            "my-proj",
            "--url=auto/editor",
            "--read-only",
            "--timeout", "2500",
            "--mode", "edit",
            "--config", "game.a={\"k\":1}",
            "--config=game.b={\"flag\":true}",
        ]);

        Assert.Equal("my-proj", opts.Project);
        Assert.Equal("auto/editor", opts.Url);
        Assert.True(opts.ReadOnly);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), opts.Timeout);
        Assert.Equal("my-proj", opts.App!.GamePath);
        Assert.Equal(AppMode.Edit, opts.App.Mode);
        Assert.Equal(["game.a", "game.b"], opts.App.Configure!.Keys.Order(StringComparer.Ordinal));

        // --url alone without project or startFlags is valid.
        var urlOnly = McpCli.ParseArgs(["--url", "http://127.0.0.1:15710/__icicle/rpc", "--read-only"]);
        Assert.Null(urlOnly.Project);
        Assert.True(urlOnly.ReadOnly);
    }

    [Theory]
    [InlineData(new string[0], "Name the Project")]
    [InlineData(new[] { "a", "b" }, "Unexpected arguments")]
    [InlineData(new[] { "--url", "auto", "--seed", "1" }, "App flags need the Project")]
    [InlineData(new[] { "--url", "auto", "--mode", "edit" }, "App flags need the Project")]
    [InlineData(new[] { "--url", "auto", "--without", "p" }, "App flags need the Project")]
    [InlineData(new[] { "--url" }, "missing")]
    [InlineData(new[] { "proj", "--bogus" }, "Unknown option")]
    [InlineData(new[] { "proj", "--read-only=true" }, "does not take a value")]
    [InlineData(new[] { "proj", "--timeout", "-1" }, "--timeout must be a whole number")]
    [InlineData(new[] { "proj", "--timeout", "abc" }, "--timeout must be a whole number")]
    [InlineData(new[] { "proj", "--mode", "fast" }, "--mode must be one of edit, play")]
    [InlineData(new[] { "proj", "--config", "noequals" }, "--config takes")]
    [InlineData(new[] { "proj", "--config", "p=[1,2]" }, "--config takes")]
    [InlineData(new[] { "proj", "--config", "={\"a\":1}" }, "--config takes")]
    [InlineData(new[] { "proj", "--seed", "-5" }, "--seed must be a whole number")]
    [InlineData(new[] { "proj", "--executor", "bogus" }, "--executor must be")]
    [InlineData(new[] { "proj", "--executor", "#only" }, "--executor must be")]
    [InlineData(new[] { "proj", "--executor", "a#b#c" }, "--executor must be")]
    [InlineData(new[] { "proj", "--threads", "0" }, "--threads must be at least 1")]
    [InlineData(new[] { "proj", "--adapter", "metal" }, "--adapter must be one of software, hardware")]
    public async Task Cli_InvalidArgumentsWriteUsageToStderrAndExitTwo(string[] args, string expectedFragment)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await McpCli.RunAsync(args, TextReader.Null, stdout, stderr);

        Assert.Equal(2, code);
        Assert.Equal(string.Empty, stdout.ToString());
        var err = stderr.ToString();
        Assert.Contains(expectedFragment, err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Usage: icicle mcp", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_RunAsync_StdioSmoke_ForwardsModeSeedSceneAndUrlAutoReadOnly()
    {
        const string probeScene = """
            format = "icicle.scene@1"

            [components]
            "game.Counter" = 1

            [[entities]]
            id = "from-scene"
            [entities.components."game.Counter"]
            n = 3
            """;
        var projDir = CreateProbeCsProject("cli-smoke");
        File.WriteAllText(Path.Combine(projDir, "assets", "probe.scene"), probeScene);

        var ndjson = string.Join("\n",
        [
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"icicle_call\",\"arguments\":{\"method\":\"app.info\"}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"icicle_call\",\"arguments\":{\"method\":\"world.get_components\",\"params\":{\"entity\":\"from-scene\"}}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"icicle_run\",\"arguments\":{\"script\":{\"format\":\"icicle.run@1\",\"steps\":[{\"frame\":0,\"call\":\"app.info\",\"expect\":{\"seed\":9}}]}}}}",
        ]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await McpCli.RunAsync(
            [projDir, "--mode", "edit", "--seed", "9", "--scene", "assets/probe.scene"],
            new StringReader(ndjson),
            stdout,
            stderr);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr.ToString());
        var replies = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToArray();
        Assert.Equal(4, replies.Length);

        var appInfo = TextJsonOf(replies[1]["result"]!.AsObject())!.AsObject();
        Assert.Equal("edit", appInfo["mode"]!.GetValue<string>());
        Assert.Equal(9u, appInfo["seed"]!.GetValue<uint>());

        var comp = TextJsonOf(replies[2]["result"]!.AsObject())!.AsObject();
        Assert.Equal(3, comp["components"]!["game.Counter"]!["n"]!.GetValue<int>());

        var runSc = replies[3]["result"]!["structuredContent"]!.AsObject();
        Assert.True(runSc["ok"]!.GetValue<bool>());
        Assert.Equal(9u, runSc["seed"]!.GetValue<uint>());

        // --url auto --read-only over HTTP via `icicle mcp` through CliApp.
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        // The host runs no frames, so requests may start on the calling thread.
        await using var http = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0), static send => send);

        var roNdjson = string.Join("\n",
        [
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"icicle_call\",\"arguments\":{\"method\":\"app.info\"}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"icicle_call\",\"arguments\":{\"method\":\"app.step\"}}}",
        ]);
        var roOut = new StringWriter();
        var roErr = new StringWriter();
        var roCode = await Icicle.Cli.CliApp.RunAsync(
            ["mcp", "--url", "auto", projDir, "--read-only"],
            roOut,
            roErr,
            new StringReader(roNdjson));

        Assert.Equal(0, roCode);
        Assert.Equal(string.Empty, roErr.ToString());
        var roReplies = roOut.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToArray();
        Assert.Equal(2, roReplies.Length);
        Assert.Null(roReplies[0]["result"]!["isError"]);
        Assert.True(roReplies[1]["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, TextJsonOf(roReplies[1]["result"]!.AsObject())!["kind"]!.GetValue<string>());
    }

    private sealed class PipeSession(McpHandle handle, Channel<string> toServer, Channel<string> fromServer)
    {
        private int _nextId;
        public McpHandle Handle => handle;
        public void CompleteInput() => toServer.Writer.TryComplete();

        public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters = null)
        {
            var id = Interlocked.Increment(ref _nextId);
            var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) req["params"] = parameters;
            await toServer.Writer.WriteAsync(JsonUtil.ToCompactJson(req));
            var line = await fromServer.Reader.ReadAsync();
            return JsonNode.Parse(line)!.AsObject();
        }

        public async Task<JsonObject> CallToolAsync(string name, JsonObject? arguments = null)
        {
            var p = new JsonObject { ["name"] = name };
            if (arguments is not null) p["arguments"] = arguments;
            var resp = await RequestAsync("tools/call", p);
            Assert.Null(resp["error"]);
            return resp["result"]!.AsObject();
        }
    }

    private static async Task<PipeSession> StartPipeSessionAsync(McpOptions options)
    {
        var toServer = Channel.CreateUnbounded<string>();
        var fromServer = Channel.CreateUnbounded<string>();
        var handle = await McpServer.ServeAsync(options with
        {
            Input = new ChannelLineReader(toServer.Reader),
            Output = new ChannelLineWriter(fromServer.Writer),
        });
        return new PipeSession(handle, toServer, fromServer);
    }

    private sealed class ChannelLineReader(ChannelReader<string> reader) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.TryRead(out var line))
                    return line;
            }
            return null;
        }
    }

    private sealed class ChannelLineWriter(ChannelWriter<string> writer) : TextWriter
    {
        private readonly StringBuilder _buffer = new();
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(string? value)
        {
            if (value is not null) _buffer.Append(value);
        }

        public override void Write(char value)
        {
            if (value == '\n')
            {
                writer.TryWrite(_buffer.ToString());
                _buffer.Clear();
            }
            else if (value != '\r')
            {
                _buffer.Append(value);
            }
        }
    }
}
