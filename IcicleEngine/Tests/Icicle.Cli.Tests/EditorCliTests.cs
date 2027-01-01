using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Editor.I18n;
using Icicle.Host.Native;
using Icicle.UI.Icons;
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
    public void EditorShotDefinesAllLaunchStates()
    {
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
        var session = new CliProjectSession(host, null, home: _tempRoot, allowReveal: false);

        var exists = await session.ExistsAsync([projectDir, Path.Combine(_tempRoot, "missing")]);
        Assert.Equal([true, false], exists);

        var browse = await session.BrowseAsync(_tempRoot);
        Assert.Contains(projectDir, browse.Folders);

        var err = await Assert.ThrowsAsync<IcicleError>(() =>
            session.CreateAsync(new NewProject(new("no-such-template", IconName.Mesh), "demo", _tempRoot)));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Fact]
    public async Task CliProjectSessionForwardsOptionalPublishOptionsAndRejectsUnknownProfile()
    {
        var projectDir = CreateMinimalProject("session-pub-proj");
        await File.WriteAllTextAsync(Path.Combine(projectDir, "project.icicle"), TestProject.Manifest("gm00000001", startScene: "sc00000001", assets: "assets", code: "src"));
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
            Launch = new(),
            WatchCode = false,
            RequestFrame = static _ => { },
        });
        await host.OpenProjectAsync(projectDir);
        var session = new CliProjectSession(host, null, home: _tempRoot, allowReveal: false, cliOptions: cliOpts);

        var outDir = Path.Combine(_tempRoot, "pub-out");
        var web = new PublishProjectRequest { Target = PublishTarget.Web, OutDir = outDir, Name = "ed-web" };
        var res = await session.PublishAsync(web with { WasmThreads = true, DevConsole = true, BuildTimestamp = 4000L });

        Assert.Equal(4000L, res.BuildTimestamp);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", capturedCsproj!);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", capturedCsproj!);
        Assert.Contains("<WasmEnableThreads>true</WasmEnableThreads>", capturedCsproj!);
        Assert.Contains("BuiltInFonts.Register();", capturedProgram!);
        Assert.Contains("DevConsolePlugin.Instance,", capturedProgram!);
        Assert.True(File.Exists(Path.Combine(res.OutputDir, "worker.js")));
        Assert.True(File.Exists(Path.Combine(res.OutputDir, "icicle-text.wasm")));

        Assert.True(session.SupportsPatch);
        var patchDir = Path.Combine(_tempRoot, "patch-out");
        var patch = new PatchProjectRequest { OutPath = patchDir, IncludeAssets = ["assets/scenes/main.scene"], BuildTimestamp = 5000L };
        var patchRes = await session.PatchAsync(patch);
        Assert.Equal(5000L, patchRes.BuildTimestamp);
        Assert.True(File.Exists(patchRes.PackPath));
        await Assert.ThrowsAsync<IcicleError>(() => session.PatchAsync(patch with { IncludeAssets = ["src/Game.cs"], BuildTimestamp = 6000L }));

        var badWebSplit = await Assert.ThrowsAsync<IcicleError>(() => session.PublishAsync(web with { Profile = PublishProfile.Split }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, badWebSplit.Code);
    }

    [Fact]
    public void TheFlagsOfPublishAndPatchAskForWhatTheArgumentsOfTheEditorAskFor()
    {
        static void Same<T>(RequestSettings<T> settings, IReadOnlyList<FlagSpec> flags, string[] line, string args)
        {
            var given = JsonNode.Parse(args)!.AsObject();
            // Neither leaves one out.
            Assert.Equal(flags.Select(static flag => $"--{flag.Name}").Order(), line.Where(static word => word.StartsWith("--", StringComparison.Ordinal)).Order());
            Assert.Equal(settings.Schema["properties"]!.AsObject().Select(static property => property.Key).Order(), given.Select(static arg => arg.Key).Order());
            Assert.Null(JsonSchemaValidator.Validate(given, settings.Schema));

            var asked = settings.ArgsOf(RequestFlags.Read(settings, CliFlagParser.ParseArgs(line, flags)));
            Assert.True(JsonNode.DeepEquals(given, asked), asked.ToJsonString());
            Assert.True(JsonNode.DeepEquals(given, settings.ArgsOf(settings.Of(given))));
        }

        Same(PublishProjectRequest.Settings, Launch.PublishFlags,
            ["--target", "ios", "--profile", "split", "--out", "o", "--name", "n", "--timestamp", "7", "--rid", "win-x64", "--no-bake",
                "--wasm-threads", "--include-fonts", "--dev-console", "--no-splash", "--no-crash-recordings"],
            """
            {
              "target": "ios", "profile": "split", "outDir": "o", "name": "n", "timestamp": 7, "rid": "win-x64", "bake": false,
              "wasmThreads": true, "includeFonts": true, "devConsole": true, "splash": false, "crashRecordings": false
            }
            """);
        Same(PatchProjectRequest.Settings, Launch.PatchFlags,
            ["--base", "b", "--out", "o", "--asset", "Assets/a.png", "--assembly", "A.dll", "--delete", "B.dll", "--timestamp", "7", "--name", "n", "--assets-only"],
            """
            {
              "basePath": "b", "outPath": "o", "assets": ["Assets/a.png"], "assemblies": ["A.dll"], "delete": ["B.dll"], "timestamp": 7,
              "name": "n", "assetsOnly": true
            }
            """);
    }

    [Fact]
    public void EveryTemplateAndExampleInTheCheckoutIsOfferedWithNameAndHintInEveryPublishedLocale()
    {
        var root = Publish.FindRepoRoot(AppContext.BaseDirectory)!;
        var offered = CliProjectSession.OfferedUnder(root);
        foreach (var (folder, listed) in new[] { ("Templates", Launch.Templates), ("Examples", Launch.Examples) })
        {
            Assert.NotEmpty(listed);
            Assert.Equal(
                Icicle.Host.Native.ProjectTemplateCopier.ListProjectTemplates(Path.Combine(root, folder)),
                listed.Select(static p => p.Slug).Order(StringComparer.Ordinal));
            Assert.All(listed, project => Assert.Contains(project, offered));
        }
        foreach (var project in offered)
        {
            foreach (var messages in new[] { MessageCatalog.EnUs, MessageCatalog.ZhCn })
            {
                Assert.False(string.IsNullOrWhiteSpace(project.Name(messages)), project.Slug);
                Assert.False(string.IsNullOrWhiteSpace(project.Hint(messages)), project.Slug);
            }
        }
    }

    [Fact]
    public async Task TemplatesAndExamplesBesideTheExecutableAreOfferedWithoutARepository()
    {
        var bundle = Path.Combine(_tempRoot, "standalone-bundle");
        foreach (var project in new[] { "Templates/3d", "Examples/Crowd" })
        {
            Directory.CreateDirectory(Path.Combine(bundle, project));
            await File.WriteAllTextAsync(Path.Combine(bundle, project, "project.icicle"), "format = \"icicle.project@1\"\n");
        }

        var root = CliProjectSession.OfferedRoot(repoRootOverride: null, baseDirectory: bundle, probeRepoRoot: false);
        Assert.Equal(bundle, root);
        Assert.Equal(["3d", "crowd"], CliProjectSession.OfferedUnder(root).Select(static p => p.Slug));
        Assert.Null(CliProjectSession.OfferedRoot(repoRootOverride: null, baseDirectory: Path.Combine(_tempRoot, "no-tpl"), probeRepoRoot: false));
        Assert.Empty(CliProjectSession.OfferedUnder(null));

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Paused = true,
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs { GamePath = null },
        });
        var session = new CliProjectSession(host, root, home: _tempRoot, allowReveal: false);
        var outParent = Path.Combine(_tempRoot, "created");
        foreach (var from in session.Offered)
        {
            Assert.Equal(Path.Combine(outParent, from.Slug), await session.CreateAsync(new NewProject(from, from.Slug, outParent)));
            Assert.True(File.Exists(Path.Combine(outParent, from.Slug, "project.icicle")));
        }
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
                actions.Add(p.String("action"));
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

        await client.CallAsync("host.window_control", new JsonObject { ["action"] = "minimize" });
        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.window_control", new JsonObject()));
        Assert.Equal(["start_move", "start_resize", "minimize"], actions);
    }

    [Fact]
    public async Task EditorServeExposesEditorAndMainRpcsWithItsCommandsAndCleansEndpointOnClose()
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

            var endpointFile = Path.Combine(projectDir, ".icicle", "endpoint.json");
            await WhileServingAsync(projectDir, configDir, [], async connect =>
            {
                Assert.True(File.Exists(endpointFile), $"Expected endpoint file at {endpointFile}.");

                var editorClient = connect("editor");
                var mainClient = connect("main");

                var mainInfo = (await mainClient.CallAsync("app.info", new JsonObject()))!.AsObject();
                Assert.NotNull(mainInfo);

                var commands = (await editorClient.CallAsync("editor.commands", new JsonObject()))!.AsArray();
                Assert.Equal(
                    MessageCatalog.EnUs.KeyOrder("descriptions").Order(StringComparer.Ordinal),
                    commands.Select(static c => c!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));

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
                    if (mainWindow?["grid"] is null) await Task.Delay(50);
                }
                Assert.Equal("xz", mainWindow?["grid"]?["plane"]?.GetValue<string>());

                // During Play the Scene view is the Play App's own viewport Window; the Game View's main keeps the game camera.
                await editorClient.CallAsync("app.pause", new JsonObject());
                for (var i = 0; i < 100; i++)
                {
                    await editorClient.CallAsync("app.step", new JsonObject { ["dt"] = 0.3 });
                    var viewport = (await editorClient.CallAsync("editor.state", new JsonObject()))!["viewports"]![0]!;
                    if (viewport["camera"] is not null) break;
                    await Task.Delay(20);
                }
                await editorClient.CallAsync("editor.run_command", new JsonObject { ["id"] = "play.toggle" });
                var playClient = connect("play");
                await playClient.CallAsync("app.pause", new JsonObject());
                JsonArray? playWindows = null;
                for (var i = 0; i < 100; i++)
                {
                    await playClient.CallAsync("app.step", new JsonObject());
                    await editorClient.CallAsync("app.step", new JsonObject { ["dt"] = 0.3 });
                    playWindows = (await playClient.CallAsync("render.view_info", new JsonObject()))!["windows"]!.AsArray();
                    if (playWindows.Any(static w => w!["id"]!.GetValue<string>() == "viewport" && w["overridden"]!.GetValue<bool>())) break;
                    await Task.Delay(20);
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
            });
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
        await WhileServingAsync(projectDir, configDir, [], async connect =>
        {
            var editor = connect("editor");
            await editor.CallAsync("app.pause", new JsonObject());
            var frame = (await editor.CallAsync("app.info", new JsonObject()))!["frame"]!.GetValue<uint>();
            // Every reply arrives without a Step, and no call meets the Editor in the middle of a frame.
            foreach (var theme in new[] { "basalt", "glacier-light", "glacier", "basalt" })
            {
                await editor.CallAsync("editor.run_command", new JsonObject
                {
                    ["id"] = "view.theme",
                    ["args"] = new JsonObject { ["theme"] = theme, ["persist"] = false },
                });
                var state = (await editor.CallAsync("editor.state", new JsonObject()))!;
                Assert.Equal(theme, state["theme"]!["active"]!.GetValue<string>());
                var info = (await editor.CallAsync("app.info", new JsonObject()))!;
                Assert.True(info["paused"]!.GetValue<bool>());
                Assert.Equal(frame, info["frame"]!.GetValue<uint>());
            }
        });
    }

    [Fact]
    public async Task AnHttpClientOfAServedEditorSeesThePausedMainRedrawAfterAWriteWithoutStepping()
    {
        var projectDir = CreateMinimalProject("serve-redraw-proj");
        var configDir = Path.Combine(_tempRoot, "cfg-redraw");
        Directory.CreateDirectory(configDir);
        await WhileServingAsync(projectDir, configDir, [], async connect =>
        {
            var main = connect("main");
            await main.CallAsync("world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "spawn",
                    ["sceneId"] = "spawned",
                    ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject() },
                }),
            });
            // The write asks the paused main for a Redraw, and the runner's App Thread runs it without app.step.
            JsonNode? pick = new JsonObject { ["stale"] = true };
            for (var i = 0; i < 200 && pick?["stale"] is not null; i++)
            {
                pick = await main.CallAsync("render.pick", new JsonObject { ["x"] = 0, ["y"] = 0 });
                if (pick?["stale"] is not null) await Task.Delay(50);
            }
            Assert.Null(pick?["stale"]);
        });
    }

    [Fact]
    public async Task TheEditorChangesThePluginsOfItsProjectAndOpensOneThatMissesSome()
    {
        var projectDir = CreateMinimalProject("plugins-proj");
        var mute = TestProject.WriteWithIds(Path.Combine(_tempRoot, "mute"));
        await File.AppendAllTextAsync(Path.Combine(mute, "Assets", "Scenes", "main.scene"), """

            [components]
            "icicle.AudioSource" = 1
            """);
        var configDir = Path.Combine(_tempRoot, "cfg-plugins");
        Directory.CreateDirectory(configDir);
        await WhileServingAsync(projectDir, configDir, [], async connect =>
        {
            var editor = connect("editor");
            Task<JsonNode?> RunAsync(string id, JsonObject? args = null) =>
                editor.CallAsync("editor.run_command", args is null ? new JsonObject { ["id"] = id } : new JsonObject { ["id"] = id, ["args"] = args });
            bool Listed(string dir) => File.ReadAllText(Path.Combine(dir, "project.icicle")).Contains("[plugins.\"icicle.audio\"]", StringComparison.Ordinal);

            await RunAsync("project.set-plugins", new JsonObject { ["plugins"] = new JsonObject { ["icicle.audio"] = new JsonObject() } });
            Assert.True(Listed(projectDir));
            await RunAsync("edit.undo");
            Assert.False(Listed(projectDir));
            await RunAsync("edit.redo");
            Assert.True(Listed(projectDir));

            var refused = await Assert.ThrowsAsync<IcicleError>(() => RunAsync("project.open", new JsonObject { ["path"] = mute }));
            Assert.Contains("which is not on", refused.Message);
            Assert.False(Listed(mute));
            await RunAsync("project.open-turned-on");
            Assert.True(Listed(mute));
            Assert.Equal(mute, (string?)(await editor.CallAsync("editor.state", new JsonObject()))!["project"]!["path"]);
        });
    }

    [Fact]
    public async Task AHeadlessEditorLaunchWithoutHttpIsRejected()
    {
        var launch = await Launch.ParseEditorAsync([CreateMinimalProject("serve-no-http-proj"), "--serve"], _tempRoot);
        await Assert.ThrowsAsync<ArgumentException>(() => new DefaultEditorCommandRunner(new CliAppOptions { ConfigDir = _tempRoot })
            .RunEditorAsync(launch with { Http = null }, new CliIo(new StringWriter(), new StringWriter())));
    }

    /// <summary>
    /// Runs <c>editor --serve</c> until <paramref name="use"/> is done, and hands it a client factory by App. Nothing here
    /// has a time limit: a launch ends in a printed url or an exit, and a call ends with its answer or a lost connection.
    /// </summary>
    private static async Task WhileServingAsync(string projectDir, string configDir, string[] flags, Func<Func<string, ProtocolClient>, Task> use, PublishProcessRunner? build = null)
    {
        using var cts = new CancellationTokenSource();
        var stderr = new SignalLineWriter();
        var served = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        stderr.LineWritten += line =>
        {
            if (line.StartsWith('{') && JsonNode.Parse(line)?["url"]?.GetValue<string>() is { Length: > 0 } url)
                served.TrySetResult(url);
        };
        var run = CliApp.RunAsync(
            ["editor", projectDir, "--serve", .. flags, "--http", "127.0.0.1:0", "--adapter", "software"],
            new CliIo(new StringWriter(), stderr),
            new CliAppOptions { ConfigDir = configDir, ProcessRunner = build },
            cts.Token);
        if (await Task.WhenAny(served.Task, run) == run)
            Assert.Fail($"icicle editor --serve {string.Join(' ', flags)} exited early ({await run}): {stderr.Dump()}");

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var url = (await served.Task).TrimEnd('/');
        await use(app => new ProtocolClient(
            HttpRpcClient.ConnectHttp($"{url}/{app}", new HttpRpcClientOptions { HttpClient = http }),
            Timeout.InfiniteTimeSpan));

        await cts.CancelAsync();
        Assert.Equal(0, await run);
    }

    [Fact]
    public async Task ClosingTheEditorEndsAPublishThatStillRuns()
    {
        var configDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "cfg-close")).FullName;
        var outDir = Path.Combine(_tempRoot, "never-done");
        var builds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = false;

        await WhileServingAsync(TestProject.WriteWithIds(Path.Combine(_tempRoot, "close-proj")), configDir, [], async connect =>
        {
            var publish = connect("editor").CallAsync("editor.run_command", new JsonObject
            {
                ["id"] = "project.publish",
                ["args"] = new JsonObject { ["target"] = "web", ["outDir"] = outDir },
            });
            if (await Task.WhenAny(builds.Task, publish) == publish) Assert.Fail($"The publish ended before it built anything: {await publish}");
        }, build: async (_, _, _, ct) =>
        {
            builds.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { ended = true; }
            return new PublishProcessResult(0, "", "");
        });

        Assert.True(ended);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task EditorServeReadOnlyStartsAndEnforcesInitialCodeDirOnPatch()
    {
        var projectDir = CreateMinimalProject("serve-ro-proj");
        var configDir = Path.Combine(_tempRoot, "cfg-ro");
        Directory.CreateDirectory(configDir);

        await WhileServingAsync(projectDir, configDir, ["--read-only"], async connect =>
        {
            var main = connect("main");
            Assert.NotNull(await main.CallAsync("app.info", new JsonObject()));
            var stepErr = await Assert.ThrowsAsync<IcicleError>(() => main.CallAsync("app.step", new JsonObject()));
            Assert.Equal(IcicleErrorCodes.Forbidden, stepErr.Code);
        });

        // Also verify initial Editor open passes CodeDir so project.patch rejects non-.cs paths under Src/.
        await WhileServingAsync(projectDir, configDir, [], async connect =>
        {
            var patchErr = await Assert.ThrowsAsync<IcicleError>(() => connect("editor").CallAsync("editor.run_command", new JsonObject
            {
                ["id"] = "project.patch",
                ["args"] = new JsonObject
                {
                    ["outPath"] = Path.Combine(_tempRoot, "patch-out"),
                    ["assets"] = new JsonArray("Src/helper.txt"),
                },
            }));
            Assert.Contains("Src", patchErr.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("lantern-trail", "play-viewport")]
    [InlineData("cliff-gate", "play")]
    public async Task PlayableExamplesCanEnterPlayFromAnEditorSnapshot(string example, string state)
    {
        var output = Path.Combine(_tempRoot, "shots");
        var project = Path.Combine(_tempRoot, "Sample");
        var options = new CliAppOptions { ConfigDir = Path.Combine(_tempRoot, "settings") };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var io = new CliIo(stdout, stderr);
        var created = await CliApp.RunAsync(["new", project, "--example", example], io, options);
        Assert.True(created == 0, stdout + stderr.ToString());
        stdout.GetStringBuilder().Clear();
        var result = await CliApp.RunAsync(["editor-shot", project, "--out", output, "--theme", "glacier",
            "--state", state, "--size", "960x640", "--adapter", "software"], io, options);
        Assert.True(result == 0, stdout + stderr.ToString());
        var picture = AnalyzePixels(PngCodec.Decode(await File.ReadAllBytesAsync(Path.Combine(output, $"glacier-{state}.png")), verifyCrc: true));
        // The Editor around the game is dark, at about 20, and both games are bright.
        Assert.True(picture.MeanLuma > 35.0, $"Expected to see the game, got a mean brightness of {picture.MeanLuma:F1}.");
    }

    [Fact]
    public async Task EditorShotDemoRendersDefaultSelectedAndFieldMenuPngsWithLlvmpipeAndLeavesNoTempDirs()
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
                    "--state", "default,selected,field-menu",
                    "--size", "1280x720",
                    "--adapter", "software",
                ],
                new CliIo(stdout, stderr),
                new CliAppOptions { ConfigDir = configDir });

            Assert.True(exitCode == 0, $"editor-shot failed (exit {exitCode}): stdout={stdout} stderr={stderr}");
            var payload = JsonNode.Parse(stdout.ToString())!.AsObject();
            Assert.True(payload["ok"]!.GetValue<bool>());
            var shots = payload["shots"]!.AsArray();
            Assert.Equal(3, shots.Count);
            Assert.Contains("cube", shots[1]!.AsObject()["selection"]!.AsArray().Select(static n => n!.GetValue<string>()));

            var defaultPath = Path.Combine(outDir, "glacier-default.png");
            var selectedPath = Path.Combine(outDir, "glacier-selected.png");
            Assert.True(File.Exists(defaultPath));
            Assert.True(File.Exists(selectedPath));

            var defaultBytes = await File.ReadAllBytesAsync(defaultPath);
            var selectedBytes = await File.ReadAllBytesAsync(selectedPath);
            Assert.True(defaultBytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature));
            Assert.True(selectedBytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature));

            var defImg = PngCodec.Decode(defaultBytes, verifyCrc: true);
            var selImg = PngCodec.Decode(selectedBytes, verifyCrc: true);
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

            // The same Entity is selected, so what differs is the open menu.
            Assert.Contains("cube", shots[2]!.AsObject()["selection"]!.AsArray().Select(static n => n!.GetValue<string>()));
            var menuPixels = CountDifferingPixels(selImg, PngCodec.Decode(await File.ReadAllBytesAsync(Path.Combine(outDir, "glacier-field-menu.png")), verifyCrc: true));
            Assert.True(menuPixels > 5_000, $"Expected an open field menu over the selected state, got {menuPixels} differing pixels.");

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
        var root = TestProject.Write(Path.Combine(_tempRoot, name), """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.test");
            }
            """, "assets/scenes/main.scene", "assets", "src");
        Directory.CreateDirectory(Path.Combine(root, "assets", "scenes"));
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
        var px = image.Pixels;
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
        var pa = a.Pixels;
        var pb = b.Pixels;
        var diff = 0;
        for (var i = 0; i < pa.Length; i += 4)
        {
            if (pa[i] != pb[i] || pa[i + 1] != pb[i + 1] || pa[i + 2] != pb[i + 2])
                diff++;
        }
        return diff;
    }
}
