using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Editor.I18n;
using Icicle.Host.Native;
using Xunit.Abstractions;

namespace Icicle.Cli.Tests;

public sealed class EditorCliTests : IDisposable
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;

    public EditorCliTests(ITestOutputHelper output)
    {
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-editor-cli-test-{Guid.NewGuid():N}");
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
            // Best-effort cleanup for test scratch directory.
        }
    }

    [Fact]
    public void EditorShotDefinesAll35LaunchStates()
    {
        Assert.Equal(35, Launch.EditorShotStates.Count);
        foreach (var state in Launch.EditorShotStates)
            Assert.True(EditorShot.HasState(state), $"Missing editor-shot state handler \"{state}\".");
    }

    [Fact]
    public async Task CliProjectSessionRoundTripsEditorFilesAndBrowsesDirectories()
    {
        var projectDir = CreateMinimalProject("session-proj");
        var files = CliProjectSession.ProjectFiles(projectDir);
        Assert.Equal(projectDir, files.Path);
        Assert.NotNull(files.Layout);
        Assert.NotNull(files.Hierarchy);
        Assert.NotNull(files.VfxGraph);
        Assert.NotNull(files.AnimGraph);
        Assert.NotNull(files.Assets);
        Assert.NotNull(files.Recovery);

        Assert.Null(await files.Layout!.ReadAsync());
        await files.Layout.WriteAsync("version = 3\n");
        Assert.Equal("version = 3\n", await files.Layout.ReadAsync());

        await files.Recovery!.WriteAsync("{\"dirty\":true}");
        Assert.Equal("{\"dirty\":true}", await files.Recovery.ReadAsync());
        await files.Recovery.RemoveAsync();
        Assert.Null(await files.Recovery.ReadAsync());

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { Root = projectDir },
            WatchCode = false,
            RequestFrame = static _ => { },
        });
        var session = new CliProjectSession(host, [], [], home: _tempRoot, allowReveal: false);

        var exists = await session.ExistsAsync([projectDir, Path.Combine(_tempRoot, "missing")]);
        Assert.Equal([true, false], exists);

        var browse = await session.BrowseAsync(_tempRoot);
        Assert.Contains(projectDir, browse.Folders);

        var err = await Assert.ThrowsAsync<IcicleError>(() =>
            session.CreateAsync(new NewProject("no-such-template", "demo", _tempRoot)));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Fact]
    public async Task CliProjectSessionForwardsOptionalPublishOptionsAndRejectsUnknownProfile()
    {
        var projectDir = CreateMinimalProject("session-pub-proj");
        await File.WriteAllTextAsync(Path.Combine(projectDir, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:gm00000001"
            startScene = "icicle.scene:sc00000001"
            assets = "assets"
            code = "src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        await File.WriteAllTextAsync(Path.Combine(projectDir, "src", "Game.cs.uid"), "id = \"gm00000001\"\n");
        await File.WriteAllTextAsync(Path.Combine(projectDir, "assets", "scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            """);

        string? capturedCsproj = null;
        string? capturedProgram = null;
        var cliOpts = new CliAppOptions
        {
            ProcessRunner = async (_, args, workDir, ct) =>
            {
                capturedCsproj = await File.ReadAllTextAsync(args[1], ct);
                capturedProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        };

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
        });
        await host.OpenProjectAsync(projectDir);
        var session = new CliProjectSession(host, [], [], home: _tempRoot, allowReveal: false, cliOptions: cliOpts);

        var outDir = Path.Combine(_tempRoot, "pub-out");
        var res = await session.PublishAsync(new PublishProjectRequest(
            Editor.PublishTarget.Web,
            outDir,
            Name: "ed-web",
            Bake: true,
            Profile: "aot",
            WasmThreads: true,
            IncludeFonts: true,
            Timestamp: 4000L));

        Assert.Equal(4000L, res.BuildTimestamp);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", capturedCsproj!);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", capturedCsproj!);
        Assert.Contains("<WasmEnableThreads>true</WasmEnableThreads>", capturedCsproj!);
        Assert.Contains("BuiltInFonts.Register();", capturedProgram!);
        Assert.True(File.Exists(Path.Combine(res.OutputDir, "worker.js")));
        Assert.True(File.Exists(Path.Combine(res.OutputDir, "icicle-text.wasm")));

        Assert.True(session.SupportsPatch);
        var patchDir = Path.Combine(_tempRoot, "patch-out");
        var patchRes = await session.PatchAsync(new PatchProjectRequest(
            OutPath: patchDir,
            Assets: ["assets/scenes/main.scene"],
            Timestamp: 5000L));
        Assert.Equal(5000L, patchRes.BuildTimestamp);
        Assert.True(File.Exists(patchRes.PackPath));
        await Assert.ThrowsAsync<IcicleError>(() => session.PatchAsync(new PatchProjectRequest(
            OutPath: patchDir,
            Assets: ["src/Game.cs"],
            Timestamp: 6000L)));

        var badWebSplit = await Assert.ThrowsAsync<IcicleError>(() => session.PublishAsync(new PublishProjectRequest(
            Editor.PublishTarget.Web,
            outDir,
            Name: "ed-web",
            Profile: "split")));
        Assert.Equal(IcicleErrorCodes.InvalidInput, badWebSplit.Code);

        var bad = await Assert.ThrowsAsync<IcicleError>(() => session.PublishAsync(new PublishProjectRequest(
            Editor.PublishTarget.Web,
            outDir,
            Name: "ed-web",
            Profile: "turbo")));
        Assert.Equal(IcicleErrorCodes.InvalidInput, bad.Code);
    }

    [Fact]
    public void EveryOfferedProjectTemplateShipsWithNameAndHintInEveryPublishedLocale()
    {
        var shipped = Icicle.IO.ProjectTemplateCopier.ListProjectTemplates(Path.Combine(Publish.FindRepoRoot(AppContext.BaseDirectory)!, "Templates"));
        Assert.NotEmpty(Launch.ProjectTemplates);
        foreach (var template in Launch.ProjectTemplates)
        {
            Assert.Contains(template.Slug, shipped);
            foreach (var messages in new[] { MessageCatalog.EnUs, MessageCatalog.ZhCn })
            {
                Assert.False(string.IsNullOrWhiteSpace(template.Name(messages)), template.Slug);
                Assert.False(string.IsNullOrWhiteSpace(template.Hint(messages)), template.Slug);
            }
        }
    }

    [Fact]
    public async Task DefaultTemplateRootsDiscoversBundledTemplatesOutsideRepoAndCreatesProject()
    {
        var fakeBundle = Path.Combine(_tempRoot, "standalone-bundle");
        var bundledTpl = Path.Combine(fakeBundle, "Templates");
        var templateDir = Path.Combine(bundledTpl, "3d");
        Directory.CreateDirectory(templateDir);
        await File.WriteAllTextAsync(Path.Combine(templateDir, "project.icicle"), "format = \"icicle.project@1\"\nname = \"Template3D\"\n");

        var roots = CliProjectSession.DefaultTemplateRoots(repoRootOverride: null, baseDirectory: fakeBundle, probeRepoRoot: false);
        Assert.Equal([bundledTpl], roots);
        Assert.Equal("3d", Assert.Single(CliProjectSession.StartTemplates(roots)).Slug);
        Assert.Empty(CliProjectSession.DefaultTemplateRoots(repoRootOverride: null, baseDirectory: Path.Combine(_tempRoot, "no-tpl"), probeRepoRoot: false));

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Paused = true,
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs { GamePath = null },
        });
        var session = new CliProjectSession(host, roots, CliProjectSession.StartTemplates(roots), home: _tempRoot, allowReveal: false);
        var outParent = Path.Combine(_tempRoot, "created");
        var created = await session.CreateAsync(new NewProject("3d", "my-game", outParent));
        Assert.Equal(Path.Combine(outParent, "my-game"), created);
        Assert.True(File.Exists(Path.Combine(outParent, "my-game", "project.icicle")));
    }

    [Fact]
    public async Task HostWindowAndWindowControlAcceptEditorPayloadsWithoutAppIdOrWindow()
    {
        var actions = new List<string>();
        var nw = new NativeWindowBridge
        {
            Window = _ => ValueTask.FromResult<JsonNode?>(new JsonObject
            {
                ["width"] = 1280.0,
                ["height"] = 720.0,
                ["scaleFactor"] = 1.0,
                ["maximized"] = false,
                ["minimized"] = false,
                ["fullscreen"] = false,
                ["focused"] = true,
            }),
            WindowControl = p =>
            {
                actions.Add(p["action"]!.GetValue<string>());
                return ValueTask.FromResult<JsonNode?>(new JsonObject { ["done"] = true });
            },
            SetInputFocus = _ => ValueTask.FromResult<JsonNode?>(null),
        };

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Paused = true,
            WatchCode = false,
            RequestFrame = static _ => { },
            NativeWindow = nw,
            Launch = new AppLaunchInputs { GamePath = null },
        });

        var client = new ProtocolClient(host.Connect("main"));
        // Exact payloads sent by EditorPlugin.ReadWindowAsync, HandleWindowControl, app.quit, and GameViewPanel.
        var win = (await client.CallAsync("host.window", new JsonObject()))!.AsObject();
        Assert.False(win["maximized"]!.GetValue<bool>());

        var moved = (await client.CallAsync("host.window_control", new JsonObject { ["action"] = "start_move" }))!.AsObject();
        Assert.True(moved["done"]!.GetValue<bool>());

        var resized = (await client.CallAsync("host.window_control", new JsonObject { ["action"] = "start_resize", ["edge"] = "se" }))!.AsObject();
        Assert.True(resized["done"]!.GetValue<bool>());

        // Explicit appId/window callers remain accepted; missing action still fails closed.
        await client.CallAsync("host.window_control", new JsonObject { ["appId"] = "main", ["window"] = "main", ["action"] = "minimize" });
        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.window_control", new JsonObject()));
        Assert.Equal(["start_move", "start_resize", "minimize"], actions);
    }

    [Fact]
    public async Task EditorServeExposesEditorAndMainRpcsWith208CommandsAndCleansEndpointOnClose()
    {
        var prevBoundaries = Environment.GetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES");
        Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", "1");
        try
        {
            var projectDir = CreateMinimalProject("serve-proj");
            await File.WriteAllTextAsync(Path.Combine(projectDir, "assets", "scenes", "main.scene"), """
                format = "icicle.scene@1"

                [components]
                "icicle.Camera" = 1
                "icicle.Transform" = 1

                [[entities]]
                id = "camera"

                [entities.components."icicle.Camera"]
                path = "icicle.forwardPlus"

                [entities.components."icicle.Transform"]
                translation = [0.0, 1.5, 4.0]
                """);
            var configDir = Path.Combine(_tempRoot, "cfg");
            Directory.CreateDirectory(configDir);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var stdout = new StringWriter();
            var stderr = new SignalLineWriter();
            var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            stderr.LineWritten += line =>
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject obj &&
                        obj["url"] is JsonValue jv &&
                        jv.TryGetValue<string>(out var url) &&
                        !string.IsNullOrEmpty(url))
                    {
                        urlTcs.TrySetResult(url);
                    }
                }
                catch
                {
                    // Ignore non-JSON log lines.
                }
            };

            var runTask = CliApp.RunAsync(
                ["editor", projectDir, "--serve", "--http", "127.0.0.1:0", "--adapter", "software"],
                new CliIo(stdout, stderr),
                new CliAppOptions { ConfigDir = configDir },
                cts.Token);

            var completed = await Task.WhenAny(urlTcs.Task, runTask);
            if (completed == runTask)
            {
                var earlyCode = await runTask;
                Assert.Fail($"icicle editor --serve exited early ({earlyCode}): stdout={stdout} stderr={stderr.Dump()}");
            }

            var baseUrl = (await urlTcs.Task).TrimEnd('/');
            var editorUrl = baseUrl.EndsWith("/__icicle/rpc", StringComparison.Ordinal)
                ? $"{baseUrl}/editor"
                : $"{baseUrl}/__icicle/rpc/editor";
            var mainUrl = baseUrl.EndsWith("/__icicle/rpc", StringComparison.Ordinal)
                ? $"{baseUrl}/main"
                : $"{baseUrl}/__icicle/rpc/main";

            var endpointFile = Path.Combine(projectDir, ".icicle", "endpoint.json");
            Assert.True(File.Exists(endpointFile), $"Expected endpoint file at {endpointFile}.");

            var editorClient = new ProtocolClient(HttpRpcClient.ConnectHttp(editorUrl));
            var mainClient = new ProtocolClient(HttpRpcClient.ConnectHttp(mainUrl));

            var mainInfo = (await mainClient.CallAsync("app.info", new JsonObject()))!.AsObject();
            Assert.NotNull(mainInfo);

            var commands = (await editorClient.CallAsync("editor.commands", new JsonObject()))!.AsArray();
            Assert.Equal(220, commands.Count);

            var state = (await editorClient.CallAsync("editor.state", new JsonObject()))!.AsObject();
            Assert.Equal("glacier", state["theme"]!.AsObject()["active"]!.GetValue<string>());

            await editorClient.CallAsync("editor.run_command", new JsonObject
            {
                ["id"] = "view.theme",
                ["args"] = new JsonObject { ["theme"] = "basalt", ["persist"] = false },
            });
            var afterTheme = (await editorClient.CallAsync("editor.state", new JsonObject()))!.AsObject();
            Assert.Equal("basalt", afterTheme["theme"]!.AsObject()["active"]!.GetValue<string>());

            var uiTree = (await editorClient.CallAsync("editor.ui_tree", new JsonObject { ["depth"] = 2 }))!.AsObject();
            Assert.NotEmpty(uiTree["nodes"]!.AsArray());

            // The Viewport's first frame shows the Ground Grid on the real main App.
            JsonNode? mainWindow = null;
            for (var i = 0; i < 200 && mainWindow?["grid"] is null; i++)
            {
                var info = (await mainClient.CallAsync("render.view_info", new JsonObject()))!.AsObject();
                mainWindow = info["windows"]!.AsArray().FirstOrDefault(static w => w!["id"]!.GetValue<string>() == "main");
                if (mainWindow?["grid"] is null) await Task.Delay(50, cts.Token);
            }
            Assert.Equal("xz", mainWindow?["grid"]?["plane"]?.GetValue<string>());

            // During Play the Scene view is the Play App's own viewport Window; the Game View's main keeps the game camera.
            await editorClient.CallAsync("app.pause", new JsonObject());
            for (var i = 0; i < 100; i++)
            {
                await editorClient.CallAsync("app.step", new JsonObject { ["dt"] = 0.3 });
                var viewport = (await editorClient.CallAsync("editor.state", new JsonObject()))!["viewports"]![0]!;
                if (viewport["camera"] is not null) break;
                await Task.Delay(20, cts.Token);
            }
            await editorClient.CallAsync("editor.run_command", new JsonObject { ["id"] = "play.toggle" });
            var playClient = new ProtocolClient(HttpRpcClient.ConnectHttp(mainUrl[..^"main".Length] + "play"));
            await playClient.CallAsync("app.pause", new JsonObject());
            JsonArray? playWindows = null;
            for (var i = 0; i < 100; i++)
            {
                await playClient.CallAsync("app.step", new JsonObject());
                await editorClient.CallAsync("app.step", new JsonObject { ["dt"] = 0.3 });
                playWindows = (await playClient.CallAsync("render.view_info", new JsonObject()))!["windows"]!.AsArray();
                if (playWindows.Any(static w => w!["id"]!.GetValue<string>() == "viewport" && w["overridden"]!.GetValue<bool>())) break;
                await Task.Delay(20, cts.Token);
            }
            JsonNode PlayWindow(string id) => playWindows!.Single(w => w!["id"]!.GetValue<string>() == id)!;
            Assert.False(PlayWindow("main")["overridden"]!.GetValue<bool>());
            Assert.True(PlayWindow("viewport")["overridden"]!.GetValue<bool>());
            // Play brings the Game tab forward over the Scene tab, so only main draws.
            Assert.False(PlayWindow("viewport")["enabled"]!.GetValue<bool>());
            Assert.True(PlayWindow("main")["enabled"]!.GetValue<bool>());

            await editorClient.CallAsync("editor.run_command", new JsonObject { ["id"] = "panel.focus.viewport" });
            await editorClient.CallAsync("app.step", new JsonObject { ["dt"] = 0.3 });
            playWindows = (await playClient.CallAsync("render.view_info", new JsonObject()))!["windows"]!.AsArray();
            Assert.True(PlayWindow("viewport")["enabled"]!.GetValue<bool>());
            Assert.False(PlayWindow("main")["enabled"]!.GetValue<bool>());

            await cts.CancelAsync();
            var exitCode = await runTask;
            Assert.Equal(0, exitCode);
            Assert.False(File.Exists(endpointFile), "Expected .icicle/endpoint.json to be removed after shutdown.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", prevBoundaries);
        }
    }

    [Fact]
    public async Task AnHttpClientThatPausedTheServedEditorGetsEditorRunCommandRepliesWithoutStepping()
    {
        var projectDir = CreateMinimalProject("serve-paused-proj");
        var configDir = Path.Combine(_tempRoot, "cfg-paused");
        Directory.CreateDirectory(configDir);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stderr = new SignalLineWriter();
        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        stderr.LineWritten += line =>
        {
            if (line.StartsWith('{') && JsonNode.Parse(line)?["url"]?.GetValue<string>() is { Length: > 0 } url)
                urlTcs.TrySetResult(url);
        };
        var runTask = CliApp.RunAsync(
            ["editor", projectDir, "--serve", "--http", "127.0.0.1:0", "--adapter", "software"],
            new CliIo(new StringWriter(), stderr),
            new CliAppOptions { ConfigDir = configDir },
            cts.Token);
        if (await Task.WhenAny(urlTcs.Task, runTask) == runTask)
            Assert.Fail($"icicle editor --serve exited early ({await runTask}): {stderr.Dump()}");
        var editor = new ProtocolClient(HttpRpcClient.ConnectHttp($"{(await urlTcs.Task).TrimEnd('/')}/editor"));

        await editor.CallAsync("app.pause", new JsonObject(), cts.Token);
        var frame = (await editor.CallAsync("app.info", new JsonObject(), cts.Token))!["frame"]!.GetValue<uint>();
        // Every reply arrives without a Step, and no call meets the Editor in the middle of a frame.
        foreach (var theme in new[] { "basalt", "glacier-light", "glacier", "basalt" })
        {
            await editor.CallAsync("editor.run_command", new JsonObject
            {
                ["id"] = "view.theme",
                ["args"] = new JsonObject { ["theme"] = theme, ["persist"] = false },
            }, cts.Token);
            var state = (await editor.CallAsync("editor.state", new JsonObject(), cts.Token))!;
            Assert.Equal(theme, state["theme"]!["active"]!.GetValue<string>());
            var info = (await editor.CallAsync("app.info", new JsonObject(), cts.Token))!;
            Assert.True(info["paused"]!.GetValue<bool>());
            Assert.Equal(frame, info["frame"]!.GetValue<uint>());
        }

        await cts.CancelAsync();
        Assert.Equal(0, await runTask);
    }

    [Fact]
    public async Task AStdioClientOfAHeadlessEditorWithoutHttpSeesThePausedMainRedrawAfterAWriteWithoutStepping()
    {
        var projectDir = CreateMinimalProject("serve-stdio-proj");
        var configDir = Path.Combine(_tempRoot, "cfg-stdio");
        Directory.CreateDirectory(configDir);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stdin = new LineFeed();
        var stdout = new SignalLineWriter();
        var replies = new ConcurrentDictionary<string, TaskCompletionSource<string?>>();
        stdout.LineWritten += line =>
        {
            if (JsonNode.Parse(line)?["id"]?.ToJsonString() is { } id && replies.TryRemove(id, out var reply))
                reply.TrySetResult(line);
        };
        // icicle editor --serve always serves HTTP; a launch without it serves main over standard input and output.
        var launch = await Launch.ParseEditorAsync([projectDir, "--serve", "--adapter", "software"], configDir, cts.Token);
        var runTask = new DefaultEditorCommandRunner(new CliAppOptions { ConfigDir = configDir })
            .RunEditorAsync(launch with { Http = null }, new CliIo(stdout, new StringWriter(), stdin), cts.Token);
        var main = new ProtocolClient((message, ct) =>
        {
            var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => reply.TrySetCanceled(ct));
            replies[JsonNode.Parse(message)!["id"]!.ToJsonString()] = reply;
            stdin.Send(message);
            return reply.Task;
        });

        await main.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "spawned",
                ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject() },
            }),
        }, cts.Token);
        // The write asks the paused main for a Redraw, and the runner's App Thread runs it without app.step.
        JsonNode? pick = new JsonObject { ["stale"] = true };
        for (var i = 0; i < 200 && pick?["stale"] is not null; i++)
        {
            pick = await main.CallAsync("render.pick", new JsonObject { ["x"] = 0, ["y"] = 0 }, cts.Token);
            if (pick?["stale"] is not null) await Task.Delay(50, cts.Token);
        }
        Assert.Null(pick?["stale"]);

        stdin.End();
        Assert.Equal(0, await runTask);
    }

    [Fact]
    public async Task EditorServeReadOnlyStartsAndEnforcesInitialCodeDirOnPatch()
    {
        var projectDir = CreateMinimalProject("serve-ro-proj");
        var configDir = Path.Combine(_tempRoot, "cfg-ro");
        Directory.CreateDirectory(configDir);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var stdout = new StringWriter();
        var stderr = new SignalLineWriter();
        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        stderr.LineWritten += line =>
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj &&
                    obj["url"] is JsonValue jv &&
                    jv.TryGetValue<string>(out var url) &&
                    !string.IsNullOrEmpty(url))
                {
                    urlTcs.TrySetResult(url);
                }
            }
            catch { }
        };

        var runTask = CliApp.RunAsync(
            ["editor", projectDir, "--serve", "--read-only", "--http", "127.0.0.1:0", "--adapter", "software"],
            new CliIo(stdout, stderr),
            new CliAppOptions { ConfigDir = configDir },
            cts.Token);

        var completed = await Task.WhenAny(urlTcs.Task, runTask);
        if (completed == runTask)
        {
            var earlyCode = await runTask;
            Assert.Fail($"icicle editor --serve --read-only exited early ({earlyCode}): stdout={stdout} stderr={stderr.Dump()}");
        }

        var baseUrl = (await urlTcs.Task).TrimEnd('/');
        var mainUrl = baseUrl.EndsWith("/__icicle/rpc", StringComparison.Ordinal) ? $"{baseUrl}/main" : $"{baseUrl}/__icicle/rpc/main";
        var editorUrl = baseUrl.EndsWith("/__icicle/rpc", StringComparison.Ordinal) ? $"{baseUrl}/editor" : $"{baseUrl}/__icicle/rpc/editor";
        var mainClient = new ProtocolClient(HttpRpcClient.ConnectHttp(mainUrl));
        var editorClient = new ProtocolClient(HttpRpcClient.ConnectHttp(editorUrl));

        Assert.NotNull(await mainClient.CallAsync("app.info", new JsonObject()));
        var stepErr = await Assert.ThrowsAsync<IcicleError>(() => mainClient.CallAsync("app.step", new JsonObject()));
        Assert.Equal(IcicleErrorCodes.Forbidden, stepErr.Code);

        // Also verify initial Editor open passes CodeDir so project.patch rejects non-.cs paths under Src/.
        await cts.CancelAsync();
        Assert.Equal(0, await runTask);

        using var rwCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var rwErr = new SignalLineWriter();
        var rwUrlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rwErr.LineWritten += line =>
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj &&
                    obj["url"] is JsonValue jv &&
                    jv.TryGetValue<string>(out var url) &&
                    !string.IsNullOrEmpty(url))
                {
                    rwUrlTcs.TrySetResult(url);
                }
            }
            catch { }
        };
        var rwTask = CliApp.RunAsync(
            ["editor", projectDir, "--serve", "--http", "127.0.0.1:0", "--adapter", "software"],
            new CliIo(new StringWriter(), rwErr),
            new CliAppOptions { ConfigDir = configDir },
            rwCts.Token);
        var rwBase = (await rwUrlTcs.Task).TrimEnd('/');
        var rwEditorUrl = rwBase.EndsWith("/__icicle/rpc", StringComparison.Ordinal) ? $"{rwBase}/editor" : $"{rwBase}/__icicle/rpc/editor";
        var rwEditor = new ProtocolClient(HttpRpcClient.ConnectHttp(rwEditorUrl));
        var patchErr = await Assert.ThrowsAsync<IcicleError>(() => rwEditor.CallAsync("editor.run_command", new JsonObject
        {
            ["id"] = "project.patch",
            ["args"] = new JsonObject
            {
                ["outPath"] = Path.Combine(_tempRoot, "patch-out"),
                ["assets"] = new JsonArray("Src/helper.txt"),
            },
        }));
        Assert.Contains("Src", patchErr.Message, StringComparison.OrdinalIgnoreCase);

        await rwCts.CancelAsync();
        Assert.Equal(0, await rwTask);
    }

    [Theory]
    [InlineData("lantern-trail", "play-viewport")]
    [InlineData("cliff-gate", "play")]
    public async Task PlayableTemplatesCanEnterPlayFromAnEditorSnapshot(string template, string state)
    {
        var output = Path.Combine(_tempRoot, "shots");
        var project = Path.Combine(_tempRoot, "Sample");
        var options = new CliAppOptions { ConfigDir = Path.Combine(_tempRoot, "settings") };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var io = new CliIo(stdout, stderr);
        var created = await CliApp.RunAsync(["new", project, "--template", template], io, options);
        Assert.True(created == 0, stdout + stderr.ToString());
        stdout.GetStringBuilder().Clear();
        var result = await CliApp.RunAsync(["editor-shot", project, "--out", output, "--theme", "glacier",
            "--state", state, "--size", "960x640", "--adapter", "software"], io, options);
        Assert.True(result == 0, stdout + stderr.ToString());
        Assert.True(File.Exists(Path.Combine(output, $"glacier-{state}.png")));
    }

    [Fact]
    public async Task EditorShotDemoRendersDefaultAndSelectedPngsWithLlvmpipeAndLeavesNoTempDirs()
    {
        var prevBoundaries = Environment.GetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES");
        Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", "1");
        var beforeTemp = SnapshotEditorShotTempDirs();
        try
        {
            var outDir = Path.Combine(_tempRoot, "shots");
            var configDir = Path.Combine(_tempRoot, "shot-cfg");
            Directory.CreateDirectory(configDir);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exitCode = await CliApp.RunAsync(
                [
                    "editor-shot", "--demo",
                    "--out", outDir,
                    "--theme", "glacier",
                    "--state", "default,selected",
                    "--size", "1280x720",
                    "--adapter", "software",
                ],
                new CliIo(stdout, stderr),
                new CliAppOptions { ConfigDir = configDir });

            Assert.True(exitCode == 0, $"editor-shot failed (exit {exitCode}): stdout={stdout} stderr={stderr}");
            var payload = JsonNode.Parse(stdout.ToString())!.AsObject();
            Assert.True(payload["ok"]!.GetValue<bool>());
            var shots = payload["shots"]!.AsArray();
            Assert.Equal(2, shots.Count);
            Assert.Contains("cube", shots[1]!.AsObject()["selection"]!.AsArray().Select(static n => n!.GetValue<string>()));

            var defaultPath = Path.Combine(outDir, "glacier-default.png");
            var selectedPath = Path.Combine(outDir, "glacier-selected.png");
            Assert.True(File.Exists(defaultPath));
            Assert.True(File.Exists(selectedPath));

            var defaultBytes = await File.ReadAllBytesAsync(defaultPath);
            var selectedBytes = await File.ReadAllBytesAsync(selectedPath);
            Assert.True(defaultBytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature));
            Assert.True(selectedBytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature));

            var defImg = NativePng.Decode(defaultBytes);
            var selImg = NativePng.Decode(selectedBytes);
            Assert.Equal(1280, defImg.Width);
            Assert.Equal(720, defImg.Height);
            Assert.Equal(1280, selImg.Width);
            Assert.Equal(720, selImg.Height);

            var defStats = AnalyzePixels(defImg);
            var selStats = AnalyzePixels(selImg);
            var diffPixels = CountDifferingPixels(defImg, selImg);
            _output.WriteLine($"glacier-default.png: {defImg.Width}x{defImg.Height}, {defaultBytes.Length} bytes, nonBlack={defStats.NonBlack}, uniqueRgb={defStats.UniqueColors}, meanLuma={defStats.MeanLuma:F1}");
            _output.WriteLine($"glacier-selected.png: {selImg.Width}x{selImg.Height}, {selectedBytes.Length} bytes, nonBlack={selStats.NonBlack}, uniqueRgb={selStats.UniqueColors}, meanLuma={selStats.MeanLuma:F1}, diffPixels={diffPixels}");

            Assert.True(defStats.NonBlack > 100_000, $"Expected rich non-black pixels, got {defStats.NonBlack}.");
            Assert.True(defStats.UniqueColors > 128, $"Expected diverse rendered colors, got {defStats.UniqueColors}.");
            Assert.True(selStats.NonBlack > 100_000, $"Expected rich non-black pixels, got {selStats.NonBlack}.");
            Assert.True(selStats.UniqueColors > 128, $"Expected diverse rendered colors, got {selStats.UniqueColors}.");
            Assert.True(diffPixels > 100, $"Expected selected state to differ visually from default, got {diffPixels} differing pixels.");

            var afterTemp = SnapshotEditorShotTempDirs();
            Assert.Empty(afterTemp.Except(beforeTemp, StringComparer.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", prevBoundaries);
        }
    }

    private string CreateMinimalProject(string name)
    {
        var root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "scenes"));
        File.WriteAllText(Path.Combine(root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:src/Game.cs"
            startScene = "icicle.scene:assets/scenes/main.scene"
            assets = "assets"
            code = "src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        File.WriteAllText(Path.Combine(root, "src", "Game.cs"), """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.test");
            }
            """);
        File.WriteAllText(Path.Combine(root, "assets", "scenes", "main.scene"), """
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1

            [[entities]]
            id = "cube"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.5, 0.0]
            """);
        return root;
    }

    private static HashSet<string> SnapshotEditorShotTempDirs() =>
        Directory.EnumerateDirectories(Path.GetTempPath(), "icicle-editor-shot-*")
            .ToHashSet(StringComparer.Ordinal);

    private static (int NonBlack, int UniqueColors, double MeanLuma) AnalyzePixels(RgbaImage image)
    {
        var px = image.Data;
        var nonBlack = 0;
        var colors = new HashSet<int>();
        double lumaSum = 0.0;
        for (var i = 0; i < px.Length; i += 4)
        {
            var r = px[i];
            var g = px[i + 1];
            var b = px[i + 2];
            if (r > 2 || g > 2 || b > 2) nonBlack++;
            if (colors.Count < 4096)
                colors.Add((r << 16) | (g << 8) | b);
            lumaSum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }
        var total = Math.Max(1, image.Width * image.Height);
        return (nonBlack, colors.Count, lumaSum / total);
    }

    private static int CountDifferingPixels(RgbaImage a, RgbaImage b)
    {
        var pa = a.Data;
        var pb = b.Data;
        var diff = 0;
        for (var i = 0; i < pa.Length; i += 4)
        {
            if (pa[i] != pb[i] || pa[i + 1] != pb[i + 1] || pa[i + 2] != pb[i + 2])
                diff++;
        }
        return diff;
    }

    // Standard input that waits for each line, like a client's pipe.
    private sealed class LineFeed : TextReader
    {
        private readonly System.Threading.Channels.Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public void Send(string line) => _lines.Writer.TryWrite(line);

        public void End() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    private sealed class SignalLineWriter : TextWriter
    {
        private readonly StringBuilder _current = new();
        private readonly ConcurrentQueue<string> _lines = new();
        private readonly Lock _gate = new();

        public event Action<string>? LineWritten;
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            string? completed = null;
            lock (_gate)
            {
                if (value == '\n')
                {
                    completed = _current.ToString().TrimEnd('\r');
                    _current.Clear();
                    _lines.Enqueue(completed);
                }
                else
                {
                    _current.Append(value);
                }
            }
            if (completed is not null) LineWritten?.Invoke(completed);
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            foreach (var ch in value) Write(ch);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }

        public string Dump() => string.Join('\n', _lines);
    }
}
