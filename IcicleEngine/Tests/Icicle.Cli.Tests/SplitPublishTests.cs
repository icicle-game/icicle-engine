using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor;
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
    public void PublishedProgramsOnlyNameTheGameItsPluginsAndTitle()
    {
        Assert.Contains("PublishedDesktopGame.RunAsync(args, \"demo\", null,", Publish.GenerateDesktopSplitProgram("demo", new PublishFeatures([]), build: null));
        var aot = Publish.GenerateDesktopProgram("global::Demo.Game.CreatePlugin()", "demo", new PublishFeatures(["icicle.physics.jolt"]), build: null);
        Assert.Contains("PublishedDesktopGame.RunAsync(args, \"demo\", static () => global::Demo.Game.CreatePlugin(),", aot);
        Assert.Contains("JoltPhysicsPlugin.Instance,", aot);
        Assert.Contains("InputPlugin.Instance,", aot);
        Assert.DoesNotContain("AudioPlugin", aot);
        Assert.DoesNotContain("baked: false", aot);
        Assert.DoesNotContain("splash: false", aot);
        Assert.Contains("splash: false", Publish.GenerateDesktopProgram("game", "demo", new PublishFeatures([]), build: null, splash: false));
        Assert.Contains("splash: false", Publish.GenerateDesktopSplitProgram("demo", new PublishFeatures([]), build: null, splash: false));
        Assert.Contains("baked: false", Publish.GenerateDesktopProgram("game", "demo", new PublishFeatures([], Importers: true), build: null));
        var web = Publish.GenerateWebProgram("global::Demo.Game.CreatePlugin()", new PublishFeatures(["icicle.physics.jolt"]));
        Assert.Contains("[JSExport]", web);
        Assert.Contains("InputPlugin.Instance,", web);
        Assert.Contains("PublishedWebGame.BootAsync(bridgeUrl, null, rootUrl, static () => global::Demo.Game.CreatePlugin(),", web);
        Assert.Contains("BrowserJoltBridge.LoadAsync(bridgeUrl, joltWasmUrl)", web);
        Assert.DoesNotContain("BrowserConnection", web);
        Assert.Contains("await BrowserConnection.LoadAsync(bridgeUrl)", Publish.GenerateWebProgram("game", new PublishFeatures(["icicle.net"])));
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("icicle.animation", "AnimationPlugin", "Icicle.Animation")]
    [InlineData("icicle.animation icicle.cutscene", "AnimationPlugin CutscenePlugin", "Icicle.Animation Icicle.Cutscenes")]
    [InlineData("icicle.logic icicle.stateTree", "LogicPlugin StateTreePlugin", "")]
    [InlineData("icicle.nav", "NavPlugin", "Icicle.Physics")]
    [InlineData("icicle.physics.jolt", "JoltPhysicsPlugin", "Icicle.Physics.Jolt")]
    [InlineData("icicle.particles icicle.vrm.materials", "ParticlePlugin VrmMaterialsPlugin", "Icicle.Particles Icicle.Vrm")]
    [InlineData("icicle.water", "WaterPlugin", "Icicle.Nature")]
    [InlineData("icicle.terrain icicle.plants", "TerrainPlugin PlantsPlugin", "Icicle.Nature")]
    [InlineData("icicle.net", "NetPlugin", "Icicle.Net")]
    [InlineData("icicle.ui", "UiPlugin", "Icicle.UI Icicle.Text.Fonts")]
    [InlineData("acme.weather", "", "")]
    public void APublishedGameCarriesThePluginsItsProjectTurnsOnAndNoOthers(string on, string plugins, string projects)
    {
        static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static IEnumerable<string> Projects(PublishFeatures features) =>
            Regex.Matches(Publish.GenerateWebCsproj("Demo", "/repo", "/code", [], features), @"([\w.]+)\.csproj").Select(static m => m.Groups[1].Value);
        var features = new PublishFeatures(Words(on));

        foreach (var program in new[] { Publish.GenerateDesktopSplitProgram("demo", features, build: null), Publish.GenerateWebProgram("game", features) })
        {
            var named = Regex.Matches(program, @"^ +(\w+)\.(?:Instance|Plugin|Default),$", RegexOptions.Multiline).Select(static m => m.Groups[1].Value);
            Assert.Equal(["RenderPlugins", "InputPlugin", .. Words(plugins)], named);
        }
        Assert.Equal(Words(projects).Order(), Projects(features).Except(Projects(new PublishFeatures([]))).Order());
    }

    [Theory]
    [InlineData("using Icicle.Core;", false)]
    [InlineData("static void Say(ScreenPrinter screen) => screen.Print(\"hello\");", true)]
    [InlineData("static void Say(Ctx ctx) => ctx.Screen.Print(\"hello\");", true)]
    [InlineData("using Icicle.Text;", true)]
    public void AGameWithoutTheUiGetsTheFontsWhenItsCodePrintsText(string code, bool fonts)
    {
        var file = Path.Combine(_tempRoot, "Game.cs");
        File.WriteAllText(file, code);
        Assert.Equal(fonts, Publish.PrintsText([file]));
    }

    [Theory]
    [InlineData("using Icicle.UI;", "", "Icicle.UI", "\"icicle.ui\", but project.icicle does not turn it on.")]
    [InlineData("class Uses { Type _ = typeof(Icicle.Physics.RigidBody); }", "", "Icicle.Physics",
        "\"icicle.nav\" or \"icicle.water\" or \"icicle.terrain\" or \"icicle.plants\" or \"icicle.physics.jolt\" or \"icicle.footIk\" or \"icicle.rootMotion\" or \"icicle.ragdoll\" or \"icicle.soundOcclusion\", but project.icicle does not turn one of them on.")]
    [InlineData("class Uses { Type _ = typeof(Icicle.Physics.RigidBody); }", "icicle.physics.jolt", null, null)]
    [InlineData("class Uses { Type _ = typeof(Icicle.Render.RenderPlugins); }", "", null, null)]
    public async Task CodeThatUsesAPluginThatIsOffDoesNotPublish(string code, string on, string? project, string? comesWith)
    {
        var dir = CreateMinimalProject($"uses-{Guid.NewGuid():N}");
        File.WriteAllText(Path.Combine(dir, "Src", "Uses.cs"), $"{code}");
        if (on.Length > 0) File.AppendAllText(Path.Combine(dir, "project.icicle"), $"\n[plugins.\"{on}\"]\n");
        Task PrepareAsync() => PreparePublishAsync(dir);

        if (project is null)
        {
            await PrepareAsync();
            return;
        }
        var error = await Assert.ThrowsAsync<IcicleError>(PrepareAsync);
        Assert.Equal($"The Game's code uses {project}, which comes with {comesWith}", error.Message);
        Assert.StartsWith("Add [plugins.\"icicle.", error.Hint);
    }

    [Fact]
    public async Task ScenesStateTreesAndCutscenesThatNameWhatIsOffStopAPublishBeforeAnythingIsBuilt()
    {
        var dir = CreateMinimalProject("names-off");
        File.AppendAllText(Path.Combine(dir, "project.icicle"), "\n[plugins.\"icicle.stateTree\"]\n\n[plugins.\"icicle.animation\"]\n\n[plugins.\"icicle.cutscene\"]\n");
        File.WriteAllText(Path.Combine(dir, "Assets", "Scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"

            [components]
            "icicle.AudioSource" = 1
            "icicle.Collider" = 1
            "icicle.RigidBody" = 1
            "game.Gone" = 1

            [resourceVersions]
            "icicle.Gravity" = 1

            [[entities]]
            id = "crate"
            [entities.components."icicle.RigidBody"]
            """);
        File.WriteAllText(Path.Combine(dir, "Assets", "Guard.statetree"), """
            id = "gd00000001"
            format = "icicle.stateTree@1"

            [[states]]
            name = "walk"

            [states.components."icicle.NavAgent"]
            speed = 2
            """);
        File.WriteAllText(Path.Combine(dir, "Assets", "Alarm.cutscene"), """
            id = "ac00000001"
            format = "icicle.cutscene@1"
            duration = 1

            [[keys]]
            who = "crate"
            path = "icicle.RigidBody.gravityScale"
            times = [0]
            values = [0]

            [[keys]]
            who = "crate"
            path = "icicle.Transform.translation"
            times = [0]
            values = [0, 0, 0]
            """);

        foreach (var (profile, bake) in new[] { (PublishProfile.Split, true), (PublishProfile.Aot, true), (PublishProfile.Aot, false) })
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
            {
                ProjectDir = dir,
                OutDir = Path.Combine(_tempRoot, "never"),
                Profile = profile,
                Bake = bake,
                NativeBuildDir = CreateFakeNativeDir(),
                RunProcess = static (_, _, _, _) => throw new InvalidOperationException("Nothing is built."),
            }));
            Assert.Equal("""
                Cutscene "Assets/Alarm.cutscene" has "icicle.RigidBody" of the Plugin "icicle.physics.jolt", which is not on. Add [plugins."icicle.physics.jolt"] to project.icicle, or turn it on in Project Settings.
                State Tree "Assets/Guard.statetree" has "icicle.NavAgent" of the Plugin "icicle.nav", which is not on. Add [plugins."icicle.nav"] to project.icicle, or turn it on in Project Settings.
                Scene "Assets/Scenes/main.scene" has "icicle.AudioSource" of the Plugin "icicle.audio", which is not on. Add [plugins."icicle.audio"] to project.icicle, or turn it on in Project Settings.
                Scene "Assets/Scenes/main.scene" has "icicle.Collider" of the Plugin "icicle.physics.jolt", which is not on. Add [plugins."icicle.physics.jolt"] to project.icicle, or turn it on in Project Settings.
                Scene "Assets/Scenes/main.scene" has "game.Gone", which no Plugin of this App registers.
                """, error.Message);
        }
    }

    [Fact]
    public void APublishedGameHasTheDevConsoleAndTheFontsItNeedsOnlyWhenAskedFor()
    {
        static string[] Programs(PublishFeatures features) =>
        [
            Publish.GenerateDesktopProgram("game", "demo", features, build: null),
            Publish.GenerateDesktopSplitProgram("demo", features, build: null),
            Publish.GenerateWebProgram("game", features),
            Publish.GenerateMobileBoot("game", features, "content/base-7.icpak", digest: null),
        ];
        Assert.All(Programs(new PublishFeatures(["icicle.ui"], Text: true)), static program => Assert.DoesNotContain("DevConsolePlugin", program));
        Assert.All(Programs(new PublishFeatures([], DevConsole: true)), static program =>
        {
            Assert.Contains("DevConsolePlugin.Instance,", program);
            Assert.Contains("BuiltInFonts.Register();", program);
        });
        // What a setting is for is shown by the Dev Console alone, so a Game without it is built without those texts.
        const string NoDescriptions = "Include=\"Icicle.Descriptions\" Value=\"false\" Trim=\"true\"";
        Assert.Contains(NoDescriptions, Publish.GenerateWebCsproj("Demo", "/repo", "/code", [], new PublishFeatures([])));
        Assert.DoesNotContain(NoDescriptions, Publish.GenerateWebCsproj("Demo", "/repo", "/code", [], new PublishFeatures([], DevConsole: true)));
    }

    [Fact]
    public void SplitGeneratorsEmitR2RHostAndGameCsproj()
    {
        var repo = "/repo";
        var codeDir = "/proj/Src";
        string[] sources = ["/proj/Src/Game.cs"];
        string[] userRefs = ["/proj/Shared/Shared.csproj"];

        var gameCsproj = Publish.GenerateDesktopSplitGameCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]), userProjectRefs: userRefs);
        Assert.Contains("<OutputType>Library</OutputType>", gameCsproj);
        Assert.Contains("<AssemblyName>MyGame.Game</AssemblyName>", gameCsproj);
        Assert.Contains("<PublishReadyToRun>false</PublishReadyToRun>", gameCsproj);
        Assert.Contains("<DebugType>none</DebugType>", gameCsproj);
        Assert.Contains("<ProduceReferenceAssembly>false</ProduceReferenceAssembly>", gameCsproj);
        Assert.Contains("/proj/Shared/Shared.csproj", gameCsproj);
        Assert.Contains("Icicle.Generators.csproj", gameCsproj);
        Assert.Contains("Link=\"game/Game.cs\"", gameCsproj);

        var hostDefault = Publish.GenerateDesktopSplitHostCsproj("MyGame", repo, new PublishFeatures([]));
        Assert.Contains("<OutputType>Exe</OutputType>", hostDefault);
        Assert.Contains("<SelfContained>true</SelfContained>", hostDefault);
        Assert.Contains("<PublishReadyToRun>true</PublishReadyToRun>", hostDefault);
        Assert.Contains("<PublishSingleFile>false</PublishSingleFile>", hostDefault);
        Assert.Contains("<PublishTrimmed>false</PublishTrimmed>", hostDefault);
        Assert.Contains("<PublishReadyToRunExclude Include=\"MyGame.dll\" />", hostDefault);
        Assert.DoesNotContain("MyGame.Game", hostDefault);
        Assert.DoesNotContain("Shared.csproj", hostDefault);
        Assert.DoesNotContain("UseInterpreter", hostDefault);

        var aotWithRefs = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]), userProjectRefs: userRefs);
        Assert.Contains("<PublishAot>true</PublishAot>", aotWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", aotWithRefs);

        var webWithRefs = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]), userProjectRefs: userRefs);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webWithRefs);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webWithRefs);
        Assert.Contains("/proj/Shared/Shared.csproj", webWithRefs);
    }

    [Fact]
    public async Task WebTargetStrictlyRejectsSplitProfile()
    {
        var projDir = CreateMinimalProject("web-reject");
        var errGen = Assert.Throws<IcicleError>(() =>
            Publish.GenerateWebCsproj("WebDemo", "/repo", Path.Combine(projDir, "Src"), [], new PublishFeatures([]), profile: PublishProfile.Split));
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

    [Theory]
    [InlineData("aot")]
    [InlineData("split")]
    public async Task ADesktopGameNamesItsBuildForCrashRecordingsUnlessItIsPublishedWithoutThem(string profile)
    {
        var projDir = CreateMinimalProject("crash-pub");
        var program = "";
        var opts = new CliAppOptions
        {
            NativeBuildDir = CreateFakeNativeDir(),
            ProcessRunner = async (_, args, _, ct) =>
            {
                var outDir = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(outDir);
                await File.WriteAllBytesAsync(Path.Combine(outDir, args[0] == "build" ? "App.Game.dll" : OperatingSystem.IsWindows() ? "App.exe" : "App"), ReadSampleDll(), ct);
                if (args[0] == "publish") program = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(args[1])!, "Program.cs"), ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        };
        string[] publish = ["publish", projDir, "--profile", profile, "--timestamp", "1767088123456", "--name", "App", "--out", Path.Combine(_tempRoot, "crash")];

        Assert.Equal(0, (await RunCliAsync(publish, opts)).Code);
        Assert.Contains($"build: \"{Publish.ResolveCurrentRid()} {profile} 1767088123456\"", program);

        Assert.Equal(0, (await RunCliAsync([.. publish, "--no-crash-recordings"], opts)).Code);
        Assert.DoesNotContain("build:", program);

        Assert.Equal(2, (await RunCliAsync(["publish", projDir, "--target", "web", "--no-crash-recordings"], opts)).Code);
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

    private static async Task PreparePublishAsync(string project) => await PreparedProjectBuild.PrepareAsync(
        project, (await GameLoader.OpenProjectAsync(project, baked: false))!, Publish.FindRepoRoot()!, includeImporters: false, includeFonts: false);

    private string CreateMinimalProject(string name) => TestProject.WriteWithIds(Path.Combine(_tempRoot, name));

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

        // No engine DLL may end up in a customer split pack.
        var (assemblies, entry) = await prepared.BuildCustomerAssembliesAsync(
            "PrepCheck",
            (_, args, _, _) =>
            {
                var outIdx = args.ToList().IndexOf("-o");
                var outDir = args[outIdx + 1];
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(Path.Combine(outDir, "PrepCheck.Game.dll"), [1, 2, 3]);
                foreach (var project in Directory.EnumerateFiles(Path.Combine(repoRoot, "Src"), "*.csproj", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(project);
                    File.WriteAllBytes(Path.Combine(outDir, (name == "Icicle.Cli" ? "icicle" : name) + ".dll"), [9]);
                }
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
