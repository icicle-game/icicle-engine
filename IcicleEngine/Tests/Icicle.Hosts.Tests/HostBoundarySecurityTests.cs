using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Hosts.Tests;

public sealed class HostBoundarySecurityTests : IDisposable
{
    private readonly string _tempRoot;

    public HostBoundarySecurityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-host-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private string MakeDir(string rel)
    {
        var dir = Path.Combine(_tempRoot, rel);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string CreateProject(string name)
    {
        var dir = MakeDir(name);
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(
            Path.Combine(dir, "project.icicle"),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:src/Game.cs\"\nassets = \"assets\"\ncode = \"src\"\n");
        File.WriteAllText(
            Path.Combine(dir, "src", "Game.cs"),
            "using Icicle.Core;\npublic static class Game { public static IPlugin CreatePlugin() => new PluginDefinition(\"test.game\"); }\n");
        File.WriteAllText(
            Path.Combine(dir, "assets", "main.scene"),
            "format = \"icicle.scene@1\"\nentities = []\n");
        return dir;
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try { File.CreateSymbolicLink(linkPath, targetPath); return true; }
        catch { return false; }
    }

    private static bool TryCreateDirSymlink(string linkPath, string targetPath)
    {
        try { Directory.CreateSymbolicLink(linkPath, targetPath); return true; }
        catch { return false; }
    }

    [Fact]
    public async Task ProjectTemplateCopierSkipsSymlinkEntries()
    {
        var roots = MakeDir("tpl-roots");
        var tpl = Path.Combine(roots, "Template3D");
        Directory.CreateDirectory(Path.Combine(tpl, "Assets"));
        await File.WriteAllTextAsync(
            Path.Combine(tpl, "project.icicle"),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n");
        await File.WriteAllTextAsync(Path.Combine(tpl, "Assets", "ok.txt"), "safe");

        var outsideDir = MakeDir("tpl-outside");
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "SECRET");

        var linkedFile = Path.Combine(tpl, "Assets", "link.txt");
        var linkedDir = Path.Combine(tpl, "Assets", "linked-dir");
        if (!TryCreateFileSymlink(linkedFile, outsideFile) || !TryCreateDirSymlink(linkedDir, outsideDir))
            return;

        var dest = Path.Combine(_tempRoot, "copied-proj");
        var res = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "3d", dest);

        Assert.True(res.IsOk);
        Assert.True(File.Exists(Path.Combine(dest, "Assets", "ok.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "Assets", "link.txt")));
        Assert.False(Directory.Exists(Path.Combine(dest, "Assets", "linked-dir")));
    }

    [Fact]
    public async Task NativeAppHostRejectsSymlinkAndTraversalInRevealOpenCodeAndCreateAppScene()
    {
        var proj = CreateProject("app-host-proj");
        var outsideDir = MakeDir("app-host-outside");
        var outsideScene = Path.Combine(outsideDir, "ext.scene");
        var outsideCode = Path.Combine(outsideDir, "Ext.cs");
        await File.WriteAllTextAsync(outsideScene, "format = \"icicle.scene@1\"\nentities = []\n");
        await File.WriteAllTextAsync(outsideCode, "public static class Ext {}\n");

        var linkScene = Path.Combine(proj, "assets", "escape.scene");
        var linkCode = Path.Combine(proj, "src", "Escape.cs");
        var hasLinks = TryCreateFileSymlink(linkScene, outsideScene) && TryCreateFileSymlink(linkCode, outsideCode);

        var revealed = new List<string>();
        var opened = new List<string>();
        var sys = new RecordingSystemFiles(revealed, opened);

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePath = proj,
                GamePlugin = new PluginDefinition("test.game"),
            },
            Paused = true,
            WatchCode = false,
            RequestFrame = _ => { },
            SystemFiles = sys,
        });

        var client = new ProtocolClient(host.Connect("main"));

        // Empty path reveals root itself.
        await client.CallAsync("host.reveal", new JsonObject { ["path"] = "" });
        Assert.Single(revealed);

        // Traversal and rooted paths rejected for reveal.
        await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("host.reveal", new JsonObject { ["path"] = "../app-host-outside/ext.scene" }));
        await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("host.reveal", new JsonObject { ["path"] = outsideScene }));

        // Traversal and rooted scene paths rejected for host.create_app.
        await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("host.create_app", new JsonObject
            {
                ["appId"] = "bad1",
                ["mode"] = "play",
                ["scene"] = "../app-host-outside/ext.scene",
                ["paused"] = true,
            }));
        await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("host.create_app", new JsonObject
            {
                ["appId"] = "bad2",
                ["mode"] = "play",
                ["scene"] = outsideScene,
                ["paused"] = true,
            }));

        if (hasLinks)
        {
            await Assert.ThrowsAsync<IcicleError>(() =>
                client.CallAsync("host.reveal", new JsonObject { ["path"] = "assets/escape.scene" }));
            await Assert.ThrowsAsync<IcicleError>(() =>
                client.CallAsync("host.open_code", new JsonObject { ["path"] = "src/Escape.cs" }));
            await Assert.ThrowsAsync<IcicleError>(() =>
                client.CallAsync("host.create_app", new JsonObject
                {
                    ["appId"] = "bad3",
                    ["mode"] = "play",
                    ["scene"] = "assets/escape.scene",
                    ["paused"] = true,
                }));
        }

        Assert.Single(revealed);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task FileImporterRejectsSymlinkedMatchDir()
    {
        var proj = MakeDir("imp-proj");
        var outsideDir = MakeDir("imp-outside");
        var extFile = Path.Combine(MakeDir("imp-src"), "pic.png");
        await File.WriteAllBytesAsync(extFile, [1, 2, 3]);

        if (!TryCreateDirSymlink(Path.Combine(proj, "assets"), outsideDir))
            return;

        var errRoot = await Assert.ThrowsAsync<IcicleError>(() =>
            FileImporter.ImportAsync(proj, ["assets"], [extFile], "assets"));
        Assert.Equal(IcicleErrorCodes.InvalidParams, errRoot.Code);

        var errSub = await Assert.ThrowsAsync<IcicleError>(() =>
            FileImporter.ImportAsync(proj, ["assets"], [extFile], "assets/sub"));
        Assert.Equal(IcicleErrorCodes.InvalidParams, errSub.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outsideDir));
    }

    [Fact]
    public async Task NativeHostWriteImageAsyncRejectsOutsideAndSymlinkPathsByDefault()
    {
        var projRoot = MakeDir("img-proj");
        var outsideDir = MakeDir("img-outside");
        var host = new NativeHost(new NativeHostOptions { Root = projRoot });
        var img = new RgbaImage(1, 1, [255, 0, 0, 255]);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            host.WriteImageAsync(Path.Combine(outsideDir, "abs.png"), img));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            host.WriteImageAsync("../img-outside/rel.png", img));

        Directory.CreateDirectory(Path.Combine(projRoot, ".icicle"));
        if (TryCreateDirSymlink(Path.Combine(projRoot, ".icicle", "out"), outsideDir))
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                host.WriteImageAsync(".icicle/out/escape.png", img));
        }

        await host.WriteImageAsync("shots/ok.png", img);
        Assert.True(File.Exists(Path.Combine(projRoot, "shots", "ok.png")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outsideDir));

        var otherDir = MakeDir("img-other");
        var withOut = new NativeHost(new NativeHostOptions { Root = projRoot, ImageOutRoot = outsideDir });
        await withOut.WriteImageAsync(Path.Combine(outsideDir, "allowed.png"), img);
        Assert.True(File.Exists(Path.Combine(outsideDir, "allowed.png")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            withOut.WriteImageAsync(Path.Combine(otherDir, "blocked.png"), img));
    }

    [Fact]
    public async Task HeadlessRunnerDiffRunsAsyncPreservesReadOnlyFlag()
    {
        var writeCalls = 0;
        var writeMethod = InspectionMethodDefinition.DefineSync(
            "test.mutate",
            "Mutates state",
            InspectionEffect.Write,
            JsonSchemaValidator.EmptyObjectSchema(),
            JsonSchemaValidator.OpenObjectSchema(),
            (_, _) =>
            {
                Interlocked.Increment(ref writeCalls);
                return new JsonObject { ["ok"] = true };
            });
        var plugin = new PluginDefinition("test.ro_diff", register: [writeMethod]);
        var script = new RunScript(RunScript.CurrentFormat, [new RunScriptStep(1, "test.mutate", new JsonObject())]);

        var opts = new RunOptions { GamePlugin = plugin, Frames = 1, HashEvery = 1, Script = script, ReadOnly = true };
        var emptyCounts = new LogCounts(0, 0, 0, 0);
        var runA = new RunResult(true, 0, "test", 0, 1.0 / 60.0, 1, "aaaaaaaaaaaaaaaa", [], [], [], [], emptyCounts, null, "single", 1,
            Hashes: [new FrameHash(0, "0000000000000000"), new FrameHash(1, "aaaaaaaaaaaaaaaa")],
            Inputs: opts);
        var runB = runA with
        {
            WorldHash = "bbbbbbbbbbbbbbbb",
            Hashes = [new FrameHash(0, "0000000000000000"), new FrameHash(1, "bbbbbbbbbbbbbbbb")],
        };

        await HeadlessRunner.DiffRunsAsync(runA, runB);
        Assert.Equal(0, writeCalls);
    }

    [Fact]
    public async Task SystemFilesRevealPercentEncodesCommasForDbusSend()
    {
        IReadOnlyList<string>? capturedArgs = null;
        var sys = SystemFiles.Create(
            OSPlatform.Linux,
            (cmd, args, _, _) =>
            {
                if (cmd == "dbus-send")
                    capturedArgs = args;
                return Task.FromResult(new ProcessLaunchResult(0, string.Empty));
            });

        await sys.RevealAsync("/tmp/folder,1/file,2.png", isDirectory: false);

        Assert.NotNull(capturedArgs);
        var arrayArg = Assert.Single(capturedArgs!, a => a.StartsWith("array:string:", StringComparison.Ordinal));
        Assert.DoesNotContain(",", arrayArg, StringComparison.Ordinal);
        Assert.Contains("%2C", arrayArg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishStageRejectsTraversalSuffixAndPreservesExistingOutputDirOnFailure()
    {
        var proj = CreateProject("pub-stage-proj");
        var victim = MakeDir("victim-dir");
        var victimFile = Path.Combine(victim, "keep.txt");
        await File.WriteAllTextAsync(victimFile, "precious");

        var outRoot = MakeDir(Path.Combine("nested", "out"));
        await Assert.ThrowsAsync<IcicleError>(() =>
            PublishStage.WithPublishTargetAsync<int>(
                new PublishStageOptions(proj, outRoot, "/../../../victim-dir", Name: "demo"),
                _ => throw new InvalidOperationException("should not run")));
        Assert.True(File.Exists(victimFile));

        var preExisting = Path.Combine(outRoot, "demo-linux-x64");
        Directory.CreateDirectory(preExisting);
        var keepFile = Path.Combine(preExisting, "existing.txt");
        await File.WriteAllTextAsync(keepFile, "stay");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublishStage.WithPublishTargetAsync<int>(
                new PublishStageOptions(proj, outRoot, "linux-x64", Name: "demo"),
                _ => throw new InvalidOperationException("boom")));
        Assert.True(File.Exists(keepFile));
    }

    [Fact]
    public async Task DesktopDriverForwardsReadOnlyToNativeAppHost()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");

        var proj = CreateProject("desktop-ro-proj");
        bool? assignIdsHttpRo = null;
        bool? assignIdsDirectRo = null;
        bool? assignIdsWritable = null;

        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GamePath = proj,
                    GamePlugin = new PluginDefinition("test.game", startSync: (app, _) => assignIdsHttpRo = app.Host.AssignIds),
                    Mode = AppMode.Edit,
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Window = new DesktopWindowOptions { Title = "RO Http", Width = 160, Height = 120, Headless = true },
                WatchCode = false,
            },
            MaxFrames = 1,
            Http = new HttpServeOptions(Port: 0, ReadOnly: true),
        });

        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                ReadOnly = true,
                App = new AppLaunchInputs
                {
                    GamePath = proj,
                    GamePlugin = new PluginDefinition("test.game", startSync: (app, _) => assignIdsDirectRo = app.Host.AssignIds),
                    Mode = AppMode.Edit,
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Window = new DesktopWindowOptions { Title = "RO Direct", Width = 160, Height = 120, Headless = true },
                WatchCode = false,
            },
            MaxFrames = 1,
        });

        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs
                {
                    GamePath = proj,
                    GamePlugin = new PluginDefinition("test.game", startSync: (app, _) => assignIdsWritable = app.Host.AssignIds),
                    Mode = AppMode.Edit,
                    GpuAdapter = GpuAdapterPreference.Software,
                },
                Window = new DesktopWindowOptions { Title = "Writable", Width = 160, Height = 120, Headless = true },
                WatchCode = false,
            },
            MaxFrames = 1,
        });

        Assert.False(assignIdsHttpRo);
        Assert.False(assignIdsDirectRo);
        Assert.True(assignIdsWritable);
    }

    private sealed class RecordingSystemFiles(List<string> revealed, List<string> opened) : ISystemFiles
    {
        public Task RevealAsync(string path, bool isDirectory, CancellationToken cancellationToken = default)
        {
            revealed.Add(path);
            return Task.CompletedTask;
        }

        public Task OpenCodeAsync(string path, string projectRoot, CancellationToken cancellationToken = default)
        {
            opened.Add(path);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> PickFilesAsync(bool folder = false, bool multiple = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
