using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;
using Xunit;

namespace Icicle.Cli.Tests;

public sealed class SplitPublishTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-split-pub-{Guid.NewGuid():N}");

    public SplitPublishTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void PublishPathContainmentRecognizesRootsAndRespectsDirectorySegments()
    {
        var root = Path.GetPathRoot(_tempRoot)!;
        Assert.True(PublishStage.ContainsPath(root, _tempRoot));
        Assert.True(PublishStage.ContainsPath(_tempRoot, Path.Combine(_tempRoot, "game", "..")));
        Assert.False(PublishStage.ContainsPath(_tempRoot, _tempRoot + "-sibling"));
    }

    [Theory]
    [InlineData("app-web")]
    [InlineData("Game-linux-x64")]
    public void PublishStageRecognizesEveryLeftoverNameItGenerates(string release)
    {
        Assert.True(PublishStage.IsLeftover(PublishStage.StagingName(release)));
        Assert.True(PublishStage.IsLeftover(PublishStage.PreviousName(release)));
    }

    [Theory]
    [InlineData(".app-web.staging-0123456789abcdef0123456789abcdef", true)]
    [InlineData(".Other-desktop.previous-fedcba9876543210fedcba9876543210", true)]
    [InlineData(".env.staging-eu", false)]
    [InlineData(".app-web.staging-0123456789abcdef0123456789abcde", false)]
    [InlineData(".app-web.backup-0123456789abcdef0123456789abcdef", false)]
    [InlineData("app-web.staging-0123456789abcdef0123456789abcdef", false)]
    public void PublishStageRecognizesLeftoverNamesOnDiskButNotLookalikeUserFiles(string name, bool leftover) =>
        Assert.Equal(leftover, PublishStage.IsLeftover(name));

    [Theory]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("game..evil")]
    public async Task PublishRejectsInvalidBundleNames(string badName)
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = _tempRoot,
            OutDir = Path.Combine(_tempRoot, "out"),
            Name = badName,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Fact]
    public void PublishedDesktopLaunchersApplyRuntimeSettingsBeforeStarting()
    {
        foreach (var source in new[] { Publish.GenerateDesktopSplitProgram("demo"),
            Publish.GenerateDesktopProgram("game", "demo"), Publish.GenerateDesktopProgram("game", "demo", includeImporters: true) })
        {
            Assert.Contains("case \"--executor\"", source);
            Assert.Contains("case \"--threads\"", source);
            Assert.Contains("PublishedEcs.ResolveAsync", source);
            Assert.Contains("ExecutorMode = ecs.Mode, Threads = ecs.Workers", source);
        }
    }

    [Fact]
    public void PublishedGamesUseTheProjectStorageIdAcrossHosts()
    {
        const string id = "abcdef1234567890abcdef1234567890";
        Assert.Contains("StorageId = split.Project.Manifest.StorageId", Publish.GenerateDesktopSplitProgram("demo"));
        Assert.Contains("StorageId = bundle.Project.Manifest.StorageId", Publish.GenerateDesktopProgram("game", "demo"));
        Assert.Contains("StorageId = bundled.Project.Manifest.StorageId", Publish.GenerateDesktopProgram("game", "demo", includeImporters: true));
        Assert.Contains($"StoragePlugin.ForProject(\"{id}\")", Publish.GenerateWebProgram("game", storageId: id));
        Assert.Contains("StoragePlugin.Instance", Publish.GenerateWebProgram("game"));
    }

    [Fact]
    public void SplitGeneratorsEmitR2RHostAndGameCsproj()
    {
        var repo = "/repo";
        var codeDir = "/proj/Src";
        string[] sources = ["/proj/Src/Game.cs"];
        string[] userRefs = ["/proj/Shared/Shared.csproj"];

        var gameCsproj = Publish.GenerateDesktopSplitGameCsproj("MyGame", repo, codeDir, sources, userProjectRefs: userRefs);
        Assert.Contains("<OutputType>Library</OutputType>", gameCsproj);
        Assert.Contains("<AssemblyName>MyGame.Game</AssemblyName>", gameCsproj);
        Assert.Contains("<PublishReadyToRun>false</PublishReadyToRun>", gameCsproj);
        Assert.Contains("<DebugType>none</DebugType>", gameCsproj);
        Assert.Contains("<ProduceReferenceAssembly>false</ProduceReferenceAssembly>", gameCsproj);
        Assert.Contains("/proj/Shared/Shared.csproj", gameCsproj);
        Assert.Contains("Icicle.Generators.csproj", gameCsproj);
        Assert.Contains("Link=\"game/Game.cs\"", gameCsproj);

        var hostDefault = Publish.GenerateDesktopSplitHostCsproj("MyGame", repo);
        Assert.Contains("<OutputType>Exe</OutputType>", hostDefault);
        Assert.Contains("<SelfContained>true</SelfContained>", hostDefault);
        Assert.Contains("<PublishReadyToRun>true</PublishReadyToRun>", hostDefault);
        Assert.Contains("<PublishSingleFile>false</PublishSingleFile>", hostDefault);
        Assert.Contains("<PublishTrimmed>false</PublishTrimmed>", hostDefault);
        Assert.Contains("<PublishReadyToRunExclude Include=\"MyGame.dll\" />", hostDefault);
        Assert.DoesNotContain("MyGame.Game", hostDefault);
        Assert.DoesNotContain("Shared.csproj", hostDefault);
        Assert.DoesNotContain("UseInterpreter", hostDefault);

        var splitProg = Publish.GenerateDesktopSplitProgram("MyGame");
        Assert.DoesNotContain("--patch-dir", splitProg);
        Assert.Contains("ContentPackStore.OpenSplitBundleAsync(bundleDir, cts.Token)", splitProg);
        Assert.Contains("Files = split.HostFiles", splitProg);
        Assert.Contains("Mounts = []", splitProg);
        Assert.Contains("Baked = true", splitProg);
        Assert.Contains("PluginRef.From(split.AssetPlugin)", splitProg);
        Assert.Contains("split.ReadSceneAsync", splitProg);
        Assert.Contains("SceneDocument = sceneDoc", splitProg);
        Assert.DoesNotContain("icicle.split.health", splitProg);

        var aotWithRefs = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, userProjectRefs: userRefs);
        Assert.Contains("<PublishAot>true</PublishAot>", aotWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", aotWithRefs);

        var webWithRefs = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, userProjectRefs: userRefs);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webWithRefs);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", webWithRefs);
    }

    [Fact]
    public async Task WebTargetStrictlyRejectsSplitProfile()
    {
        var projDir = CreateMinimalProject("web-reject");
        var errGen = Assert.Throws<IcicleError>(() =>
            Publish.GenerateWebCsproj("WebDemo", "/repo", Path.Combine(projDir, "Src"), [], profile: PublishProfile.Split));
        Assert.Equal(IcicleErrorCodes.InvalidInput, errGen.Code);

        var errSplit = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "w1"),
            Profile = PublishProfile.Split,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, errSplit.Code);
    }

    [Fact]
    public void DiscoverUserProjectReferencesFiltersEngineAndAnalyzersAndRejectsMissingOrInvalidXml()
    {
        var repoRoot = Path.Combine(_tempRoot, "fake-repo");
        var engineCore = Path.Combine(repoRoot, "Src", "Icicle.Core", "Icicle.Core.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(engineCore)!);
        File.WriteAllText(engineCore, "<Project />");

        var sharedDir = Path.Combine(_tempRoot, "SharedLib");
        Directory.CreateDirectory(sharedDir);
        var utilCsproj = Path.Combine(sharedDir, "CoreUtil.csproj");
        File.WriteAllText(utilCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var sharedCsproj = Path.Combine(sharedDir, "SharedLib.csproj");
        File.WriteAllText(sharedCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="CoreUtil.csproj" />
              </ItemGroup>
            </Project>
            """);

        var analyzerCsproj = Path.Combine(sharedDir, "MyAnalyzer.csproj");
        File.WriteAllText(analyzerCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var projDir = CreateMinimalProject("multi-proj");
        File.WriteAllText(Path.Combine(projDir, "MultiProj.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="{engineCore}" />
                <ProjectReference Include="$(IcicleEngineRoot)Src/Icicle.Core/Icicle.Core.csproj" />
                <ProjectReference Include="../SharedLib/SharedLib.csproj" />
                <ProjectReference Include="../SharedLib/MyAnalyzer.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />
              </ItemGroup>
            </Project>
            """);

        var refs = Publish.DiscoverUserProjectReferences(projDir, repoRoot);
        Assert.Equal([Path.GetFullPath(utilCsproj), Path.GetFullPath(sharedCsproj)], refs);

        // Broken engine-named relative ProjectReference fails closed instead of silently skipping by filename.
        var brokenRefProj = CreateMinimalProject("broken-engine-ref");
        File.WriteAllText(Path.Combine(brokenRefProj, "Broken.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../../Src/Icicle.Render/Icicle.Render.csproj" />
              </ItemGroup>
            </Project>
            """);
        Assert.Throws<IcicleError>(() => Publish.DiscoverUserProjectReferences(brokenRefProj, repoRoot));

        // Malformed XML fails closed.
        var badXmlProj = CreateMinimalProject("bad-xml-proj");
        File.WriteAllText(Path.Combine(badXmlProj, "Bad.csproj"), "<Project><unclosed>");
        Assert.Throws<IcicleError>(() => Publish.DiscoverUserProjectReferences(badXmlProj, repoRoot));
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    public void TargetLibrariesRequireMatchingNativeHeaders(string rid)
    {
        var dir = MakeDirForRid(rid);
        var name = rid == "win-x64" ? "wgpu_native.dll" : "libwgpu_native.so";
        File.WriteAllBytes(Path.Combine(dir, name), [1, 2, 3, 4]);
        var error = Assert.Throws<IcicleError>(() => Publish.FindNativeLibraries(nativeBuildDir: dir, runtimeIdentifier: rid));
        Assert.Contains(name, error.Message);
        Assert.Contains(rid, error.Message);
    }

    [Fact]
    public void WindowsPublishChecksBundledCppRuntimeAlongsideNativeLibraries()
    {
        var dir = MakeDirForRid("win-x64");
        File.WriteAllBytes(Path.Combine(dir, "vcruntime140.dll"), [1, 2, 3]);
        var error = Assert.Throws<IcicleError>(() => Publish.FindNativeLibraries(nativeBuildDir: dir, runtimeIdentifier: "win-x64"));
        Assert.Contains("vcruntime140.dll", error.Message);
    }

    private string MakeDirForRid(string rid) => Directory.CreateDirectory(Path.Combine(_tempRoot, rid)).FullName;

    [Fact]
    public async Task DesktopRejectsUnknownRidAndForeignAotBeforeOpeningTheProject()
    {
        var foreign = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        foreach (var rid in new[] { foreign, "unknown-x64", "linux-ppc42" })
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
            {
                ProjectDir = Path.Combine(_tempRoot, "not-opened"), OutDir = Path.Combine(_tempRoot, "unused"),
                RepoRoot = _tempRoot, RuntimeIdentifier = rid,
            }));
            Assert.Contains(rid, error.Message);
            if (rid == foreign) Assert.Contains("AOT", error.Message);
            Assert.False(Directory.Exists(Path.Combine(_tempRoot, "unused")));
        }
    }

    [Fact]
    public void DifferentArchitectureInASameNamedNativeFileIsRejected()
    {
        var target = Publish.PlatformSlug() + (Publish.ArchSlug() == "arm64" ? "-x64" : "-arm64");
        var dir = CreateFakeNativeDir();
        var error = Assert.Throws<IcicleError>(() => Publish.FindNativeLibraries(nativeBuildDir: dir, runtimeIdentifier: target));
        Assert.Contains(target, error.Message);
    }

    [Fact]
    public async Task DesktopSplitCannotPublishHostLibrariesUnderAForeignRid()
    {
        var project = CreateMinimalProject("cross");
        var rid = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
        var output = Path.Combine(_tempRoot, "cross-out");
        var old = Directory.CreateDirectory(Path.Combine(output, $"Keep-{rid}")).FullName;
        var sentinel = Path.Combine(old, "installed");
        File.WriteAllText(sentinel, "previous");
        var error = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = project, Name = "Keep", OutDir = output, Profile = PublishProfile.Split,
            RuntimeIdentifier = rid, NativeBuildDir = CreateFakeNativeDir(),
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("Invoked SDK before validating libraries."),
        }));
        Assert.Contains(rid, error.Message);
        Assert.Contains(OperatingSystem.IsWindows() ? "libwgpu_native.so" : "wgpu_native.dll", error.Message);
        Assert.Equal("previous", File.ReadAllText(sentinel));
        Assert.Equal([old], Directory.GetDirectories(output));
    }

    [Fact]
    public async Task PublishDesktopSplitStagesCustomerAssembliesIntoIcpak()
    {
        var projDir = CreateMinimalProject("split-demo");
        var fakeNativeDir = CreateFakeNativeDir();
        var sampleDll = ReadSampleDll();
        var sampleSha = Convert.ToHexStringLower(SHA256.HashData(sampleDll));

        string? capturedGameCsproj = null;
        var commands = new List<string>();

        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = PublishProfile.Split,
            RuntimeIdentifier = Publish.ResolveCurrentRid(),
            OutDir = Path.Combine(_tempRoot, "out-split"),
            Name = "SplitDemo",
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (file, args, _, ct) =>
            {
                Assert.Equal("dotnet", file);
                commands.Add(args[0]);
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                if (args[0] == "build")
                {
                    capturedGameCsproj = await File.ReadAllTextAsync(args[1], ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SplitDemo.Game.dll"), sampleDll, ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SharedLogic.dll"), sampleDll, ct);
                    // Only exact engine assemblies are excluded; non-engine Microsoft.* extensions are kept.
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "Icicle.Core.dll"), sampleDll, ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "Microsoft.Custom.Ext.dll"), sampleDll, ct);
                }
                else
                {
                    Assert.Equal("publish", args[0]);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, OperatingSystem.IsWindows() ? "SplitDemo.exe" : "SplitDemo"), [0x7f, 0x45, 0x4c, 0x46], ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "Icicle.Core.dll"), [1, 2, 3], ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SplitDemo.pdb"), [9, 9, 9], ct);
                }
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.Equal(["build", "publish"], commands);
        Assert.Equal("split", result.Profile);
        Assert.Equal("split", result.ToJson()["profile"]?.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "SplitDemo")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "Icicle.Core.dll")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "SplitDemo.pdb")));
        Assert.Contains("<OutputType>Library</OutputType>", capturedGameCsproj!);

        var contentDir = Path.Combine(result.OutputDir, "content");
        Assert.True(result.BuildTimestamp is > 0);
        var packPath = Path.Combine(contentDir, $"base-{result.BuildTimestamp}.icpak");
        Assert.True(File.Exists(packPath));
        Assert.False(File.Exists(Path.Combine(contentDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(contentDir, "*.bin"));

        using var packSet = ContentPackSet.OpenDirectory(contentDir);
        Assert.Equal(result.BuildTimestamp!.Value, packSet.HighestBuildTimestamp);
        var manifest = packSet.MergedManifest;
        Assert.NotNull(manifest.GameEntry);
        Assert.Equal("SplitDemo.Game.dll", manifest.GameEntry!.Assembly);
        Assert.Equal("SampleGame", manifest.GameEntry.Type);
        Assert.Equal("CreatePlugin", manifest.GameEntry.Member);
        Assert.NotNull(manifest.Assemblies);
        Assert.Equal(3, manifest.Assemblies!.Count);
        Assert.Equal(sampleSha, manifest.Assemblies["SplitDemo.Game.dll"].Sha256);
        Assert.True(manifest.Assemblies.ContainsKey("SharedLogic.dll"));
        Assert.True(manifest.Assemblies.ContainsKey("Microsoft.Custom.Ext.dll"));
        var readAsms = await packSet.ReadMergedAssembliesAsync();
        Assert.Equal(sampleDll, readAsms["SplitDemo.Game.dll"]);

        // Split rejects --no-bake.
        var noBakeErr = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = PublishProfile.Split,
            Bake = false,
            OutDir = Path.Combine(_tempRoot, "out-split-nobake"),
            NativeBuildDir = fakeNativeDir,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, noBakeErr.Code);
    }

    [Fact]
    public async Task CliPublishValidatesProfileAndRejectsRemovedFlags()
    {
        var projDir = CreateMinimalProject("cli-pub");
        var fakeNativeDir = CreateFakeNativeDir();
        var sampleDll = ReadSampleDll();

        var opts = new CliAppOptions
        {
            NativeBuildDir = fakeNativeDir,
            ProcessRunner = async (_, args, _, ct) =>
            {
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                if (args[0] == "build")
                {
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "App.Game.dll"), sampleDll, ct);
                }
                else
                {
                    var exe = OperatingSystem.IsWindows() ? "App.exe" : "App";
                    await File.WriteAllBytesAsync(Path.Combine(outDir, exe), [0x7f, 0x45, 0x4c, 0x46], ct);
                }
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        };

        // Explicit --profile aot succeeds; removed legacy "release" alias is rejected.
        var (rcAot, outAot, _) = await RunCliAsync(
            ["publish", projDir, "--profile", "aot", "--name", "App", "--out", Path.Combine(_tempRoot, "r1")],
            opts);
        Assert.Equal(0, rcAot);
        Assert.Equal("aot", JsonNode.Parse(outAot)?["profile"]?.GetValue<string>());
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "release"], opts)).Code);

        // Split accepts --rid and --timestamp (full 64-bit integer).
        var r2Dir = Path.Combine(_tempRoot, "r2");
        const long explicitTs = 9_223_372_036_854_775_800L;
        var (rcSplit, outSplit, _) = await RunCliAsync(
            ["publish", projDir, "--profile", "split", "--rid", Publish.ResolveCurrentRid(), "--timestamp", explicitTs.ToString(), "--name", "App", "--out", r2Dir],
            opts);
        Assert.Equal(0, rcSplit);
        var splitJson = JsonNode.Parse(outSplit)!;
        Assert.Equal("split", splitJson["profile"]?.GetValue<string>());
        Assert.Equal(explicitTs, splitJson["buildTimestamp"]?.GetValue<long>());
        Assert.True(File.Exists(Path.Combine(r2Dir, $"App-{Publish.ResolveCurrentRid()}", "content", $"base-{explicitTs}.icpak")));

        // Reject invalid --timestamp and removed flags.
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "0"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "-1"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "1.2.3"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--pack-version", "1.0.0"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--no-aot"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "fast"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "split", "--no-jit"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "split", "--pub-key", "k.pem"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--target", "web", "--profile", "split"], opts)).Code);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args, CliAppOptions opts)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), opts);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static byte[] ReadSampleDll()
    {
#pragma warning disable IL3000
        return File.ReadAllBytes(typeof(PluginDefinition).Assembly.Location);
#pragma warning restore IL3000
    }

    private string CreateFakeNativeDir()
    {
        var dir = Path.Combine(_tempRoot, $"native-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            File.WriteAllBytes(Path.Combine(dir, Publish.SharedLibFileName(lib)), NativeLibraryFixture.Library());
        return dir;
    }

    private string CreateMinimalProject(string name)
    {
        var root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(root, "Src"));
        Directory.CreateDirectory(Path.Combine(root, "Assets", "Scenes"));
        File.WriteAllText(Path.Combine(root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:gm00000001"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"
            """);
        File.WriteAllText(Path.Combine(root, "Src", "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        File.WriteAllText(Path.Combine(root, "Src", "SampleGame.cs.uid"), "id = \"gm00000001\"\n");
        File.WriteAllText(Path.Combine(root, "Assets", "Scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            """);
        return root;
    }

    [Fact]
    public async Task PreparedProjectBuildFiltersAllEngineAssembliesAndPublishStageRollsBackInCli()
    {
        var proj = CreateMinimalProject("prep-check");
        var repoRoot = Publish.FindRepoRoot()!;
        var opened = (await GameLoader.OpenProjectAsync(proj, baked: false))!;

        var prepared = await PreparedProjectBuild.PrepareAsync(
            proj,
            opened,
            repoRoot,
            includeImporters: false,
            includeFonts: false,
            CancellationToken.None);
        Assert.Single(prepared.Sources);

        // Every engine DLL (including icicle-mcp.dll, Icicle.Mcp.dll, Icicle.WebRunner.dll) must be excluded from customer split packs.
        var (assemblies, entry) = await prepared.BuildCustomerAssembliesAsync(
            "PrepCheck",
            (_, args, _, _) =>
            {
                var outIdx = args.ToList().IndexOf("-o");
                var outDir = args[outIdx + 1];
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(Path.Combine(outDir, "PrepCheck.Game.dll"), [1, 2, 3]);
                File.WriteAllBytes(Path.Combine(outDir, "Icicle.Core.dll"), [9]);
                File.WriteAllBytes(Path.Combine(outDir, "Icicle.Mcp.dll"), [9]);
                File.WriteAllBytes(Path.Combine(outDir, "icicle-mcp.dll"), [9]);
                File.WriteAllBytes(Path.Combine(outDir, "Icicle.WebRunner.dll"), [9]);
                File.WriteAllBytes(Path.Combine(outDir, "User.Helper.dll"), [4, 5]);
                return Task.FromResult(new PublishProcessResult(0, "", ""));
            },
            CancellationToken.None);
        Assert.Equal("PrepCheck.Game.dll", entry.Assembly);
        Assert.Equal(["PrepCheck.Game.dll", "User.Helper.dll"], assemblies.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray());

        // PublishStage lives in Icicle.Cli, rejects outputDir containing projectDir, and rolls back staging and newly created outRoot.
        var nestedProj = CreateMinimalProject(Path.Combine("app-web", "sub"));
        var badStage = await Assert.ThrowsAsync<IcicleError>(() =>
            Icicle.Cli.PublishStage.WithPublishTargetAsync(
                new Icicle.Cli.PublishStageOptions(nestedProj, _tempRoot, "web", Name: "app"),
                _ => Task.FromResult(0)));
        Assert.Equal(IcicleErrorCodes.InvalidInput, badStage.Code);

        var freshOutRoot = Path.Combine(_tempRoot, "fresh-cli-stage");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Icicle.Cli.PublishStage.WithPublishTargetAsync<int>(
                new Icicle.Cli.PublishStageOptions(proj, freshOutRoot, "linux-x64", Name: "demo", Bake: false),
                stage =>
                {
                    File.WriteAllText(Path.Combine(stage.StagingDir, "partial.bin"), "x");
                    throw new InvalidOperationException("stage failed");
                }));
        Assert.False(Directory.Exists(freshOutRoot));

        // Rejects unsafe bundle name before computing outputDir and preserves pre-existing outputDir on failure.
        var badName = await Assert.ThrowsAsync<IcicleError>(() =>
            Icicle.Cli.PublishStage.WithPublishTargetAsync(
                new Icicle.Cli.PublishStageOptions(proj, _tempRoot, "linux-x64", Name: "../escape", Bake: false),
                _ => Task.FromResult(0)));
        Assert.Equal(IcicleErrorCodes.InvalidInput, badName.Code);

        var existingRoot = Path.Combine(_tempRoot, "existing-stage-root");
        var existingOut = Path.Combine(existingRoot, "keep-linux-x64");
        Directory.CreateDirectory(existingOut);
        var sentinel = Path.Combine(existingOut, "keep.txt");
        File.WriteAllText(sentinel, "safe");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Icicle.Cli.PublishStage.WithPublishTargetAsync<int>(
                new Icicle.Cli.PublishStageOptions(proj, existingRoot, "linux-x64", Name: "keep", Bake: false),
                stage =>
                {
                    File.WriteAllText(Path.Combine(stage.StagingDir, "partial.bin"), "x");
                    throw new InvalidOperationException("build failed");
                }));
        Assert.Equal([sentinel], Directory.GetFileSystemEntries(existingOut));
        Assert.Equal([existingOut], Directory.GetFileSystemEntries(existingRoot));
    }

    [Fact]
    public async Task CancellationAfterStagingKeepsThePreviousRelease()
    {
        var project = CreateMinimalProject("late-cancel");
        var output = Path.Combine(_tempRoot, "releases");
        var previous = Directory.CreateDirectory(Path.Combine(output, "app-web")).FullName;
        var old = Path.Combine(previous, "previous.txt");
        File.WriteAllText(old, "previous");
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PublishStage.WithPublishTargetAsync(
            new PublishStageOptions(project, output, "web", Name: "app"),
            stage =>
            {
                File.WriteAllText(Path.Combine(stage.StagingDir, "new.txt"), "new");
                cancellation.Cancel();
                return Task.FromResult(0);
            }, cancellation.Token));

        Assert.Equal([previous], Directory.GetDirectories(output));
        Assert.Equal([old], Directory.GetFiles(previous));
        Assert.Equal("previous", File.ReadAllText(old));
    }

    [Theory]
    [InlineData("linux/x64")]
    [InlineData(@"win\arm64")]
    [InlineData("")]
    public async Task PublishSuffixMustBeASingleDirectoryNameBeforeStaging(string suffix)
    {
        var project = CreateMinimalProject("bad-suffix");
        var root = Path.Combine(_tempRoot, "output");
        var error = await Assert.ThrowsAsync<IcicleError>(() => PublishStage.WithPublishTargetAsync(
            new PublishStageOptions(project, root, suffix, Name: "game"),
            _ => Task.FromResult(0)));
        Assert.Equal(IcicleErrorCodes.InvalidInput, error.Code);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task WebPublishRejectsDesktopRidBeforeLookingUpBuildInputs()
    {
        var error = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            Target = PublishTarget.Web,
            RuntimeIdentifier = "linux-x64",
            ProjectDir = Path.Combine(_tempRoot, "unprepared"),
            OutDir = Path.Combine(_tempRoot, "release"),
            RepoRoot = _tempRoot,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, error.Code);
        Assert.Contains("--rid", error.Message);
    }
}
