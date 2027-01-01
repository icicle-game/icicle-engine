using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.Render;
using Icicle.Render.Upscale;

namespace Icicle.Cli.Tests;

public sealed class CliCommandsTests : IDisposable
{
    private readonly string _tempRoot;

    public CliCommandsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-cli-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> ExecAsync(
        string[] args,
        string? stdin = null,
        CliAppOptions? options = null,
        CancellationToken ct = default)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var reader = stdin is null ? TextReader.Null : new StringReader(stdin);
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr, reader), options, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static CliAppOptions PureEcsOptions(string? configDir = null) =>
        new()
        {
            Engine = EnginePlugins.None,
            ConfigDir = configDir,
        };

    [Fact]
    public async Task TopLevelHelpVersionUnknownCommandAndEverySubcommandHelpWork()
    {
        var (helpCode, helpOut, _) = await ExecAsync(["--help"]);
        Assert.Equal(0, helpCode);
        Assert.Contains("icicle run ", helpOut);
        Assert.Contains("icicle publish ", helpOut);
        Assert.Contains("icicle preview ", helpOut);
        Assert.Contains("icicle editor ", helpOut);

        var (shortHelpCode, shortHelpOut, _) = await ExecAsync(["-h"]);
        Assert.Equal(0, shortHelpCode);
        Assert.Equal(helpOut, shortHelpOut);

        var (verCode, verOut, _) = await ExecAsync(["--version"]);
        Assert.Equal(0, verCode);
        Assert.StartsWith("icicle ", verOut, StringComparison.Ordinal);

        var (badCode, badOut, _) = await ExecAsync(["not-a-cmd"]);
        Assert.Equal(2, badCode);
        var badJson = JsonNode.Parse(badOut)!.AsObject();
        Assert.False(badJson["ok"]!.GetValue<bool>());
        Assert.Equal(2, badJson["exitCode"]!.GetValue<int>());

        string[] allCommands =
        [
            "run", "serve", "rpc", "schema", "diff", "bake", "publish",
            "preview", "ids", "new", "desktop", "editor", "editor-shot", "theme", "bench", "mcp",
        ];
        foreach (var cmd in allCommands)
        {
            var (c, o, _) = await ExecAsync([cmd, "--help"]);
            Assert.Equal(0, c);
            Assert.StartsWith($"Usage: icicle {cmd} ", o, StringComparison.Ordinal);
        }

        var (mcpHelpCode, mcpHelpOut, _) = await ExecAsync(["mcp", "-h"]);
        Assert.Equal(0, mcpHelpCode);
        Assert.Contains("--url <endpoint>", mcpHelpOut, StringComparison.Ordinal);

        var (mcpBadCode, mcpBadOut, mcpBadErr) = await ExecAsync(["mcp"]);
        Assert.Equal(2, mcpBadCode);
        Assert.Equal(string.Empty, mcpBadOut);
        Assert.Contains("Usage: icicle mcp", mcpBadErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyArgsOpensEditorStartScreenAndExplicitEmptyStringStillFails()
    {
        var stub = new StubEditorRunner();
        var opts = new CliAppOptions { EditorRunner = stub, ConfigDir = _tempRoot };
        var (code, stdout, stderr) = await ExecAsync([], options: opts);
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stdout);
        Assert.Equal(string.Empty, stderr);
        Assert.NotNull(stub.LastEditor);
        Assert.Null(stub.LastEditor!.App.GamePath);
        Assert.NotNull(stub.LastEditor.Window);

        var (emptyCode, emptyOut, _) = await ExecAsync([""], options: opts);
        Assert.Equal(2, emptyCode);
        Assert.False(JsonNode.Parse(emptyOut)!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RunCommandPreservesExitCodes01234AndWritesReportAndLog()
    {
        var gameFile = WriteCounterGame("CounterGame.cs");
        var reportFile = Path.Combine(_tempRoot, "out", "report.json");
        var logFile = Path.Combine(_tempRoot, "out", "run.log");

        var (okCode, okOut, _) = await ExecAsync(
            ["run", gameFile, "--frames", "5", "--seed", "3", "--dt", "1/30", "--report", reportFile, "--log", logFile],
            options: PureEcsOptions());
        Assert.Equal(0, okCode);
        var okJson = JsonNode.Parse(okOut)!.AsObject();
        Assert.True(okJson["ok"]!.GetValue<bool>());
        Assert.Equal(5, okJson["frames"]!.GetValue<int>());
        var expectedHash = okJson["worldHash"]!.GetValue<string>();
        Assert.True(File.Exists(reportFile));
        Assert.True(File.Exists(logFile));

        // Exit 0 when --expect-hash matches, exit 1 when it does not.
        var (matchCode, _, _) = await ExecAsync(
            ["run", gameFile, "--frames", "5", "--seed", "3", "--dt", "1/30", "--expect-hash", expectedHash],
            options: PureEcsOptions());
        Assert.Equal(0, matchCode);

        var (mismatchCode, mismatchOut, _) = await ExecAsync(
            ["run", gameFile, "--frames", "5", "--seed", "3", "--dt", "1/30", "--expect-hash", "0000000000000000"],
            options: PureEcsOptions());
        Assert.Equal(1, mismatchCode);
        Assert.False(JsonNode.Parse(mismatchOut)!["ok"]!.GetValue<bool>());

        // Exit 2 on invalid input / missing game.
        var (badCode, _, _) = await ExecAsync(["run", Path.Combine(_tempRoot, "missing.cs")], options: PureEcsOptions());
        Assert.Equal(2, badCode);

        // Exit 3 on runtime exception during update.
        var boomFile = Path.Combine(_tempRoot, "BoomGame.cs");
        await File.WriteAllTextAsync(boomFile, """
            using System;
            using Icicle.Core;
            public static class BoomGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition(
                    "game.boom",
                    build: (app, _) => app.AddSystems(CoreSchedules.Update, [
                        SystemDefinition.Define("game.fail", _ => throw new InvalidOperationException("boom")),
                    ]));
            }
            """);
        var (rtCode, _, _) = await ExecAsync(["run", boomFile, "--frames", "1"], options: PureEcsOptions());
        Assert.Equal(3, rtCode);

        // Exit 4 on GPU error.
        var gpuErrFile = Path.Combine(_tempRoot, "GpuErrGame.cs");
        await File.WriteAllTextAsync(gpuErrFile, """
            using Icicle.Core;
            public static class GpuErrGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition(
                    "game.gpuerr",
                    start: (_, _, _) => throw new IcicleError(IcicleErrorCodes.Gpu, "adapter lost"));
            }
            """);
        var (gpuCode, _, _) = await ExecAsync(["run", gpuErrFile, "--frames", "1"], options: PureEcsOptions());
        Assert.Equal(4, gpuCode);

        // Edit mode skips Update simulation systems, producing a different hash than Play mode.
        var (editCode, editOut, _) = await ExecAsync(
            ["run", gameFile, "--mode", "edit", "--frames", "5", "--seed", "3"],
            options: PureEcsOptions());
        Assert.Equal(0, editCode);
        Assert.NotEqual(expectedHash, JsonNode.Parse(editOut)!["worldHash"]!.GetValue<string>());
    }

    [Fact]
    public async Task RunWithDefaultEnginePluginsRendersHeadlessScreenshot()
    {
        var gameFile = Path.Combine(_tempRoot, "DefaultRenderGame.cs");
        await File.WriteAllTextAsync(gameFile, """
            using Icicle.Core;
            public static class DefaultRenderGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.renderdemo");
            }
            """);

        var shotDir = Path.Combine(_tempRoot, "shots");
        var (code, stdout, _) = await ExecAsync([
            "run", gameFile,
            "--adapter", "software",
            "--frames", "1",
            "--shot", "1:first",
            "--out", shotDir,
        ]);

        Assert.True(code == 0, stdout);
        var json = JsonNode.Parse(stdout)!.AsObject();
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(shotDir, "first.png")));
    }

    [Fact]
    public async Task ServeHttpWritesEndpointFileAndRpcCallsWithAutoUrlAndStdin()
    {
        var projDir = CreateProject("serve-proj");
        using var cts = new CancellationTokenSource();
        var stderrLines = new StringWriter();
        var stdoutLines = new StringWriter();

        var serveTask = CliApp.RunAsync(
            ["serve", projDir, "--http", "0"],
            new CliIo(stdoutLines, stderrLines),
            PureEcsOptions(),
            cts.Token);

        var endpointPath = Path.Combine(projDir, ".icicle", "endpoint.json");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(endpointPath) && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.True(File.Exists(endpointPath), $"endpoint.json was not written; stderr: {stderrLines}");

        try
        {
            var (infoCode, infoOut, _) = await ExecAsync(["rpc", "app.info", "--url", "auto", "--project", projDir]);
            Assert.Equal(0, infoCode);
            var info = JsonNode.Parse(infoOut)!.AsObject();
            Assert.Equal("play", info["mode"]!.GetValue<string>());

            var (stdinCode, stdinOut, _) = await ExecAsync(
                ["rpc", "app.step", "--stdin", "--url", "auto/main", "--project", projDir],
                stdin: "{\"frames\":2}");
            Assert.Equal(0, stdinCode);
            Assert.NotNull(JsonNode.Parse(stdinOut));

            var (badCode, _, _) = await ExecAsync(["rpc", "app.info", "{bad-json", "--url", "auto", "--project", projDir]);
            Assert.Equal(2, badCode);
        }
        finally
        {
            cts.Cancel();
            var exitCode = await serveTask;
            Assert.Equal(0, exitCode);
        }

        Assert.False(File.Exists(endpointPath));
        Assert.Contains("\"url\":\"http://127.0.0.1:", stderrLines.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--http")]
    [InlineData("--stdio")]
    public async Task AServedWriteSentMidStepWaitsForTheStepAndRunsOnTheAppThread(string transport)
    {
        var gate = new StepGate();
        var gameFile = WriteCounterGame("GateGame.cs");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var stdin = new LineFeed();
        var stdout = new SignalLineWriter();
        var stderr = new SignalLineWriter();
        var replies = new ConcurrentDictionary<string, TaskCompletionSource<string?>>();
        stdout.LineWritten += line =>
        {
            if (JsonNode.Parse(line)?["id"]?.ToJsonString() is { } id && replies.TryRemove(id, out var reply))
                reply.TrySetResult(line);
        };
        var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        stderr.LineWritten += line =>
        {
            if (line.StartsWith('{') && JsonNode.Parse(line)?["url"]?.GetValue<string>() is { Length: > 0 } u)
                url.TrySetResult(u);
        };
        var run = CliApp.RunAsync(
            ["serve", gameFile, transport, .. transport == "--http" ? ["0"] : Array.Empty<string>()],
            new CliIo(stdout, stderr, stdin),
            new CliAppOptions { Engine = new([gate.Plugin], []) },
            cts.Token);
        try
        {
            ProtocolSend main;
            if (transport == "--http")
            {
                if (await Task.WhenAny(url.Task, run) == run)
                    Assert.Fail($"icicle serve exited early ({await run}): {stderr.Dump()}");
                main = HttpRpcClient.ConnectHttp($"{await url.Task}/main");
            }
            else
            {
                main = (message, ct) =>
                {
                    var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    replies[JsonNode.Parse(message)!["id"]!.ToJsonString()] = reply;
                    stdin.Send(message);
                    return reply.Task.WaitAsync(ct);
                };
            }
            await new ProtocolClient(main).CallAsync("app.resume", new JsonObject(), cts.Token);
            await gate.WriteMidStepAsync(main, cts.Token);
        }
        finally
        {
            await cts.CancelAsync();
            Assert.Equal(0, await run);
        }
    }

    [Fact]
    public async Task ServeStdioProcessesNdjsonAndEnforcesReadOnly()
    {
        var gameFile = WriteCounterGame("StdioGame.cs");
        var input = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"app.info","params":{}}""",
            """{"jsonrpc":"2.0","id":2,"method":"app.step","params":{"frames":1}}""",
            string.Empty);

        var (code, stdout, _) = await ExecAsync(
            ["serve", gameFile, "--stdio", "--read-only"],
            stdin: input,
            options: PureEcsOptions());
        Assert.Equal(0, code);

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.NotNull(JsonNode.Parse(lines[0])!["result"]);
        Assert.NotNull(JsonNode.Parse(lines[1])!["error"]);
    }

    [Fact]
    public async Task SchemaOutputsRegistrySceneAndRpcWithoutStartingGpu()
    {
        var gameFile = WriteCounterGame("SchemaGame.cs");
        var (code, stdout, _) = await ExecAsync(["schema", gameFile], options: PureEcsOptions());
        Assert.Equal(0, code);
        var doc = JsonNode.Parse(stdout)!.AsObject();
        Assert.NotNull(doc["registry"]);
        Assert.NotNull(doc["scene"]);
        Assert.NotNull(doc["rpc"]);

        var outPath = Path.Combine(_tempRoot, "schema.json");
        var (fileCode, fileStdout, _) = await ExecAsync(["schema", gameFile, "--out", outPath], options: PureEcsOptions());
        Assert.Equal(0, fileCode);
        Assert.Equal(string.Empty, fileStdout);
        Assert.True(File.Exists(outPath));
    }

    [Fact]
    public async Task DiffComparesRunResultFilesAndRunOutputDirectories()
    {
        var gameFile = WriteCounterGame("DiffGame.cs");
        var repA = Path.Combine(_tempRoot, "dirA", "report.json");
        var repB = Path.Combine(_tempRoot, "dirB", "report.json");

        Assert.Equal(0, (await ExecAsync(["run", gameFile, "--frames", "4", "--seed", "1", "--hash-every", "2", "--report", repA], options: PureEcsOptions())).Code);
        Assert.Equal(0, (await ExecAsync(["run", gameFile, "--frames", "4", "--seed", "2", "--hash-every", "2", "--report", repB], options: PureEcsOptions())).Code);

        var (sameCode, sameOut, _) = await ExecAsync(["diff", repA, repA], options: PureEcsOptions());
        Assert.Equal(0, sameCode);
        Assert.Null(JsonNode.Parse(sameOut)!["frame"]);

        var (diffCode, diffOut, _) = await ExecAsync(["diff", repA, repB], options: PureEcsOptions());
        Assert.Equal(1, diffCode);
        var diffObj = JsonNode.Parse(diffOut)!.AsObject();
        Assert.False(diffObj["ok"]!.GetValue<bool>());
        Assert.Equal(0, diffObj["frame"]!.GetValue<int>());

        // Directory diff comparing PNG screenshots without report divergence.
        var imgDirA = Path.Combine(_tempRoot, "imgA");
        var imgDirB = Path.Combine(_tempRoot, "imgB");
        Directory.CreateDirectory(imgDirA);
        Directory.CreateDirectory(imgDirB);
        await File.WriteAllBytesAsync(Path.Combine(imgDirA, "a.png"), PngCodec.Encode(new RgbaImage(2, 2, new byte[16])));
        await File.WriteAllBytesAsync(Path.Combine(imgDirB, "a.png"), PngCodec.Encode(new RgbaImage(2, 2, new byte[16])));
        Assert.Equal(0, (await ExecAsync(["diff", imgDirA, imgDirB], options: PureEcsOptions())).Code);

        var red = new byte[16];
        for (var i = 0; i < 16; i += 4) { red[i] = 255; red[i + 3] = 255; }
        await File.WriteAllBytesAsync(Path.Combine(imgDirB, "a.png"), PngCodec.Encode(new RgbaImage(2, 2, red)));
        var (imgDiffCode, imgDiffOut, _) = await ExecAsync(["diff", imgDirA, imgDirB], options: PureEcsOptions());
        Assert.Equal(1, imgDiffCode);
        Assert.Contains("mismatch", imgDiffOut);
    }

    [Fact]
    public async Task BakeAndIdsCommandsManageAssetsAndIdsWithoutTouchingDiskOnCheck()
    {
        var projDir = CreateProject("asset-proj", assignIds: false);
        var scenePath = Path.Combine(projDir, "assets", "scenes", "main.scene");
        var beforeCheck = await File.ReadAllTextAsync(scenePath);

        // --check writes nothing and exits 1 when ids are missing.
        var (checkCode, _, checkErr) = await ExecAsync(["ids", projDir, "--check"]);
        Assert.Equal(1, checkCode);
        Assert.NotEmpty(checkErr);
        Assert.Equal(beforeCheck, await File.ReadAllTextAsync(scenePath));

        // Mutually exclusive flags exit 2.
        Assert.Equal(2, (await ExecAsync(["ids", projDir, "--list", "--check"])).Code);

        // Assign ids, then --check passes and --list prints ids.
        var (assignCode, assignOut, _) = await ExecAsync(["ids", projDir]);
        Assert.Equal(0, assignCode);
        Assert.NotEmpty(assignOut);

        Assert.Equal(0, (await ExecAsync(["ids", projDir, "--check"])).Code);

        var (listCode, listOut, _) = await ExecAsync(["ids", projDir, "--list"]);
        Assert.Equal(0, listCode);
        Assert.Contains("assets/textures/dot.png", listOut);

        // Bake project with ImportersPlugin into custom --out and explicit 64-bit --timestamp.
        var bakeOutDir = Path.Combine(_tempRoot, "baked-dist");
        const long bakeTs = 1_796_507_438_500L;
        var (bakeCode, bakeOut, bakeErr) = await ExecAsync(["bake", projDir, "--out", bakeOutDir, "--timestamp", bakeTs.ToString()]);
        Assert.Equal(0, bakeCode);
        Assert.Equal(string.Empty, bakeErr);
        Assert.Contains("Packaged ", bakeOut);
        Assert.True(File.Exists(Path.Combine(bakeOutDir, "content", $"base-{bakeTs}.icpak")));
        Assert.False(File.Exists(Path.Combine(bakeOutDir, "content", "manifest.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(bakeOutDir, "content"), "*.bin"));
        Assert.Equal(2, (await ExecAsync(["bake", projDir, "--out", bakeOutDir, "--timestamp", "0"])).Code);
        Assert.Equal(2, (await ExecAsync(["bake", projDir, "--out", bakeOutDir, "--timestamp", "bad"])).Code);
    }

    [Fact]
    public async Task IdsFixAddsStorageIdAndCheckReportsItsAbsence()
    {
        var projDir = CreateProject("no-storage-id");
        var manifestPath = Path.Combine(projDir, "project.icicle");
        const string idless = """
            format = "icicle.project@2"
            game = "icicle.script:gm10000001"
            startScene = "icicle.scene:sc10000001"
            assets = "assets"
            code = "src"
            """;
        await File.WriteAllTextAsync(manifestPath, idless);

        var (checkCode, _, checkErr) = await ExecAsync(["ids", projDir, "--check"]);
        Assert.Equal(1, checkCode);
        Assert.Contains("project.icicle: has no settings.storageId.", checkErr);
        Assert.Equal(idless, await File.ReadAllTextAsync(manifestPath));

        var (listCode, listOut, _) = await ExecAsync(["ids", projDir, "--list"]);
        Assert.NotEqual(0, listCode);
        Assert.Contains("icicle ids --fix", listOut);

        var (fixCode, fixOut, _) = await ExecAsync(["ids", projDir, "--fix"]);
        Assert.Equal(0, fixCode);
        Assert.Contains("settings.storageId", fixOut);
        var id = ProjectManifestCodec.FromToml(await File.ReadAllTextAsync(manifestPath)).StorageId;
        Assert.Equal(0, (await ExecAsync(["ids", projDir, "--check"])).Code);
        Assert.Equal(0, (await ExecAsync(["ids", projDir, "--fix"])).Code);
        Assert.Equal(id, ProjectManifestCodec.FromToml(await File.ReadAllTextAsync(manifestPath)).StorageId);
    }

    [Fact]
    public async Task NewCopiesATemplateOrAnExampleIntoAProjectOfItsOwn()
    {
        async Task<(string Dir, JsonNode Said)> NewAsync(string name, params string[] from)
        {
            var dir = Path.Combine(_tempRoot, name);
            var (code, said, err) = await ExecAsync(["new", dir, .. from]);
            Assert.True(code == 0, said + err);
            Assert.True(File.Exists(Path.Combine(dir, "project.icicle")));
            return (dir, JsonNode.Parse(said)!);
        }

        var (dir3d, plain) = await NewAsync("my-3d");
        Assert.Equal("3d", (string)plain["template"]!);
        Assert.Null(plain["example"]);
        Assert.Equal("3d", (string)(await NewAsync("my-tpl3d", "--template", "Template3D")).Said["template"]!);

        // The names of the folders work too, and what only the repository needs stays behind.
        var (pile, said) = await NewAsync("my-pile", "--example", "PhysicsPile");
        Assert.Equal("physics-pile", (string)said["example"]!);
        Assert.Null(said["template"]);
        Assert.True(File.Exists(Path.Combine(pile, "my-pile.csproj")));
        Assert.True(File.Exists(Path.Combine(pile, ".gitignore")));
        Assert.False(File.Exists(Path.Combine(pile, "PhysicsPile.csproj")));
        // A code editor knows every module from the start, also those the Game does not use yet, and an agent is told where to look.
        var modules = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(pile, "my-pile.csproj")), @"Src/(Icicle\.[\w.]+)/\1\.csproj").Select(static m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("Icicle.Audio", modules);
        Assert.All(modules, module => Assert.True(File.Exists(Path.Combine(Publish.FindRepoRoot(AppContext.BaseDirectory)!, "Src", module, $"{module}.csproj"))));
        var agents = File.ReadAllText(Path.Combine(pile, "AGENTS.md"));
        Assert.Contains("docs/README.md", agents, StringComparison.Ordinal);
        Assert.Empty(await Docs.WrittenPages.UnknownCommandsAsync(agents));
        Assert.False(Directory.Exists(Path.Combine(pile, "Golden")));

        Assert.Equal(2, (await ExecAsync(["new", dir3d])).Code);
    }

    [Theory]
    [InlineData("Unknown example \\\"physics-pil\\\"; use physics-pile.", "--example", "physics-pil")]
    [InlineData("\\\"physics-pile\\\" is an example; use --example physics-pile.", "--template", "physics-pile")]
    [InlineData("\\\"3d\\\" is a template; use --template 3d.", "--example", "3d")]
    [InlineData("Use --template or --example, not both.", "--template", "3d", "--example", "physics-pile")]
    public async Task NewSaysWhatToUseInstead(string expected, params string[] from)
    {
        var (code, said, _) = await ExecAsync(["new", Path.Combine(_tempRoot, "x"), .. from]);
        Assert.Equal(2, code);
        Assert.Contains(expected, said, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "x")));
    }

    [Fact]
    public async Task ThemeCommandListsChecksInitsAndReportsBrokenThemes()
    {
        var cfg = Path.Combine(_tempRoot, "cfg");
        var (listCode, listOut, _) = await ExecAsync(["theme", "list", "--json"], options: PureEcsOptions(cfg));
        Assert.Equal(0, listCode);
        var listJson = JsonNode.Parse(listOut)!.AsObject();
        Assert.True(listJson["ok"]!.GetValue<bool>());
        Assert.True(listJson["themes"]!.AsArray().Count >= 4);

        var (initCode, initOut, _) = await ExecAsync(
            ["theme", "init", "my-fjord", "--extends", "basalt", "--name", "My Fjord", "--json"],
            options: PureEcsOptions(cfg));
        Assert.Equal(0, initCode);
        var initPath = JsonNode.Parse(initOut)!["path"]!.GetValue<string>();
        Assert.True(File.Exists(initPath));

        var (chkCode, chkOut, _) = await ExecAsync(["theme", "check", "my-fjord", "--json"], options: PureEcsOptions(cfg));
        Assert.Equal(0, chkCode);
        var chkJson = JsonNode.Parse(chkOut)!.AsObject();
        Assert.Equal("ok", chkJson["status"]!.GetValue<string>());
        Assert.NotNull(chkJson["tokens"]);
        Assert.NotNull(chkJson["contrast"]);

        // Reserved built-in id checked as file must be treated as broken user theme.
        var reservedFile = Path.Combine(_tempRoot, "glacier.toml");
        await File.WriteAllTextAsync(reservedFile, "mode = \"dark\"\n");
        var (resCode, resOut, _) = await ExecAsync(["theme", "check", reservedFile, "--json"], options: PureEcsOptions(cfg));
        Assert.Equal(1, resCode);
        Assert.Equal("broken", JsonNode.Parse(resOut)!["status"]!.GetValue<string>());

        var brokenFile = Path.Combine(_tempRoot, "broken.toml");
        await File.WriteAllTextAsync(brokenFile, "mode = [invalid\n");
        var (brkCode, _, _) = await ExecAsync(["theme", "check", brokenFile], options: PureEcsOptions(cfg));
        Assert.Equal(1, brkCode);
    }

    [Fact]
    public async Task ARunOfARecordingIsComparedWithTheSameAfterTheGameChanged()
    {
        var source = WriteCounterGame("RecordGame.cs");
        var path = Path.Combine(_tempRoot, "record.run");
        var (record, info, err) = await ExecAsync(["desktop", source, "--headless", "--adapter", "software",
            "--frames", "4", "--dt", "0.02", "--seed", "123", "--record", path], options: PureEcsOptions());
        Assert.True(record == 0, info + err);
        var text = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(_tempRoot, text);
        var recorded = Icicle.Core.Protocol.RunScriptCodec.Read(text).Recording!;
        Assert.Equal(4, recorded.Deltas.Count);
        Assert.All(recorded.Deltas, value => Assert.Equal(.02, value));

        async Task<JsonNode> RunAsync(string report)
        {
            var (code, output, errors) = await ExecAsync(["run", source, "--script", path, "--executor", "parallel", "--threads", "2",
                "--hash-every", "3", "--report", Path.Combine(_tempRoot, report)], options: PureEcsOptions());
            Assert.True(code == 0, output + errors);
            return JsonNode.Parse(output)!;
        }
        async Task<JsonNode> DiffAsync(string with) =>
            JsonNode.Parse((await ExecAsync(["diff", Path.Combine(_tempRoot, "before.json"), Path.Combine(_tempRoot, with)], options: PureEcsOptions())).Stdout)!;

        var before = await RunAsync("before.json");
        Assert.Equal(4, before["frames"]!.GetValue<int>());
        Assert.Equal(123, before["seed"]!.GetValue<int>());
        Assert.Equal(recorded.Hashes[^1], before["worldHash"]!.GetValue<string>());
        Assert.Null(before["notes"]);

        // Another build that plays the same.
        await File.AppendAllTextAsync(source, "\n// New build\n");
        var same = await RunAsync("same.json");
        Assert.Contains("the code or the engine", Assert.Single(same["notes"]!.AsArray())!.GetValue<string>());
        Assert.True((await DiffAsync("same.json"))["ok"]!.GetValue<bool>());

        await File.WriteAllTextAsync(source, (await File.ReadAllTextAsync(source)).Replace("rng + 1u", "rng + 2u"));
        var other = await RunAsync("other.json");
        Assert.Equal("The run had gone another way by Step 1.", other["notes"]!.AsArray()[^1]!.GetValue<string>());
        var diff = await DiffAsync("other.json");
        Assert.Equal((1, 3), (diff["exitCode"]!.GetValue<int>(), diff["frame"]!.GetValue<int>()));
        // The game that made the first is gone.
        Assert.Null(diff["differences"]);
        Assert.Contains("has changed since", diff["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARecordingGoesByTheContentPackTheGameMountsAndNotByTheLooseAssets()
    {
        var project = Path.Combine(_tempRoot, "packed");
        TestProject.Write(project, await File.ReadAllTextAsync(WriteCounterGame("PackedGame.cs")));
        var note = Path.Combine(project, "Assets", "note.txt");
        async Task BakeAsync(string text)
        {
            await File.WriteAllTextAsync(note, text);
            var dist = Path.Combine(_tempRoot, "dist");
            var (code, output, _) = await ExecAsync(["bake", project, "--out", dist], options: PureEcsOptions());
            Assert.True(code == 0, output);
            var content = Path.Combine(project, "content");
            if (Directory.Exists(content)) Directory.Delete(content, recursive: true);
            Directory.Move(Path.Combine(dist, "content"), content);
        }

        // The Game says nothing about baked content, and mounts its packs because it has some.
        await BakeAsync("one");
        var path = Path.Combine(_tempRoot, "packed.run");
        var (record, info, err) = await ExecAsync(
            ["desktop", project, "--headless", "--adapter", "software", "--frames", "2", "--dt", "0.02", "--record", path], options: PureEcsOptions());
        Assert.True(record == 0, info + err);

        await File.WriteAllTextAsync(note, "a loose edit no player of the pack sees");
        var (same, sameOut, _) = await ExecAsync(["run", project, "--script", path], options: PureEcsOptions());
        Assert.True(same == 0, sameOut);
        Assert.Null(JsonNode.Parse(sameOut)!["notes"]);
        await BakeAsync("two");
        var (changed, changedOut, _) = await ExecAsync(["run", project, "--script", path], options: PureEcsOptions());
        Assert.True(changed == 0, changedOut);
        Assert.Contains("the assets", Assert.Single(JsonNode.Parse(changedOut)!["notes"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task DesktopCommandRunsHeadlessAndRejectsUnavailableExplicitUpscaler()
    {
        var gameFile = WriteCounterGame("DeskGame.cs");
        var (okCode, okOut, _) = await ExecAsync(
            ["desktop", gameFile, "--headless", "--adapter", "software", "--frames", "2", "--dt", "1/60"],
            options: PureEcsOptions());
        Assert.Equal(0, okCode);
        var json = JsonNode.Parse(okOut)!.AsObject();
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.Equal("desktop", json["host"]!.GetValue<string>());
        Assert.Equal(2, json["frames"]!.GetValue<int>());

        var (badCode, badOut, _) = await ExecAsync(
            ["desktop", gameFile, "--headless", "--adapter", "software", "--upscaler", "dlss", "--frames", "1"],
            options: PureEcsOptions());
        Assert.Equal(3, badCode);
        Assert.Contains("dlss", badOut);
    }

    [Fact]
    public async Task EditorAndEditorShotAllowInjectedRunnerOverrideAndDefaultToBuiltInRunner()
    {
        var (badShotCode, badShotOut, _) = await ExecAsync(["editor-shot", "--demo"], options: new CliAppOptions { ConfigDir = _tempRoot });
        Assert.Equal(2, badShotCode);
        Assert.Contains("--out", badShotOut);

        Assert.NotNull(DefaultEditorCommandRunner.Instance);

        var stub = new StubEditorRunner();
        var opts = new CliAppOptions { EditorRunner = stub, ConfigDir = _tempRoot };
        var (edCode, _, _) = await ExecAsync(["editor", "--serve", "--theme", "basalt"], options: opts);
        Assert.Equal(0, edCode);
        Assert.Equal("basalt", stub.LastEditor!.Studio.Theme);
        Assert.Null(stub.LastEditor.Window);

        var (shCode, _, _) = await ExecAsync(["editor-shot", "--demo", "--out", "shots", "--state", "default"], options: opts);
        Assert.Equal(0, shCode);
        Assert.True(stub.LastShot!.Demo);
        Assert.Equal("shots", stub.LastShot.OutDir);
    }

    [Fact]
    public async Task NativeRenderHostAdapterForwardsDesktopUpscalerAndFontFallback()
    {
        var fakeAddon = new FakeUpscalerAddon();
        var desktop = DesktopUpscaler.Create("fsr3", fakeAddon);
        INativeUpscaler upscaler = desktop;

        Assert.Equal(UpscaleKind.Fsr3, upscaler.Kind);
        Assert.True(upscaler.Capabilities.Temporal);
        Assert.True(upscaler.Capabilities.SupportsSharpness);
        Assert.True(upscaler.Capabilities.RequiresCameraParams);
        Assert.True(upscaler.IsSupported(new GpuAdapterInfo { Vendor = "AMD", Architecture = "RDNA3", Description = "RX", IsFallbackAdapter = false }));
        Assert.False(upscaler.IsSupported(new GpuAdapterInfo { Vendor = "Mesa", Architecture = "llvmpipe", Description = "sw", IsFallbackAdapter = true }));

        var rec = upscaler.QueryOptimalResolution(new UpscaleResolutionQuery(1920, 1080, UpscaleQuality.Quality));
        Assert.Equal(1280, rec.RenderWidth);
        Assert.Equal(720, rec.RenderHeight);

        uint seenRune = 0;
        Func<Task<IGpuDevice>> deviceFactory = () => throw new NotImplementedException();
        var host = new NativeHost(new NativeHostOptions
        {
            Upscaler = desktop,
            GpuDevice = deviceFactory,
            FontFallback = cp => { seenRune = cp; return Task.FromResult<HostFontFile?>(null); },
        });
        var renderHost = Assert.IsAssignableFrom<IRenderHost>(host);
        Assert.Same(desktop, renderHost.Upscaler);
        Assert.Same(deviceFactory, renderHost.SharedDeviceFactory);
        Assert.Null(renderHost.WriteImageAsync);
        Assert.NotNull(renderHost.FallbackFontAsync);
        await renderHost.FallbackFontAsync!("界");
        Assert.Equal((uint)'界', seenRune);

        var hostWithFiles = new NativeHost(new NativeHostOptions { Root = _tempRoot });
        Assert.NotNull(((IRenderHost)hostWithFiles).WriteImageAsync);
    }

    [Fact]
    public async Task PublishCommandValidatesTargetAndRoutesThroughCli()
    {
        var (badCode, badOut, _) = await ExecAsync(["publish", _tempRoot, "--target", "mobile"]);
        Assert.Equal(2, badCode);
        Assert.Equal("""--target must be one of "desktop", "web", "android", "ios".""", (string?)JsonNode.Parse(badOut)!["errors"]![0]!["message"]);

        var projDir = CreateProject("cli-pub-proj");
        var outDir = Path.Combine(_tempRoot, "cli-rel");
        var (okCode, okOut, _) = await ExecAsync(
            ["publish", projDir, "--target", "web", "--out", outDir, "--name", "cli-web"],
            options: new CliAppOptions
            {
                ProcessRunner = (_, _, _, _) => Task.FromResult(new PublishProcessResult(0, string.Empty, string.Empty)),
            });
        Assert.Equal(0, okCode);
        var json = JsonNode.Parse(okOut)!.AsObject();
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.Equal("web", json["target"]!.GetValue<string>());
        Assert.True(File.Exists(json["entry"]!.GetValue<string>()));
    }

    [Fact]
    public async Task PublishDesktopRejectsWasmThreads() =>
        await AssertPublishUsageErrorAsync(["--wasm-threads"], "--wasm-threads is only for web bundles.");

    [Fact]
    public async Task PublishRejectsOldThreadsFlag() =>
        await AssertPublishUsageErrorAsync(["--target", "web", "--threads"], "Unknown option '--threads'.");

    private async Task AssertPublishUsageErrorAsync(string[] flags, string message)
    {
        var projDir = CreateProject("cli-pub-flags");
        var (code, output, _) = await ExecAsync(["publish", projDir, .. flags], options: new CliAppOptions
        {
            ProcessRunner = (_, _, _, _) => throw new InvalidOperationException("A rejected publish must not build."),
        });
        Assert.Equal(2, code);
        Assert.Equal(message, JsonNode.Parse(output)!["errors"]![0]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task PreviewCommandEmitsServingInfoAndShutsDownOnCancel()
    {
        var webDir = Path.Combine(_tempRoot, "prev");
        Directory.CreateDirectory(webDir);
        await File.WriteAllTextAsync(Path.Combine(webDir, "index.html"), "hi");

        using var cts = new CancellationTokenSource();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var task = CliApp.RunAsync(["preview", webDir, "--port", "0"], new CliIo(stdout, stderr), cancellationToken: cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!stderr.ToString().Contains("\"url\":", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        var logLine = stderr.ToString().Trim();
        Assert.Contains("Previewing at http://127.0.0.1:", logLine);
        cts.Cancel();
        Assert.Equal(0, await task);
    }

    [Theory]
    [InlineData(130, "run", "--frames", "5")]
    [InlineData(130, "bake")]
    [InlineData(130, "publish", "--target", "desktop")]
    [InlineData(130, "patch", "--asset", "assets/textures/dot.png")]
    [InlineData(0, "preview", "--port", "0")]
    [InlineData(0, "serve", "--http", "0")]
    public async Task OnlyACommandThatRunsUntilItIsStoppedIsDoneWhenItIsInterrupted(int exitCode, string command, params string[] flags)
    {
        var projDir = CreateProject("interrupted");

        var (code, stdout, _) = await ExecAsync([command, projDir, .. flags], options: PureEcsOptions(), ct: new CancellationToken(canceled: true));

        Assert.True(exitCode == code, $"{code}: {stdout}");
        if (exitCode == 0) return;
        var said = JsonNode.Parse(stdout)!;
        Assert.False((bool)said["ok"]!);
        Assert.Equal(130, (int)said["exitCode"]!);
        Assert.Equal("icicle.interrupted", (string?)said["errors"]![0]!["kind"]);
    }

    [Fact]
    public async Task ARunThatIsInterruptedWritesItsReportOverAnOlderOne()
    {
        var report = Path.Combine(_tempRoot, "report.json");
        await File.WriteAllTextAsync(report, "the one before");

        var (code, stdout, _) = await ExecAsync(["run", CreateProject("reported"), "--frames", "5", "--report", report], options: PureEcsOptions(), ct: new CancellationToken(canceled: true));

        Assert.Equal(130, code);
        Assert.Equal(stdout, await File.ReadAllTextAsync(report));
        Assert.Equal(130, (int)JsonNode.Parse(stdout)!["exitCode"]!);
    }

    private string WriteCounterGame(string fileName)
    {
        var path = Path.Combine(_tempRoot, fileName);
        File.WriteAllText(path, """
            using System.Collections.Generic;
            using Icicle.Core;

            public static class CounterGame
            {
                public static IPlugin CreatePlugin()
                {
                    var score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("v", FieldSchema.U32)));
                    var tick = SystemDefinition.Define(
                        "game.tick",
                        ctx =>
                        {
                            var rng = (uint)ctx.World.GetResource(CoreResources.Rng)!["state"]!;
                            var cur = ctx.World.GetResource(score) is { } r ? (uint)r["v"]! : 0u;
                            ctx.World.InsertResource(score, ("v", cur + rng + 1u));
                        },
                        paramsMap: new Dictionary<string, SystemParam> { ["world"] = SystemParam.World() });
                    return new PluginDefinition(
                        "game.counter",
                        register: [score],
                        build: (app, _) => app.AddSystems(CoreSchedules.Update, [tick]));
                }
            }
            """);
        return path;
    }

    private string CreateProject(string name, bool assignIds = true)
    {
        var root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "scenes"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "textures"));

        File.WriteAllText(Path.Combine(root, "project.icicle"), assignIds
            ? TestProject.Manifest("gm10000001", startScene: "sc10000001", assets: "assets", code: "src")
            : TestProject.Manifest("src/SampleGame.cs", startScene: "assets/scenes/main.scene", assets: "assets", code: "src"));
        File.WriteAllText(Path.Combine(root, "src", "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        File.WriteAllText(Path.Combine(root, "assets", "scenes", "main.scene"), assignIds
            ? "id = \"sc10000001\"\nformat = \"icicle.scene@1\"\n"
            : "format = \"icicle.scene@1\"\n");
        File.WriteAllBytes(
            Path.Combine(root, "assets", "textures", "dot.png"),
            PngCodec.Encode(new RgbaImage(2, 2, new byte[16])));
        if (assignIds)
        {
            File.WriteAllText(Path.Combine(root, "src", "SampleGame.cs.uid"), "id = \"gm10000001\"\n");
            File.WriteAllText(Path.Combine(root, "assets", "textures", "dot.png.import"), "id = \"tx10000001\"\n");
        }
        return root;
    }

    private sealed class StubEditorRunner : IEditorCommandRunner
    {
        public EditorLaunch? LastEditor { get; private set; }
        public EditorShotLaunch? LastShot { get; private set; }

        public Task<int> RunEditorAsync(EditorLaunch launch, CliIo io, CancellationToken ct = default)
        {
            LastEditor = launch;
            return Task.FromResult(0);
        }

        public Task<int> RunEditorShotAsync(EditorShotLaunch launch, CliIo io, CancellationToken ct = default)
        {
            LastShot = launch;
            return Task.FromResult(0);
        }
    }

    private sealed class FakeUpscalerAddon : IDesktopNativeAddon
    {
        public void SetEnv(string name, string? value) { }
        public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) { }
        public string LastError() => string.Empty;
        public string LastReason() => string.Empty;
        public DesktopAddonVersion GetVersion() => new("test", 1, "3.4", "0.11.26", true, "null", "null", "linux");
        public VulkanProbeResult ProbeVulkan() => new(true, "libvulkan.so.1", string.Empty, []);
        public UpscalerProbeReport ProbeUpscalers() => new("linux", UpscaleKind.Fsr3, [
            new NativeUpscalerProbeEntry(
                UpscaleKind.Fsr3, "fsr3", "AMD FSR 3",
                Available: true, Reason: string.Empty,
                LibraryName: "libffx_fsr3.so", LibraryPath: "/usr/lib/libffx_fsr3.so",
                HardwareMatch: true, JitterSign: 1, MipBiasOffset: -1.0, MvScaleMode: "pixels",
                Temporal: true, SupportsDynamicResolution: true, SupportsReactiveMask: true,
                SupportsExposureTexture: false, SupportsAutoExposure: false,
                SupportsSharpness: true, PreservesAlpha: false, RequiresCameraParams: true,
                HardwareDetails: string.Empty),
        ]);
        public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden) => throw new NotImplementedException();
        public bool DestroyWindow(string windowId) => false;
        public WindowMetricsInfo GetWindowMetrics(string windowId) => throw new NotImplementedException();
        public bool SetWindowSize(string windowId, int width, int height) => false;
        public bool MinimizeWindow(string windowId) => false;
        public bool ToggleMaximizeWindow(string windowId) => false;
        public bool RestoreWindow(string windowId) => false;
        public bool SetWindowFullscreen(string windowId, bool fullscreen) => false;
        public NativeWindowFlags GetWindowState(string windowId) => throw new NotImplementedException();
        public bool StartWindowDrag(string windowId, string mode) => false;
        public string GetClipboardText(string windowId) => string.Empty;
        public bool SetClipboardText(string windowId, string text) => false;
        public PollEventsResult PollEvents() => throw new NotImplementedException();
        public bool SetImeState(string windowId, HostImeState? state) => false;
        public bool SetCursor(string windowId, string cursor) => false;
        public bool SetPointerLock(string windowId, bool locked) => false;
        public void WaitEvents(double timeoutSeconds) { }
        public void PostEmptyEvent() { }
        public uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes) => 0u;
        public ulong CreateUpscalerContext(UpscalerContextCreateRequest request) => 1UL;
        public UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest request) => new(true, true, string.Empty);
        public bool DestroyUpscalerContext(ulong contextId) => true;
        public ulong AudioCreate(bool headlessNull) => 1UL;
        public void AudioDestroy(ulong handle) { }
        public int AudioGetState(ulong handle) => 1;
        public uint AudioGetSampleRate(ulong handle) => 48000u;
        public bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data) => true;
        public void AudioUnloadClip(ulong handle, uint clipId) { }
        public bool AudioPlayVoice(ulong handle, uint voiceId, uint clipId, float offsetSeconds, in AudioVoiceMix mix) => true;
        public void AudioUpdateVoices(ulong handle, ReadOnlySpan<AudioVoiceChange> changes) { }
        public void AudioStopVoice(ulong handle, uint voiceId) { }
        public void AudioSetRoom(ulong handle, uint room, ReadOnlySpan<float> left, ReadOnlySpan<float> right) { }
        public void AudioSetOutput(ulong handle, in AudioOutput output) { }
        public bool AudioRead(ulong handle, Span<float> both) => false;
    }
}
