using System.Text.Json.Nodes;
using Icicle.Cli.Mcp;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class McpForwardingTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _dummyGameFile;

    public McpForwardingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-mcp-fwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _dummyGameFile = Path.Combine(_tempRoot, "Dummy.cs");
        File.WriteAllText(_dummyGameFile, "public static class Dummy {}\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task McpServeAndRunForwardModeWithoutConfigureAndThreads()
    {
        var optionalBuilt = false;
        var seenGain = 0.0;
        var ticks = 0;

        var opt = new PluginDefinition("game.opt", build: (_, _) => optionalBuilt = true);
        var tick = SystemDefinition.Define("game.tick", _ => ticks++);
        var main = new PluginDefinition(
            "game.main",
            defaults: new JsonObject { ["gain"] = 1.0 },
            build: (b, cfg) =>
            {
                seenGain = cfg["gain"]!.GetValue<double>();
                b.AddSystems(CoreSchedules.Update, [tick]);
            });
        var bundle = new PluginGroup("game.bundle", [opt, main]);
        var root = new PluginDefinition("game.root", requires: [bundle]);

        var inputs = new AppLaunchInputs
        {
            GamePlugin = root,
            Mode = AppMode.Edit,
            Without = ["game.opt"],
            Configure = new Dictionary<string, JsonObject>
            {
                ["game.main"] = new JsonObject { ["gain"] = 2.5 },
            },
            ExecutorMode = ExecutorMode.Parallel,
            Threads = 2,
        };

        await using var serving = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            Launch = new AppLaunchInputs
            {
                GamePlugin = root,
                Mode = AppMode.Edit,
                Without = ["game.opt"],
                Configure = inputs.Configure,
                ExecutorMode = ExecutorMode.Parallel,
                Threads = 2,
            },
        });

        var server = new McpServer(
            new ProtocolClient(serving.Send),
            new McpServerOptions
            {
                Project = _dummyGameFile,
                Root = _tempRoot,
                App = inputs,
            });

        // Reset counters before calling icicle_run.
        optionalBuilt = false;
        seenGain = 0.0;
        ticks = 0;

        var editReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "icicle_run",
                ["arguments"] = new JsonObject
                {
                    ["script"] = new JsonObject
                    {
                        ["format"] = RunScript.CurrentFormat,
                        ["steps"] = new JsonArray(),
                    },
                    ["frames"] = 3,
                },
            },
        };

        var editRaw = await server.HandleMessageAsync(JsonUtil.ToCompactJson(editReq));
        var editResp = JsonNode.Parse(editRaw!)!.AsObject();
        var structured = editResp["result"]!["structuredContent"]!.AsObject();
        Assert.True(structured["ok"]!.GetValue<bool>());
        Assert.False(optionalBuilt);
        Assert.Equal(2.5, seenGain);
        Assert.Equal(2, structured["threads"]!.GetValue<int>());
        Assert.Equal(0, ticks);

        // Explicit mode="play" argument overrides app.Mode=Edit.
        var playReq = (JsonObject)editReq.DeepClone();
        playReq["id"] = 2;
        playReq["params"]!["arguments"]!["mode"] = "play";
        var playRaw = await server.HandleMessageAsync(JsonUtil.ToCompactJson(playReq));
        var playResp = JsonNode.Parse(playRaw!)!.AsObject();
        Assert.True(playResp["result"]!["structuredContent"]!["ok"]!.GetValue<bool>());
        Assert.Equal(3, ticks);

        // Invalid mode returns MCP error result.
        var badReq = (JsonObject)editReq.DeepClone();
        badReq["id"] = 3;
        badReq["params"]!["arguments"]!["mode"] = "sandbox";
        var badRaw = await server.HandleMessageAsync(JsonUtil.ToCompactJson(badReq));
        var badResp = JsonNode.Parse(badRaw!)!.AsObject();
        Assert.True(badResp["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task McpServeAsyncForwardsWithoutConfigureAndThreadsViaToLaunchInputs()
    {
        var optionalBuilt = false;
        var seenGain = 0.0;
        var opt = new PluginDefinition("game.opt2", build: (_, _) => optionalBuilt = true);
        var main = new PluginDefinition(
            "game.main2",
            defaults: new JsonObject { ["gain"] = 1.0 },
            build: (_, cfg) => seenGain = cfg["gain"]!.GetValue<double>());
        var root = new PluginDefinition("game.root2", requires: [new PluginGroup("game.grp2", [opt, main])]);

        using var input = new StringReader(
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"icicle_call","arguments":{"method":"app.info"}}}""" + "\n");
        using var output = new StringWriter();

        await using var handle = await McpServer.ServeAsync(new McpOptions
        {
            Project = _dummyGameFile,
            Input = input,
            Output = output,
            App = new AppLaunchInputs
            {
                GamePlugin = root,
                Mode = AppMode.Edit,
                Without = ["game.opt2"],
                Configure = new Dictionary<string, JsonObject>
                {
                    ["game.main2"] = new JsonObject { ["gain"] = 7.25 },
                },
                ExecutorMode = ExecutorMode.Parallel,
                Threads = 2,
            },
        });
        await handle.Closed;

        Assert.False(optionalBuilt);
        Assert.Equal(7.25, seenGain);
        var rpcLine = output.ToString().Trim();
        var envelope = JsonNode.Parse(rpcLine)!.AsObject();
        var innerText = envelope["result"]!["content"]![0]!["text"]!.GetValue<string>();
        var infoObj = JsonNode.Parse(innerText)!.AsObject();
        Assert.Equal(2, infoObj["threads"]!.GetValue<int>());
    }
}
