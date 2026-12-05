using System.Security.Cryptography;
using System.Text;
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

    [Theory]
    [InlineData("ios-arm64", true)]
    [InlineData("iossimulator", true)]
    [InlineData("iossimulator-arm64", true)]
    [InlineData("iossimulator-x64", true)]
    [InlineData("maccatalyst-arm64", true)]
    [InlineData("tvos-arm64", true)]
    [InlineData("tvossimulator", true)]
    [InlineData("tvossimulator-arm64", true)]
    [InlineData("ios", true)]
    [InlineData("tvos", true)]
    [InlineData("maccatalyst", true)]
    [InlineData("linux-x64", false)]
    [InlineData("win-x64", false)]
    [InlineData("osx-arm64", false)]
    public void IsNoJitRidMatchesAppleInterpreterPlatforms(string rid, bool expected)
    {
        Assert.Equal(expected, Publish.IsNoJitRid(rid));
    }

    [Fact]
    public void SplitGeneratorsEmitR2RHostPureIlGameAndNoJitSettings()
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

        var hostDefault = Publish.GenerateDesktopSplitHostCsproj("MyGame", repo, noJit: false);
        Assert.Contains("<OutputType>Exe</OutputType>", hostDefault);
        Assert.Contains("<SelfContained>true</SelfContained>", hostDefault);
        Assert.Contains("<PublishReadyToRun>true</PublishReadyToRun>", hostDefault);
        Assert.Contains("<PublishSingleFile>false</PublishSingleFile>", hostDefault);
        Assert.Contains("<PublishTrimmed>false</PublishTrimmed>", hostDefault);
        Assert.Contains("<PublishReadyToRunExclude Include=\"MyGame.dll\" />", hostDefault);
        Assert.DoesNotContain("MyGame.Game", hostDefault);
        Assert.DoesNotContain("Shared.csproj", hostDefault);
        Assert.DoesNotContain("<DynamicCodeSupport>false</DynamicCodeSupport>", hostDefault);
        Assert.DoesNotContain("IsDynamicCodeCompiled", hostDefault);

        var hostNoJit = Publish.GenerateDesktopSplitHostCsproj("MyGame", repo, noJit: true);
        Assert.Contains("<UseMonoRuntime>false</UseMonoRuntime>", hostNoJit);
        Assert.Contains("<UseInterpreter>true</UseInterpreter>", hostNoJit);
        Assert.Contains("<DynamicCodeSupport>false</DynamicCodeSupport>", hostNoJit);
        Assert.Contains("<TieredCompilation>false</TieredCompilation>", hostNoJit);
        Assert.Contains("Include=\"System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled\" Value=\"false\"", hostNoJit);

        var (_, pubPem) = PatchSignature.GenerateKeyPairPem();
        var fakeBaseHash = new string('a', 64);
        var splitProg = Publish.GenerateDesktopSplitProgram(
            "MyGame",
            engineVersion: "1.3.0",
            publicKeyPem: pubPem,
            noJit: true,
            basePackHeaderSha256: fakeBaseHash);
        Assert.Contains("--patch-dir", splitProg);
        Assert.Contains("ContentPackStore.OpenSplitBundleAsync", splitProg);
        Assert.Contains("EngineVersion = \"1.3.0\"", splitProg);
        Assert.Contains($"BasePackHeaderSha256 = \"{fakeBaseHash}\"", splitProg);
        Assert.Contains("NoJit = true", splitProg);
        Assert.Contains("BEGIN PUBLIC KEY", splitProg);
        Assert.Contains("Mounts = []", splitProg);
        Assert.Contains("Baked = true", splitProg);
        Assert.Contains("PluginRef.From(split.AssetPlugin)", splitProg);
        Assert.Contains("split.ReadSceneAsync", splitProg);
        Assert.Contains("SceneDocument = sceneDoc", splitProg);
        Assert.DoesNotContain("icicle.split.health", splitProg);
        Assert.DoesNotContain("MarkBootHealthyAsync", splitProg);

        var aotWithRefs = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, userProjectRefs: userRefs);
        Assert.Contains("<PublishAot>true</PublishAot>", aotWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", aotWithRefs);

        var webWithRefs = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, userProjectRefs: userRefs);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webWithRefs);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", webWithRefs);
    }

    [Fact]
    public async Task WebTargetStrictlyRejectsSplitNoJitAndPubKey()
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

        var errNoJit = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "w2"),
            NoJit = true,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, errNoJit.Code);

        var (_, pubPem) = PatchSignature.GenerateKeyPairPem();
        var errKey = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "w3"),
            PublicKeyPem = pubPem,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, errKey.Code);
    }

    [Fact]
    public void DiscoverUserProjectReferencesFiltersEngineAnalyzersSymlinksAndDtd()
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

        // Reject DTD/XXE.
        var xxeProj = CreateMinimalProject("xxe-proj");
        File.WriteAllText(Path.Combine(xxeProj, "Xxe.csproj"), """
            <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <Project Sdk="Microsoft.NET.Sdk" />
            """);
        Assert.Throws<IcicleError>(() => Publish.DiscoverUserProjectReferences(xxeProj, repoRoot));

        // Reject symlinked referenced project on Unix.
        if (!OperatingSystem.IsWindows())
        {
            var symProj = CreateMinimalProject("sym-proj");
            var linkPath = Path.Combine(symProj, "Linked.csproj");
            File.CreateSymbolicLink(linkPath, sharedCsproj);
            File.WriteAllText(Path.Combine(symProj, "Sym.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <ProjectReference Include="Linked.csproj" />
                  </ItemGroup>
                </Project>
                """);
            Assert.Throws<IcicleError>(() => Publish.DiscoverUserProjectReferences(symProj, repoRoot));
        }
    }

    [Fact]
    public async Task PublishDesktopSplitStagesPureIlAssembliesManifestAndAutoNoJitForIosRid()
    {
        var projDir = CreateMinimalProject("split-demo");
        var fakeNativeDir = CreateFakeNativeDir();
        var pureIlDll = ReadSamplePureIlDll();
        var pureIlSha = Convert.ToHexStringLower(SHA256.HashData(pureIlDll));

        string? capturedGameCsproj = null;
        string? capturedHostCsproj = null;
        string? capturedHostProgram = null;
        var commands = new List<string>();

        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = PublishProfile.Split,
            RuntimeIdentifier = "ios-arm64",
            OutDir = Path.Combine(_tempRoot, "out-split"),
            Name = "SplitDemo",
            EngineVersion = "1.3.0",
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (file, args, workDir, ct) =>
            {
                Assert.Equal("dotnet", file);
                commands.Add(args[0]);
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                if (args[0] == "build")
                {
                    capturedGameCsproj = await File.ReadAllTextAsync(args[1], ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SplitDemo.Game.dll"), pureIlDll, ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SharedLogic.dll"), pureIlDll, ct);
                    // Only exact engine assemblies are excluded; non-engine Microsoft.* extensions are kept.
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "Icicle.Core.dll"), pureIlDll, ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "Microsoft.Custom.Ext.dll"), pureIlDll, ct);
                }
                else
                {
                    Assert.Equal("publish", args[0]);
                    capturedHostCsproj = await File.ReadAllTextAsync(args[1], ct);
                    capturedHostProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "SplitDemo"), [0x7f, 0x45, 0x4c, 0x46], ct);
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
        Assert.Contains("<DynamicCodeSupport>false</DynamicCodeSupport>", capturedHostCsproj!);
        Assert.Contains("NoJit = true", capturedHostProgram!);
        Assert.Contains("<OutputType>Library</OutputType>", capturedGameCsproj!);

        var contentDir = Path.Combine(result.OutputDir, "content");
        Assert.True(result.BuildTimestamp is > 0);
        var packPath = Path.Combine(contentDir, $"base-{result.BuildTimestamp}.icpak");
        Assert.True(File.Exists(packPath));
        Assert.False(File.Exists(Path.Combine(contentDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(contentDir, "*.bin"));

        using var packSet = ContentPackSet.OpenFromDirectories([contentDir]);
        Assert.Equal(result.BuildTimestamp!.Value, packSet.HighestBuildTimestamp);
        var manifest = packSet.MergedManifest;
        Assert.NotNull(manifest.GameEntry);
        Assert.Equal("SplitDemo.Game.dll", manifest.GameEntry!.Assembly);
        Assert.Equal("SampleGame", manifest.GameEntry.Type);
        Assert.Equal("CreatePlugin", manifest.GameEntry.Member);
        Assert.NotNull(manifest.Assemblies);
        Assert.Equal(3, manifest.Assemblies!.Count);
        Assert.Equal(pureIlSha, manifest.Assemblies["SplitDemo.Game.dll"].Sha256);
        Assert.True(manifest.Assemblies.ContainsKey("SharedLogic.dll"));
        Assert.True(manifest.Assemblies.ContainsKey("Microsoft.Custom.Ext.dll"));
        var readAsms = await packSet.ReadMergedAssembliesAsync();
        Assert.Equal(pureIlDll, readAsms["SplitDemo.Game.dll"]);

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

        // Split rejects non-pure-IL DLLs.
        var badDllErr = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = PublishProfile.Split,
            OutDir = Path.Combine(_tempRoot, "out-split-bad"),
            Name = "SplitDemo",
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (_, args, _, ct) =>
            {
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                await File.WriteAllBytesAsync(Path.Combine(outDir, "SplitDemo.Game.dll"), new byte[128], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, badDllErr.Code);
    }

    [Fact]
    public async Task CliPublishValidatesProfileAliasesAndRejectsRemovedFlags()
    {
        var projDir = CreateMinimalProject("cli-pub");
        var fakeNativeDir = CreateFakeNativeDir();
        var pureIlDll = ReadSamplePureIlDll();
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var pubKeyPath = Path.Combine(_tempRoot, "pub.pem");
        var privKeyPath = Path.Combine(_tempRoot, "priv.pem");
        await File.WriteAllTextAsync(pubKeyPath, pubPem, Encoding.UTF8);
        await File.WriteAllTextAsync(privKeyPath, privPem, Encoding.UTF8);
        Assert.False(PatchSignature.IsValidPublicKeyPem(privPem));
        var sampleSig = PatchSignature.Sign("hi"u8, privPem);
        Assert.False(PatchSignature.Verify("hi"u8, sampleSig, privPem));

        var opts = new CliAppOptions
        {
            NativeBuildDir = fakeNativeDir,
            ProcessRunner = async (_, args, _, ct) =>
            {
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                if (args[0] == "build")
                {
                    await File.WriteAllBytesAsync(Path.Combine(outDir, "App.Game.dll"), pureIlDll, ct);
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

        // Split accepts --no-jit, --pub-key, --rid, --timestamp (full 64-bit integer).
        var r2Dir = Path.Combine(_tempRoot, "r2");
        const long explicitTs = 9_223_372_036_854_775_800L;
        var (rcSplit, outSplit, _) = await RunCliAsync(
            ["publish", projDir, "--profile", "split", "--no-jit", "--pub-key", pubKeyPath, "--rid", "linux-x64", "--timestamp", explicitTs.ToString(), "--name", "App", "--out", r2Dir],
            opts);
        Assert.Equal(0, rcSplit);
        var splitJson = JsonNode.Parse(outSplit)!;
        Assert.Equal("split", splitJson["profile"]?.GetValue<string>());
        Assert.Equal(explicitTs, splitJson["buildTimestamp"]?.GetValue<long>());
        Assert.True(File.Exists(Path.Combine(r2Dir, "App-linux-x64", "content", $"base-{explicitTs}.icpak")));

        // Reject invalid --timestamp and removed --pack-version.
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "0"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "-1"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--timestamp", "1.2.3"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--pack-version", "1.0.0"], opts)).Code);

        // Reject removed --no-aot and --profile fast.
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--no-aot"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "fast"], opts)).Code);

        // Reject split on web and split-only flags on aot.
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--target", "web", "--profile", "split"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "aot", "--no-jit"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "aot", "--pub-key", pubKeyPath], opts)).Code);

        // Reject invalid PEM file and private key mistakenly passed to --pub-key.
        var badKey = Path.Combine(_tempRoot, "bad.pem");
        await File.WriteAllTextAsync(badKey, "not-a-pem");
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "split", "--pub-key", badKey], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["publish", projDir, "--profile", "split", "--pub-key", privKeyPath], opts)).Code);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args, CliAppOptions opts)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), opts);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static byte[] ReadSamplePureIlDll()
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
            File.WriteAllBytes(Path.Combine(dir, Publish.SharedLibFileName(lib)), [1, 2, 3, 4]);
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
}
