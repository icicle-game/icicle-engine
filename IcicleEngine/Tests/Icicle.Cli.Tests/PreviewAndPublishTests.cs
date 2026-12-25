using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class PreviewAndPublishTests : IDisposable
{
    private readonly string _tempRoot;

    public PreviewAndPublishTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-cli-pub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Theory]
    [InlineData(PublishTarget.Android, "android", "MainActivity.cs", "AndroidNativeLibrary")]
    [InlineData(PublishTarget.Ios, "ios", "AppDelegate.cs", "NativeReference")]
    public async Task MobileExportsStaticGameAndBakedPackWithExplicitPlatformInputs(
        PublishTarget target, string platform, string entryPoint, string native)
    {
        var options = new PublishProjectOptions
        {
            ProjectDir = CreateMinimalCSharpProject("mobile-game"),
            Target = target,
            OutDir = Path.Combine(_tempRoot, "release"),
            Name = "Test Game",
            BuildTimestamp = 123456,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("Export must work without a mobile SDK."),
        };
        var result = await Publish.PublishProjectAsync(options);
        Assert.Equal("project", result.Profile);
        Assert.Equal(platform, (string?)result.ToJson()["target"]);
        Assert.Equal(".csproj", Path.GetExtension(result.Entry));
        var project = await File.ReadAllTextAsync(result.Entry);
        Assert.Contains($"net11.0-{platform}", project);
        Assert.Contains("<RootNamespace>Icicle.Published</RootNamespace>", project);
        Assert.Contains(native, project);
        Assert.Contains("IcicleExcludeRoslyn=true", project);
        Assert.Contains("Icicle.Host.Native.csproj", project);
        Assert.Contains("Icicle.Generators.csproj", project);
        Assert.DoesNotContain("Icicle.Host.Desktop", project);
        Assert.DoesNotContain("icicle_jolt", project);
        Assert.DoesNotContain("icicle_mobile_audio", project);
        Assert.DoesNotContain("UseMonoRuntime", project);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, entryPoint)));
        var boot = await File.ReadAllTextAsync(Path.Combine(result.OutputDir, "MobileBoot.cs"));
        if (target == PublishTarget.Android)
            Assert.Contains(await MobileContent.DigestAsync(result.OutputDir, "content/base-123456.icpak", default), boot);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "content", "base-123456.icpak")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "project.icicle")));
        if (target == PublishTarget.Ios) Assert.True(File.Exists(Path.Combine(result.OutputDir, "Info.plist")));
        await File.AppendAllTextAsync(Path.Combine(options.ProjectDir, "src", "SampleGame.cs"),
            "\npublic class Music { public string Plugin => \"icicle.audio\"; }");
        var music = await Publish.PublishProjectAsync(options with { Name = "Audio" });
        Assert.Contains("icicle_mobile_audio", await File.ReadAllTextAsync(music.Entry));
        foreach (var bad in new[]
        {
            options with { Bake = false }, options with { WasmThreads = true },
            options with { RuntimeIdentifier = "linux-x64" }, options with { Profile = PublishProfile.Split },
        })
        {
            await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(bad));
            Assert.Equal(project, await File.ReadAllTextAsync(result.Entry));
        }
    }

    [Fact]
    public async Task MobileAppIdDoesNotFollowName()
    {
        var dir = CreateMinimalCSharpProject("mobile-id");
        async Task<string> AppIdAsync(string name)
        {
            var result = await Publish.PublishProjectAsync(new PublishProjectOptions
            {
                ProjectDir = dir,
                Target = PublishTarget.Android,
                OutDir = Path.Combine(_tempRoot, "release-" + name),
                Name = name,
                BuildTimestamp = 1,
                RunProcess = (_, _, _, _) => throw new InvalidOperationException("Export must work without a mobile SDK."),
            });
            var csproj = await File.ReadAllTextAsync(result.Entry);
            var start = csproj.IndexOf("<ApplicationId>", StringComparison.Ordinal) + "<ApplicationId>".Length;
            return csproj[start..csproj.IndexOf("</ApplicationId>", start, StringComparison.Ordinal)];
        }

        var one = await AppIdAsync("One");
        Assert.StartsWith("game.icicle.app", one);
        Assert.Equal(one, await AppIdAsync("Two"));
    }

    [Fact]
    public void GeneratedMobileBootOnlyNamesTheGameItsPluginsAndPack()
    {
        var digest = new string('a', 64);
        Assert.Equal($$"""
            using Icicle.Audio;
            using Icicle.Text.Fonts;
            using Icicle.Core;
            using Icicle.Host.Native;
            using Icicle.Render.Extract;

            namespace Icicle.Published;

            internal static class MobileBoot
            {
                internal const string Pack = "content/base-7.icpak";
                internal const string Digest = "{{digest}}";

                internal static Task StartAsync(MobileGame game, string root, string storage, CancellationToken ct)
                {
                    BuiltInFonts.Register();
                    return game.StartAsync(root, storage, global::Demo.Game.CreatePlugin(),
                    [
                        RenderPlugins.Default,
                        AudioPlugin.Instance,
                    ], audio: true, ct);
                }
            }
            """, Publish.GenerateMobileBoot("global::Demo.Game.CreatePlugin()", new PublishFeatures(Audio: true, Fonts: true), "content/base-7.icpak", digest));
        var ios = Publish.GenerateMobileBoot("new global::Demo.Game()", new PublishFeatures(Physics: true), "content/base-7.icpak", digest: null);
        Assert.Contains("return game.StartAsync(root, storage, new global::Demo.Game(),", ios);
        Assert.Contains("JoltPhysicsPlugin.Instance,", ios);
        Assert.Contains("], audio: false, ct);", ios);
        Assert.DoesNotContain("Digest", ios);
        Assert.DoesNotContain("BuiltInFonts", ios);
    }

    [Fact]
    public async Task AndroidExportOfProjectNamedLikeAGlobalGameClassKeepsRootNamespaceApart()
    {
        var dir = CreateMinimalCSharpProject("trail");
        await File.AppendAllTextAsync(Path.Combine(dir, "src", "SampleGame.cs"), "\ninternal sealed class Trail { }");
        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = dir,
            Target = PublishTarget.Android,
            OutDir = Path.Combine(_tempRoot, "release"),
            Name = "Trail",
            BuildTimestamp = 123456,
        });
        Assert.Equal("Trail.csproj", Path.GetFileName(result.Entry));
        var rootNamespace = System.Xml.Linq.XDocument.Load(result.Entry).Descendants("RootNamespace").Single().Value;
        Assert.NotEqual("Trail", rootNamespace);
    }


    [Fact]
    public void PublishedBootAndStepErrorsOfferExplicitRecoveryAndAvoidExceptionDetails()
    {
        var html = Publish.GenerateWebIndexHtml("Test");
        Assert.Contains("ICICLE-START", html);
        Assert.Contains("location.reload()", html);
        Assert.Contains("icicle:failure", html);
        foreach (var script in new[] { Publish.GenerateWebMainJs(), Publish.GenerateWebMainJs(wasmThreads: true), Publish.GenerateWebWorkerJs() })
        {
            Assert.DoesNotContain("err.message", script);
            Assert.DoesNotContain("ev.message", script);
            Assert.Contains("ICICLE-START", script);
        }
    }


    [Fact]
    public async Task PreviewServerSetsCoopCoepHeadersMimeTypesPrecompressedAndBlocksTraversal()
    {
        var webDir = Path.Combine(_tempRoot, "web");
        var subDir = Path.Combine(webDir, "sub");
        Directory.CreateDirectory(subDir);
        var outsideFile = Path.Combine(_tempRoot, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET");
        await File.WriteAllTextAsync(Path.Combine(webDir, "index.html"), "<h1>Icicle</h1>");
        await File.WriteAllTextAsync(Path.Combine(subDir, "index.html"), "<h2>Sub</h2>");
        await File.WriteAllTextAsync(Path.Combine(webDir, "mod.mjs"), "export const x = 1;");
        await File.WriteAllTextAsync(Path.Combine(webDir, "app.js"), "console.log('raw');");
        await File.WriteAllBytesAsync(Path.Combine(webDir, "app.js.br"), [0x01, 0x02, 0x03]);
        await File.WriteAllBytesAsync(Path.Combine(webDir, "app.js.gz"), [0x1f, 0x8b, 0x08]);
        await File.WriteAllBytesAsync(Path.Combine(webDir, "engine.wasm"), [0x00, 0x61, 0x73, 0x6d]);
        await File.WriteAllBytesAsync(Path.Combine(webDir, "engine.wasm.br"), [0xaa, 0xbb]);
        await File.WriteAllTextAsync(Path.Combine(webDir, "data.json"), "{\"ok\":true}");
        await File.WriteAllBytesAsync(Path.Combine(webDir, "blob.bin"), [9, 8, 7]);
        await File.WriteAllBytesAsync(Path.Combine(webDir, "pic.png"), NativePng.Encode(new RgbaImage(1, 1, [255, 0, 0, 255])));

        await using var server = await PreviewServer.StartAsync(new PreviewServerOptions(webDir, "127.0.0.1", 0));
        Assert.True(server.Port > 0);

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        using var client = new HttpClient(handler);

        var htmlRes = await client.GetAsync(server.Url);
        Assert.Equal(HttpStatusCode.OK, htmlRes.StatusCode);
        Assert.Equal("same-origin", htmlRes.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Equal("require-corp", htmlRes.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
        Assert.Equal("same-origin", htmlRes.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.Contains("text/html", htmlRes.Content.Headers.ContentType!.ToString());
        Assert.Equal("<h1>Icicle</h1>", await htmlRes.Content.ReadAsStringAsync());

        var subRes = await client.GetAsync($"{server.Url}sub");
        Assert.Equal(HttpStatusCode.OK, subRes.StatusCode);
        Assert.Equal("<h2>Sub</h2>", await subRes.Content.ReadAsStringAsync());

        var mjsRes = await client.GetAsync($"{server.Url}mod.mjs");
        Assert.Contains("application/javascript", mjsRes.Content.Headers.ContentType!.ToString());

        var wasmRes = await client.GetAsync($"{server.Url}engine.wasm");
        Assert.Equal("application/wasm", wasmRes.Content.Headers.ContentType!.MediaType);

        var directBrRes = await client.GetAsync($"{server.Url}engine.wasm.br");
        Assert.Equal(HttpStatusCode.OK, directBrRes.StatusCode);
        Assert.Equal("application/wasm", directBrRes.Content.Headers.ContentType!.MediaType);
        Assert.Equal("br", directBrRes.Content.Headers.ContentEncoding.Single());

        using var brReq = new HttpRequestMessage(HttpMethod.Get, $"{server.Url}app.js");
        brReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, br");
        var negBrRes = await client.SendAsync(brReq);
        Assert.Equal("br", negBrRes.Content.Headers.ContentEncoding.Single());
        Assert.Contains("Accept-Encoding", negBrRes.Headers.Vary);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, await negBrRes.Content.ReadAsByteArrayAsync());

        using var gzReq = new HttpRequestMessage(HttpMethod.Get, $"{server.Url}app.js");
        gzReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        var negGzRes = await client.SendAsync(gzReq);
        Assert.Equal("gzip", negGzRes.Content.Headers.ContentEncoding.Single());
        Assert.Equal(new byte[] { 0x1f, 0x8b, 0x08 }, await negGzRes.Content.ReadAsByteArrayAsync());

        var jsonRes = await client.GetAsync($"{server.Url}data.json");
        Assert.Equal("application/json", jsonRes.Content.Headers.ContentType!.MediaType);
        var pngRes = await client.GetAsync($"{server.Url}pic.png");
        Assert.Equal("image/png", pngRes.Content.Headers.ContentType!.MediaType);
        var binRes = await client.GetAsync($"{server.Url}blob.bin");
        Assert.Equal("application/octet-stream", binRes.Content.Headers.ContentType!.MediaType);

        using var headReq = new HttpRequestMessage(HttpMethod.Head, $"{server.Url}index.html");
        var headRes = await client.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headRes.StatusCode);
        Assert.Empty(await headRes.Content.ReadAsByteArrayAsync());

        using var postRes = await client.PostAsync(server.Url, new StringContent("x"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postRes.StatusCode);

        var missRes = await client.GetAsync($"{server.Url}missing.js");
        Assert.Equal(HttpStatusCode.NotFound, missRes.StatusCode);
        Assert.Equal("same-origin", missRes.Headers.GetValues("Cross-Origin-Opener-Policy").Single());

        // Raw HTTP traversal request bypasses HttpClient URI normalization.
        var rawTraversal = await SendRawGetAsync("127.0.0.1", server.Port, "/../secret.txt");
        Assert.StartsWith("HTTP/1.1 403", rawTraversal, StringComparison.Ordinal);
        Assert.DoesNotContain("TOP_SECRET", rawTraversal, StringComparison.Ordinal);

        var encodedTraversal = await SendRawGetAsync("127.0.0.1", server.Port, "/%2e%2e/secret.txt");
        Assert.StartsWith("HTTP/1.1 403", encodedTraversal, StringComparison.Ordinal);

        // HTTP Range returns 206 Partial Content on raw bytes (bypassing .br/.gz sidecars) and 416 when out of bounds.
        await File.WriteAllBytesAsync(Path.Combine(webDir, "raw.icpak"), [10, 20, 30, 40, 50, 60]);
        await File.WriteAllBytesAsync(Path.Combine(webDir, "raw.icpak.br"), [0xde, 0xad]);
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"{server.Url}raw.icpak");
        rangeReq.Headers.TryAddWithoutValidation("Accept-Encoding", "br, gzip");
        rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1, 3);
        var rangeRes = await client.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeRes.StatusCode);
        Assert.Equal("bytes", rangeRes.Headers.AcceptRanges.Single());
        Assert.Empty(rangeRes.Content.Headers.ContentEncoding);
        Assert.Equal("bytes 1-3/6", rangeRes.Content.Headers.ContentRange!.ToString());
        Assert.Equal(new byte[] { 20, 30, 40 }, await rangeRes.Content.ReadAsByteArrayAsync());

        using var badRangeReq = new HttpRequestMessage(HttpMethod.Get, $"{server.Url}raw.icpak");
        badRangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(99, 120);
        var badRangeRes = await client.SendAsync(badRangeReq);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeRes.StatusCode);
    }

    [Fact]
    public void PreviewServerRejectsMissingDirectory()
    {
        var ex = Assert.ThrowsAsync<IcicleError>(() =>
            PreviewServer.StartAsync(new PreviewServerOptions(Path.Combine(_tempRoot, "nope"), "127.0.0.1", 0)));
        Assert.NotNull(ex);
    }

    [Fact]
    public void PublishGeneratorsProduceValidDesktopAndWebProjectFiles()
    {
        var repo = "/repo";
        var codeDir = "/proj/src";
        string[] sources = ["/proj/src/Game.cs", "/proj/src/sub/Helper.cs"];

        var aotCsproj = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, includeImporters: false);
        Assert.Contains("<PublishAot>true</PublishAot>", aotCsproj);
        Assert.Contains("<StripSymbols>true</StripSymbols>", aotCsproj);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", aotCsproj);
        Assert.Contains("<DebuggerSupport>false</DebuggerSupport>", aotCsproj);
        Assert.Contains("<EventSourceSupport>false</EventSourceSupport>", aotCsproj);
        Assert.Contains("Icicle.Generators.csproj", aotCsproj);
        Assert.Contains("GlobalPropertiesToRemove=\"PublishAot;", aotCsproj);
        Assert.DoesNotContain("Icicle.Importers.csproj", aotCsproj);
        Assert.Contains("<AssemblyName>MyGame</AssemblyName>", aotCsproj);
        Assert.Contains("Link=\"game/sub/Helper.cs\"", aotCsproj);
        Assert.Contains("<StartupObject>Icicle.Published.Program</StartupObject>", aotCsproj);

        var aotWithImporters = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, includeImporters: true);
        Assert.Contains("<PublishAot>true</PublishAot>", aotWithImporters);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", aotWithImporters);
        Assert.Contains("Icicle.Importers.csproj", aotWithImporters);

        var webCsproj = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, includeImporters: false);
        Assert.Contains("Sdk=\"Microsoft.NET.Sdk.WebAssembly\"", webCsproj);
        Assert.Contains("<UseMonoRuntime>true</UseMonoRuntime>", webCsproj);
        Assert.Contains("<OverrideHtmlAssetPlaceholders>true</OverrideHtmlAssetPlaceholders>", webCsproj);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", webCsproj);
        Assert.Contains("<DebuggerSupport>false</DebuggerSupport>", webCsproj);
        Assert.Contains("<EventSourceSupport>false</EventSourceSupport>", webCsproj);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webCsproj);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webCsproj);
        Assert.DoesNotContain("<WasmEnableThreads>", webCsproj);
        Assert.Contains("Icicle.Host.Browser.csproj", webCsproj);
        Assert.Contains("Icicle.Generators.csproj", webCsproj);
        Assert.DoesNotContain("<RuntimeIdentifier>", webCsproj);
        Assert.DoesNotContain("Icicle.Importers.csproj", webCsproj);

        var webAotThreaded = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, includeImporters: false, profile: PublishProfile.Aot, wasmThreads: true);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webAotThreaded);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webAotThreaded);
        Assert.Contains("<WasmEnableThreads>true</WasmEnableThreads>", webAotThreaded);

        var html = Publish.GenerateWebIndexHtml("A <B> & \"C\"");
        Assert.Contains("<title>A &lt;B&gt; &amp; &quot;C&quot;</title>", html);
        Assert.Contains("id=\"icicle-canvas\" tabindex=\"0\" autofocus", html);
        Assert.Contains("<script type=\"importmap\"></script>", html);
    }

    [Fact]
    public void DiscoverGameEntryExpressionPrioritizesEntryFileAndCreatePlugin()
    {
        var dir = Path.Combine(_tempRoot, "discover");
        Directory.CreateDirectory(dir);
        var helper = Path.Combine(dir, "Other.cs");
        var entry = Path.Combine(dir, "SpaceGame.cs");
        File.WriteAllText(helper, """
            namespace MyNs;
            public sealed class Other : Icicle.Core.IPlugin { public string Name => "other"; }
            """);
        File.WriteAllText(entry, """
            namespace MyNs;
            public static class SpaceGame
            {
                public static Icicle.Core.IPlugin CreatePlugin() => new Icicle.Core.PluginDefinition("space");
            }
            """);

        Assert.Equal("global::MyNs.SpaceGame.CreatePlugin()", Publish.DiscoverGameEntryExpression([helper, entry], entry));

        var defOnly = Path.Combine(dir, "DefOnly.cs");
        File.WriteAllText(defOnly, """
            public static class DefOnly
            {
                public static readonly Icicle.Core.PluginDefinition Default = new("def");
            }
            """);
        Assert.Equal("global::DefOnly.Default", Publish.DiscoverGameEntryExpression([defOnly], defOnly));
        Assert.Equal("new global::MyNs.Other()", Publish.DiscoverGameEntryExpression([helper], helper));

        var empty = Path.Combine(dir, "Empty.cs");
        File.WriteAllText(empty, "public static class Empty { }");
        Assert.Throws<IcicleError>(() => Publish.DiscoverGameEntryExpression([empty], empty));

        var tricky = Path.Combine(dir, "Tricky.cs");
        File.WriteAllText(tricky, """
            namespace Demo.Sub
            {
                public static class Decoy
                {
                    /* {
                       public static Icicle.Core.IPlugin CreatePlugin() => null!;
                    */
                    public const string Fake = "public static IPlugin CreatePlugin() { }";
                }

                public static class RealEntry
                {
                    public static Icicle.Core.IPlugin CreatePlugin() => new Icicle.Core.PluginDefinition("real");
                }
            }
            """);
        Assert.Equal("global::Demo.Sub.RealEntry.CreatePlugin()", Publish.DiscoverGameEntryExpression([tricky], tricky));
    }

    [Fact]
    public void PublishDetectsMinimalPluginsAndSkipsUnusedFontsPhysicsAudioUi()
    {
        var projDir = CreateMinimalCSharpProject("lean-proj");
        var sources = Publish.CollectCSharpSources(Path.Combine(projDir, "src"));
        var assetsDir = Path.Combine(projDir, "assets");

        var lean = Publish.DetectFeatures(sources, assetsDir);
        Assert.False(lean.Audio);
        Assert.False(lean.Physics);
        Assert.False(lean.Ui);
        Assert.False(lean.Fonts);

        var leanWeb = Publish.GenerateWebCsproj("Lean", "/repo", Path.Combine(projDir, "src"), sources, features: lean);
        Assert.DoesNotContain("Icicle.UI.csproj", leanWeb);
        Assert.DoesNotContain("Icicle.Text.Fonts.csproj", leanWeb);
        Assert.DoesNotContain("Icicle.Audio.csproj", leanWeb);
        Assert.DoesNotContain("Icicle.Physics.csproj", leanWeb);
        Assert.DoesNotContain("Icicle.Physics.Jolt.csproj", leanWeb);

        var withFonts = Publish.DetectFeatures(sources, assetsDir, includeFonts: true);
        Assert.True(withFonts.Fonts);
        Assert.False(withFonts.Ui);
        Assert.Contains("Icicle.Text.Fonts.csproj", Publish.GenerateWebCsproj("Lean", "/repo", Path.Combine(projDir, "src"), sources, features: withFonts));
        Assert.Contains("BuiltInFonts.Register();", Publish.GenerateWebProgram("global::SampleGame.CreatePlugin()", features: withFonts));

        File.WriteAllText(Path.Combine(assetsDir, "scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            [entities.components."icicle.RigidBody"]
            kind = "dynamic"
            [entities.components."icicle.AudioSource"]
            volume = 1.0
            """);
        var detected = Publish.DetectFeatures(sources, assetsDir);
        Assert.True(detected.Physics);
        Assert.True(detected.Audio);
        Assert.False(detected.Ui);
        Assert.False(detected.Fonts);
    }

    [Fact]
    public async Task PublishDesktopStagesBakedDataNativeLibsLicensesAndCleansTempDir()
    {
        var projDir = CreateMinimalCSharpProject("desk-proj");
        var fakeNativeDir = Path.Combine(_tempRoot, "fake-native");
        Directory.CreateDirectory(fakeNativeDir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            await File.WriteAllBytesAsync(Path.Combine(fakeNativeDir, Publish.SharedLibFileName(lib)), NativeLibraryFixture.Library());

        var outDir = Path.Combine(_tempRoot, "release");
        var seenTempDirs = new List<string>();
        IReadOnlyList<string>? capturedArgs = null;
        string? capturedCsproj = null;

        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            OutDir = outDir,
            Name = "demo-app",
            Bake = true,
            Profile = PublishProfile.Aot,
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (file, args, workDir, ct) =>
            {
                Assert.Equal("dotnet", file);
                capturedArgs = args;
                seenTempDirs.Add(workDir);
                capturedCsproj = await File.ReadAllTextAsync(args[1], ct);
                var oIdx = args.ToList().IndexOf("-o");
                var pubOut = args[oIdx + 1];
                Directory.CreateDirectory(pubOut);
                var exeName = OperatingSystem.IsWindows() ? "demo-app.exe" : "demo-app";
                await File.WriteAllBytesAsync(Path.Combine(pubOut, exeName), [0x7f, 0x45, 0x4c, 0x46], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.Equal(PublishTarget.Desktop, result.Target);
        Assert.Equal(Path.Combine(outDir, $"demo-app-{Publish.ResolveCurrentRid()}"), result.OutputDir);
        Assert.True(File.Exists(result.Entry));
        Assert.True(result.BakedAssets >= 2);
        Assert.True(result.BuildTimestamp is > 0);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "project.icicle")));
        var desktopContentDir = Path.Combine(result.OutputDir, "content");
        Assert.True(File.Exists(Path.Combine(desktopContentDir, $"base-{result.BuildTimestamp}.icpak")));
        Assert.False(File.Exists(Path.Combine(desktopContentDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(desktopContentDir, "*.bin"));
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            Assert.True(File.Exists(Path.Combine(result.OutputDir, Publish.SharedLibFileName(lib))));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, Publish.SharedLibFileName("icicle_webgpu"))));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, Publish.SharedLibFileName("icicle_jolt"))));
        Assert.True(Directory.Exists(Path.Combine(result.OutputDir, "LICENSES")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "GLFW-Zlib.txt")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "stb_vorbis-MIT.txt")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "FTL.txt")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "JoltPhysics-MIT.txt")));
        // PublishAot is scoped to the generated entry .csproj so NuGet restore does not propagate it to netstandard2.0 analyzers.
        Assert.DoesNotContain("-p:PublishAot=true", capturedArgs!);
        Assert.Contains("-p:IcicleExcludeRoslyn=true", capturedArgs!);
        Assert.Contains("<PublishAot>true</PublishAot>", capturedCsproj);
        Assert.Contains("-p:UseArtifactsOutput=true", capturedArgs!);
        var expectedCache = Path.Combine(projDir, ".icicle", "publish-cache", "desktop-aot");
        Assert.Contains($"-p:ArtifactsPath={expectedCache}", capturedArgs!);
        Assert.Contains("Link=\"game/SampleGame.cs\"", capturedCsproj);
        Assert.Contains("Icicle.Host.Desktop.csproj", capturedCsproj);
        Assert.DoesNotContain("Icicle.UI.csproj", capturedCsproj);
        Assert.DoesNotContain("Icicle.Text.Fonts.csproj", capturedCsproj);

        // Temp staging directory must be completely removed.
        Assert.Single(seenTempDirs);
        Assert.False(Directory.Exists(seenTempDirs[0]));
    }

    [Fact]
    public async Task PublishWebStagesWasmBundleWithBakedDataAndNoRuntimeIdentifierAndCleansTempDir()
    {
        var projDir = CreateMinimalCSharpProject("web-proj");
        var outDir = Path.Combine(_tempRoot, "release-web");
        string? capturedCsproj = null;
        string? seenTempDir = null;

        IReadOnlyList<string>? capturedWebArgs = null;
        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = outDir,
            Name = "web-demo",
            Bake = true,
            Profile = PublishProfile.Aot,
            RunProcess = async (file, args, workDir, ct) =>
            {
                Assert.Equal("dotnet", file);
                capturedWebArgs = args;
                seenTempDir = workDir;
                capturedCsproj = await File.ReadAllTextAsync(args[1], ct);
                var oIdx = args.ToList().IndexOf("-o");
                var pubWww = Path.Combine(args[oIdx + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.Equal(PublishTarget.Web, result.Target);
        Assert.Equal(Path.Combine(outDir, "web-demo-web"), result.OutputDir);
        Assert.Equal(Path.Combine(result.OutputDir, "index.html"), result.Entry);
        Assert.True(result.BakedAssets >= 2);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "index.html")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "main.js")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "icicle-browser.js")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-text.wasm")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-text.wasm.br")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-text.wasm.gz")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-jolt.wasm")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-jolt.wasm.br")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "icicle-jolt.wasm.gz")));
        Assert.False(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "JoltPhysics-MIT.txt")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "_framework", "dotnet.js")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "project.icicle")));
        Assert.True(result.BuildTimestamp is > 0);
        var expectedWebPack = $"base-{result.BuildTimestamp}.icpak";
        var webContentDir = Path.Combine(result.OutputDir, "content");
        Assert.True(File.Exists(Path.Combine(webContentDir, expectedWebPack)));
        Assert.True(File.Exists(Path.Combine(webContentDir, ContentPack.IndexFileName)));
        Assert.Equal(
            [expectedWebPack],
            ContentPack.ParsePackIndex(await File.ReadAllTextAsync(Path.Combine(webContentDir, ContentPack.IndexFileName))));
        Assert.False(File.Exists(Path.Combine(webContentDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(webContentDir, "*.bin"));
        Assert.Equal("application/octet-stream", PreviewServer.MimeTypeForPath(expectedWebPack));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "FTL.txt")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "LICENSES", "HarfBuzz-MIT.txt")));

        Assert.Contains("<UseMonoRuntime>true</UseMonoRuntime>", capturedCsproj);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", capturedCsproj);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", capturedCsproj);
        Assert.Contains($"-p:ArtifactsPath={Path.Combine(projDir, ".icicle", "publish-cache", "web-aot")}", capturedWebArgs!);
        Assert.DoesNotContain("<RuntimeIdentifier>", capturedCsproj);
        Assert.False(Directory.Exists(seenTempDir));

        var noBakeErr = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "web-nobake"),
            Name = "web-demo",
            Bake = false,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, noBakeErr.Code);
    }

    [Fact]
    public async Task PublishWebSkipsTextWasmWithoutUiOrFontsAndIncludesWhenRequested()
    {
        var leanProj = CreateMinimalCSharpProject("web-no-text");
        var leanOut = Path.Combine(_tempRoot, "out-no-text");
        string? leanProgram = null;
        bool stagedTextWasmForLean = false;

        var leanRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = leanProj,
            Target = PublishTarget.Web,
            OutDir = leanOut,
            Name = "lean-web",
            Bake = true,
            Profile = PublishProfile.Aot,
            RunProcess = async (_, args, workDir, ct) =>
            {
                leanProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                stagedTextWasmForLean = File.Exists(Path.Combine(workDir, "wwwroot", "icicle-text.wasm"));
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot");
                Directory.CreateDirectory(Path.Combine(pubWww, "_framework"));
                await File.WriteAllTextAsync(Path.Combine(pubWww, "_framework", "dotnet.js"), "export const dotnet = {};", ct);
                // Simulate stale cached precompressed text artifacts from a prior run.
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-text.wasm"), [0x00, 0x61, 0x73, 0x6d], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-text.wasm.br"), [1, 2], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-text.wasm.gz"), [3, 4], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.False(stagedTextWasmForLean);
        Assert.False(File.Exists(Path.Combine(leanRes.OutputDir, "icicle-text.wasm")));
        Assert.False(File.Exists(Path.Combine(leanRes.OutputDir, "icicle-text.wasm.br")));
        Assert.False(File.Exists(Path.Combine(leanRes.OutputDir, "icicle-text.wasm.gz")));
        Assert.Contains("PublishedWebGame.BootAsync(bridgeUrl, null, rootUrl,", leanProgram!);
        Assert.DoesNotContain("icicle-text.wasm", await File.ReadAllTextAsync(Path.Combine(leanRes.OutputDir, "main.js")));

        // IncludeFonts = true keeps icicle-text.wasm and loads BrowserTextBackend.
        var fontsOut = Path.Combine(_tempRoot, "out-with-fonts");
        string? fontsProgram = null;
        var fontsRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = leanProj,
            Target = PublishTarget.Web,
            OutDir = fontsOut,
            Name = "fonts-web",
            Bake = true,
            Profile = PublishProfile.Aot,
            IncludeFonts = true,
            RunProcess = async (_, args, workDir, ct) =>
            {
                fontsProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot");
                Directory.CreateDirectory(Path.Combine(pubWww, "_framework"));
                await File.WriteAllTextAsync(Path.Combine(pubWww, "_framework", "dotnet.js"), "export const dotnet = {};", ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-text.wasm.br"), [1, 2], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-text.wasm.gz"), [3, 4], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.True(File.Exists(Path.Combine(fontsRes.OutputDir, "icicle-text.wasm")));
        Assert.True(File.Exists(Path.Combine(fontsRes.OutputDir, "icicle-text.wasm.br")));
        Assert.True(File.Exists(Path.Combine(fontsRes.OutputDir, "icicle-text.wasm.gz")));
        Assert.Contains("PublishedWebGame.BootAsync(bridgeUrl, textWasmUrl, rootUrl,", fontsProgram!);
        Assert.Contains("BuiltInFonts.Register();", fontsProgram!);
        Assert.Contains("icicle-text.wasm", await File.ReadAllTextAsync(Path.Combine(fontsRes.OutputDir, "main.js")));

        // UI usage also enables icicle-text.wasm without explicit IncludeFonts.
        var uiProj = CreateMinimalCSharpProject("web-with-ui");
        await File.WriteAllTextAsync(Path.Combine(uiProj, "src", "SampleGame.cs"), """
            using Icicle.Core;
            using Icicle.UI;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.ui");
            }
            """);
        string? uiProgram = null;
        var uiRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = uiProj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-with-ui"),
            Name = "ui-web",
            Bake = true,
            Profile = PublishProfile.Aot,
            RunProcess = async (_, args, workDir, ct) =>
            {
                uiProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.True(File.Exists(Path.Combine(uiRes.OutputDir, "icicle-text.wasm")));
        Assert.Contains("PublishedWebGame.BootAsync(bridgeUrl, textWasmUrl, rootUrl,", uiProgram!);
        Assert.Contains("icicle-text.wasm", await File.ReadAllTextAsync(Path.Combine(uiRes.OutputDir, "main.js")));
    }

    [Fact]
    public async Task PublishWebThreadsGeneratesWorkerAndOffscreenCanvasBootstrap()
    {
        var projDir = CreateMinimalCSharpProject("web-threads");
        string? capturedCsproj = null;
        IReadOnlyList<string>? capturedArgs = null;

        var threadedRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-threads"),
            Name = "mt-demo",
            Bake = true,
            Profile = PublishProfile.Aot,
            WasmThreads = true,
            RunProcess = async (_, args, _, ct) =>
            {
                capturedArgs = args;
                capturedCsproj = await File.ReadAllTextAsync(args[1], ct);
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.Contains("<WasmEnableThreads>true</WasmEnableThreads>", capturedCsproj!);
        Assert.Contains($"-p:ArtifactsPath={Path.Combine(projDir, ".icicle", "publish-cache", "web-mt-aot")}", capturedArgs!);
        Assert.False(File.Exists(Path.Combine(threadedRes.OutputDir, "icicle-text.wasm")));

        var mainJsPath = Path.Combine(threadedRes.OutputDir, "main.js");
        var workerJsPath = Path.Combine(threadedRes.OutputDir, "worker.js");
        Assert.True(File.Exists(mainJsPath));
        Assert.True(File.Exists(workerJsPath));

        var mainJs = await File.ReadAllTextAsync(mainJsPath);
        Assert.Contains("transferControlToOffscreen", mainJs);
        Assert.Contains("./worker.js", mainJs);
        Assert.Contains("type: 'module'", mainJs);
        Assert.Contains("[offscreen]", mainJs);
        Assert.Contains("ResizeObserver", mainJs);
        foreach (var ev in new[] { "pointerdown", "pointermove", "pointerup", "pointercancel", "wheel", "keydown", "keyup" })
            Assert.Contains(ev, mainJs);
        Assert.Contains("icicle:error", mainJs);
        Assert.DoesNotContain("import { dotnet }", mainJs);
        Assert.Contains("import.meta.resolve('./_framework/dotnet.js')", mainJs);
        // The worker has no localStorage: the page answers its storage requests.
        Assert.Contains("from './icicle-browser.js';", mainJs);
        Assert.Contains("reportFailure(data.code)", mainJs);
        Assert.Contains("watchWindowFocus(document", mainJs);
        Assert.Contains("event: { type }", mainJs);
        Assert.Contains("serveWorkerStorage(worker);", mainJs);

        var workerJs = await File.ReadAllTextAsync(workerJsPath);
        Assert.Contains("./icicle-browser.js", workerJs);
        Assert.Contains("attachWorkerCanvasHost", workerJs);
        Assert.Contains("registerOffscreenCanvas", workerJs);
        Assert.Contains("./_framework/dotnet.js", workerJs);
        Assert.Contains("init.dotnetUrl", workerJs);
        var sidecarIdx = workerJs.IndexOf("dotnetSidecar", StringComparison.Ordinal);
        var importIdx = workerJs.IndexOf("await import(dotnetUrl)", StringComparison.Ordinal);
        Assert.True(sidecarIdx >= 0 && importIdx > sidecarIdx, "globalThis.dotnetSidecar must be set before importing dotnet.js in a Dedicated Worker.");
        Assert.Contains("DangerousAllowBlockingWait", workerJs);
        Assert.Contains("pthreadPoolInitialSize", workerJs);
        Assert.Contains("WorkerGlobalScope", workerJs);
        Assert.Contains("icicle:ready", workerJs);
        Assert.Contains("icicle:error", workerJs);
        Assert.DoesNotContain("document.", workerJs);
        Assert.DoesNotContain("window.", workerJs);
        Assert.DoesNotContain("icicle-text.wasm", workerJs);

        var workerWithText = Publish.GenerateWebWorkerJs(includeTextWasm: true);
        Assert.Contains("icicle-text.wasm", workerWithText);
        Assert.Contains("BootAsync(bridgeUrl, textWasmUrl, rootUrl)", workerWithText);

        await AssertJsModuleSyntaxAsync("main-single.mjs", Publish.GenerateWebMainJs(includeTextWasm: false, wasmThreads: false));
        await AssertJsModuleSyntaxAsync("main-single-text.mjs", Publish.GenerateWebMainJs(includeTextWasm: true, wasmThreads: false));
        await AssertJsModuleSyntaxAsync("main-threads.mjs", mainJs);
        await AssertJsModuleSyntaxAsync("worker-notext.mjs", workerJs);
        await AssertJsModuleSyntaxAsync("worker-text.mjs", workerWithText);

        // Single-threaded publish must not leave worker.js behind.
        var singleRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-single"),
            Name = "st-demo",
            Bake = true,
            Profile = PublishProfile.Aot,
            WasmThreads = false,
            RunProcess = async (_, args, _, ct) =>
            {
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot");
                Directory.CreateDirectory(Path.Combine(pubWww, "_framework"));
                await File.WriteAllTextAsync(Path.Combine(pubWww, "_framework", "dotnet.js"), "export const dotnet = {};", ct);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "worker.js"), "// stale", ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "worker.js.br"), [1], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "worker.js.gz"), [2], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });
        Assert.False(File.Exists(Path.Combine(singleRes.OutputDir, "worker.js")));
        Assert.False(File.Exists(Path.Combine(singleRes.OutputDir, "worker.js.br")));
        Assert.False(File.Exists(Path.Combine(singleRes.OutputDir, "worker.js.gz")));
    }

    [Fact]
    public async Task PublishIncludesJoltArtifactsOnlyWhenPhysicsIsDetected()
    {
        // Lean web publish deletes stale icicle-jolt.wasm* and omits BrowserJoltBridge.
        var leanProj = CreateMinimalCSharpProject("web-no-jolt");
        string? leanProgram = null;
        var stagedJoltForLean = false;
        var leanWebRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = leanProj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-no-jolt"),
            Name = "lean-jolt",
            Bake = true,
            Profile = PublishProfile.Aot,
            RunProcess = async (_, args, workDir, ct) =>
            {
                leanProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                stagedJoltForLean = File.Exists(Path.Combine(workDir, "wwwroot", "icicle-jolt.wasm"));
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot");
                Directory.CreateDirectory(Path.Combine(pubWww, "_framework"));
                await File.WriteAllTextAsync(Path.Combine(pubWww, "_framework", "dotnet.js"), "export const dotnet = {};", ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-jolt.wasm"), [0x00, 0x61, 0x73, 0x6d], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-jolt.wasm.br"), [1, 2], ct);
                await File.WriteAllBytesAsync(Path.Combine(pubWww, "icicle-jolt.wasm.gz"), [3, 4], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });
        Assert.False(stagedJoltForLean);
        Assert.False(File.Exists(Path.Combine(leanWebRes.OutputDir, "icicle-jolt.wasm")));
        Assert.False(File.Exists(Path.Combine(leanWebRes.OutputDir, "icicle-jolt.wasm.br")));
        Assert.False(File.Exists(Path.Combine(leanWebRes.OutputDir, "icicle-jolt.wasm.gz")));
        Assert.DoesNotContain("BrowserJoltBridge", leanProgram!);
        Assert.DoesNotContain("icicle-jolt.wasm", await File.ReadAllTextAsync(Path.Combine(leanWebRes.OutputDir, "main.js")));

        // Physics project gets icicle-jolt.wasm + license + BrowserJoltBridge on Web, and libicicle_jolt + license on Desktop.
        var physProj = CreateMinimalCSharpProject("proj-with-jolt");
        await File.WriteAllTextAsync(Path.Combine(physProj, "src", "SampleGame.cs"), """
            using Icicle.Core;
            using Icicle.Physics.Jolt;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.phys", requires: [JoltPhysicsPlugin.Instance]);
            }
            """);

        string? physWebProgram = null;
        string? physWebCsproj = null;
        var physWebRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = physProj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-with-jolt-web"),
            Name = "phys-web",
            Bake = true,
            Profile = PublishProfile.Aot,
            RunProcess = async (_, args, workDir, ct) =>
            {
                physWebCsproj = await File.ReadAllTextAsync(args[1], ct);
                physWebProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });
        Assert.Contains("Icicle.Physics.Jolt.csproj", physWebCsproj!);
        Assert.Contains("BrowserJoltBridge.LoadAsync(bridgeUrl, joltWasmUrl)", physWebProgram!);
        Assert.Contains("JoltPhysicsBackend.RegisterDefaultBridge(", physWebProgram!);
        Assert.Contains("BootAsync(string bridgeUrl, string joltWasmUrl, string rootUrl)", physWebProgram!);
        Assert.True(File.Exists(Path.Combine(physWebRes.OutputDir, "icicle-jolt.wasm")));
        Assert.True(File.Exists(Path.Combine(physWebRes.OutputDir, "LICENSES", "JoltPhysics-MIT.txt")));
        var physMainJs = await File.ReadAllTextAsync(Path.Combine(physWebRes.OutputDir, "main.js"));
        Assert.Contains("icicle-jolt.wasm", physMainJs);
        Assert.Contains("BootAsync(bridgeUrl, joltWasmUrl, rootUrl)", physMainJs);
        await AssertJsModuleSyntaxAsync("main-jolt.mjs", physMainJs);
        var workerBoth = Publish.GenerateWebWorkerJs(includeTextWasm: true, includeJoltWasm: true);
        Assert.Contains("BootAsync(bridgeUrl, textWasmUrl, joltWasmUrl, rootUrl)", workerBoth);
        await AssertJsModuleSyntaxAsync("worker-text-jolt.mjs", workerBoth);

        var fakeNativeDir = Path.Combine(_tempRoot, "fake-native-jolt");
        Directory.CreateDirectory(fakeNativeDir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text", "icicle_jolt" })
            await File.WriteAllBytesAsync(Path.Combine(fakeNativeDir, Publish.SharedLibFileName(lib)), NativeLibraryFixture.Library());

        string? physDeskCsproj = null;
        string? physDeskProgram = null;
        var physDeskRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = physProj,
            Target = PublishTarget.Desktop,
            OutDir = Path.Combine(_tempRoot, "out-with-jolt-desk"),
            Name = "phys-desk",
            Bake = true,
            Profile = PublishProfile.Aot,
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (_, args, workDir, ct) =>
            {
                physDeskCsproj = await File.ReadAllTextAsync(args[1], ct);
                physDeskProgram = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var pubOut = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(pubOut);
                var exeName = OperatingSystem.IsWindows() ? "phys-desk.exe" : "phys-desk";
                await File.WriteAllBytesAsync(Path.Combine(pubOut, exeName), [0x7f, 0x45, 0x4c, 0x46], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });
        Assert.Contains("Icicle.Physics.Jolt.csproj", physDeskCsproj!);
        Assert.Contains("JoltPhysicsPlugin.Instance", physDeskProgram!);
        Assert.True(File.Exists(Path.Combine(physDeskRes.OutputDir, Publish.SharedLibFileName("icicle_jolt"))));
        Assert.True(File.Exists(Path.Combine(physDeskRes.OutputDir, "LICENSES", "JoltPhysics-MIT.txt")));
    }

    [Fact]
    public async Task PublishRollsBackPartialOutputOnBrokenAssetRefAndRejectsInvalidTargets()
    {
        var projDir = CreateMinimalCSharpProject("broken-proj");
        await File.WriteAllTextAsync(
            Path.Combine(projDir, "assets", "scenes", "main.scene"),
            """
            id = "sc00000001"
            format = "icicle.scene@1"
            [[entities]]
            id = "e1"
            [entities."game.Ref"]
            tex = "icicle.texture:missing999"
            """);

        var outDir = Path.Combine(_tempRoot, "rollback-out");
        var err = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = outDir,
            Name = "broken",
            RunProcess = (_, _, _, _) => Task.FromResult(new PublishProcessResult(0, string.Empty, string.Empty)),
        }));
        Assert.Contains("missing999", err.Message);
        Assert.False(Directory.Exists(outDir));

        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = outDir,
            Name = "../escape",
        }));

        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = Path.Combine(_tempRoot, "not-a-project"),
            Target = PublishTarget.Web,
            OutDir = outDir,
        }));
    }

    [Fact]
    public async Task RepublishKeepsPreviousReleaseIntactWhenPublishFailsOrIsCancelledAndReplacesItOnSuccess()
    {
        var projDir = CreateMinimalCSharpProject("republish-proj");
        var outDir = Path.Combine(_tempRoot, "republish-out");
        var releaseDir = Path.Combine(outDir, "game-web");
        Directory.CreateDirectory(releaseDir);
        var keep = Path.Combine(releaseDir, "keep.txt");
        await File.WriteAllTextAsync(keep, "previous release");

        PublishProjectOptions Web(PublishProcessRunner run) => new()
        {
            ProjectDir = projDir,
            Target = PublishTarget.Web,
            OutDir = outDir,
            Name = "game",
            RunProcess = run,
        };

        var failed = await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(
            Web((_, _, _, _) => Task.FromResult(new PublishProcessResult(1, string.Empty, "compile error")))));
        Assert.Contains("compile error", failed.Message);
        Assert.Equal([keep], Directory.GetFileSystemEntries(releaseDir));
        Assert.Equal("previous release", await File.ReadAllTextAsync(keep));
        Assert.Equal([releaseDir], Directory.GetFileSystemEntries(outDir));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Publish.PublishProjectAsync(
            Web((_, _, _, _) => throw new OperationCanceledException())));
        Assert.Equal([keep], Directory.GetFileSystemEntries(releaseDir));
        Assert.Equal([releaseDir], Directory.GetFileSystemEntries(outDir));

        var result = await Publish.PublishProjectAsync(Web((_, _, _, _) =>
            Task.FromResult(new PublishProcessResult(0, string.Empty, string.Empty))));
        Assert.Equal(releaseDir, result.OutputDir);
        Assert.False(File.Exists(keep));
        Assert.True(File.Exists(Path.Combine(releaseDir, "index.html")));
        Assert.True(File.Exists(Path.Combine(releaseDir, "content", $"base-{result.BuildTimestamp}.icpak")));
        Assert.Equal([releaseDir], Directory.GetFileSystemEntries(outDir));
    }

    [Fact]
    public async Task UnbakedDesktopRepublishIntoProjectDirDoesNotCopyPreviousReleaseIntoNewOne()
    {
        var projDir = CreateMinimalCSharpProject("unbaked-in-place");
        var fakeNativeDir = Path.Combine(_tempRoot, "fake-native-unbaked");
        Directory.CreateDirectory(fakeNativeDir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            await File.WriteAllBytesAsync(Path.Combine(fakeNativeDir, Publish.SharedLibFileName(lib)), NativeLibraryFixture.Library());

        Task<PublishProjectResult> PublishAsync() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            OutDir = projDir,
            Name = "app",
            Bake = false,
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (_, args, _, ct) =>
            {
                var pubOut = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(pubOut);
                await File.WriteAllBytesAsync(Path.Combine(pubOut, OperatingSystem.IsWindows() ? "app.exe" : "app"), [0x7f], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        var first = await PublishAsync();
        var second = await PublishAsync();
        Assert.Equal(first.OutputDir, second.OutputDir);
        Assert.True(File.Exists(second.Entry));
        Assert.False(Directory.Exists(Path.Combine(second.OutputDir, Path.GetFileName(second.OutputDir))));

        // Leftovers of an interrupted publish sit beside the release, inside the Project.
        var leftover = Path.Combine(projDir, PublishStage.PreviousName(Path.GetFileName(second.OutputDir)));
        Directory.CreateDirectory(leftover);
        await File.WriteAllBytesAsync(Path.Combine(leftover, "junk.bin"), [1]);
        // A user's dotfile that only looks like a leftover is Project content.
        await File.WriteAllBytesAsync(Path.Combine(projDir, ".env.staging-eu"), [1]);
        var third = await PublishAsync();
        var junk = Directory.GetFiles(third.OutputDir, "junk.bin", SearchOption.AllDirectories);
        Assert.True(junk.Length == 0, string.Join("\n", junk));
        Assert.True(File.Exists(Path.Combine(third.OutputDir, ".env.staging-eu")));

        if (OperatingSystem.IsWindows())
            return;
        // A previous release that cannot be deleted is reported, not left behind silently.
        var locked = Path.Combine(third.OutputDir, "locked");
        Directory.CreateDirectory(locked);
        await File.WriteAllBytesAsync(Path.Combine(locked, "f"), [1]);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var error = await Assert.ThrowsAsync<IcicleError>(PublishAsync);
            Assert.Contains("previous release", error.Message);
            Assert.True(File.Exists(third.Entry));
        }
        finally
        {
            foreach (var dir in Directory.GetDirectories(projDir, "locked", SearchOption.AllDirectories))
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private async Task AssertJsModuleSyntaxAsync(string fileName, string source)
    {
        var nodePath = FindEmscriptenNode();
        if (nodePath is null) return;
        var path = Path.Combine(_tempRoot, fileName);
        await File.WriteAllTextAsync(path, source, Encoding.UTF8);
        var psi = new ProcessStartInfo(nodePath) { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add("--check");
        psi.ArgumentList.Add(path);
        using var proc = Process.Start(psi)!;
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"node --check failed for {fileName}:\n{stderr}");
    }

    private static string? FindEmscriptenNode()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrEmpty(dotnetRoot)) return null;
        var packsDir = Path.Combine(dotnetRoot, "packs");
        if (!Directory.Exists(packsDir)) return null;
        var exe = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var pack in Directory.EnumerateDirectories(packsDir, "Microsoft.NET.Runtime.Emscripten.*.Node.*"))
        {
            foreach (var ver in Directory.EnumerateDirectories(pack))
            {
                var candidate = Path.Combine(ver, "tools", "bin", exe);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private string CreateMinimalCSharpProject(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "scenes"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "textures"));

        File.WriteAllText(Path.Combine(root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:gm00000001"
            startScene = "icicle.scene:sc00000001"
            assets = "assets"
            code = "src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        File.WriteAllText(Path.Combine(root, "src", "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        File.WriteAllText(Path.Combine(root, "src", "SampleGame.cs.uid"), "id = \"gm00000001\"\n");
        File.WriteAllText(Path.Combine(root, "assets", "scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            """);
        File.WriteAllBytes(
            Path.Combine(root, "assets", "textures", "dot.png"),
            NativePng.Encode(new RgbaImage(2, 2, new byte[16])));
        File.WriteAllText(Path.Combine(root, "assets", "textures", "dot.png.import"), "id = \"tx00000001\"\n");
        return root;
    }

    private static async Task<string> SendRawGetAsync(string host, int port, string rawPath)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port);
        await using var stream = tcp.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: {host}:{port}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
