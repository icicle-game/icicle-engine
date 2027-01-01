using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor;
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
        Assert.DoesNotContain("UseMonoRuntime", project);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, entryPoint)));
        var boot = await File.ReadAllTextAsync(Path.Combine(result.OutputDir, "MobileBoot.cs"));
        if (target == PublishTarget.Android)
            Assert.Contains(await MobileContent.DigestAsync(result.OutputDir, "content/base-123456.icpak", default), boot);
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "content", "base-123456.icpak")));
        Assert.True(File.Exists(Path.Combine(result.OutputDir, "project.icicle")));
        if (target == PublishTarget.Ios) Assert.True(File.Exists(Path.Combine(result.OutputDir, "Info.plist")));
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
            using Icicle.Core;
            using Icicle.Host.Native;
            using Icicle.Render;
            using Icicle.Text.Fonts;

            namespace Icicle.Published;

            internal static class MobileBoot
            {
                internal const string Pack = "content/base-7.icpak";
                internal const string Digest = "{{digest}}";

                internal static Task StartAsync(MobileGame game, string root, string storage, CancellationToken ct)
                {
                    game.UseAudio();
                    BuiltInFonts.Register();
                    return game.StartAsync(root, storage, static () => global::Demo.Game.CreatePlugin(),
                    new EnginePlugins(
                        [
                            RenderPlugins.Default,
                            InputPlugin.Instance,
                        ],
                        [
                            AudioPlugin.Instance,
                        ]), splash: true, ct);
                }
            }
            """, Publish.GenerateMobileBoot("global::Demo.Game.CreatePlugin()", new PublishFeatures(["icicle.audio"], Text: true), "content/base-7.icpak", digest));
        var ios = Publish.GenerateMobileBoot("new global::Demo.Game()", new PublishFeatures(["icicle.net"]), "content/base-7.icpak", digest: null, splash: false);
        Assert.Contains("return game.StartAsync(root, storage, static () => new global::Demo.Game(),", ios);
        Assert.Contains("]), splash: false, ct);", ios);
        Assert.DoesNotContain("Digest", ios);
        Assert.DoesNotContain("Android", ios);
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
    public void APublishedPageShowsTheSplashScreenUntilTheGameHasStartedUnlessItIsLeftOut()
    {
        var html = Publish.GenerateWebIndexHtml("Test");
        Assert.Contains("    <div id=\"splash\">\n      <svg viewBox=", html);
        Assert.Contains("\n      #splash {\n", html);
        Assert.Contains("icicle:started", html);
        Assert.DoesNotContain("<div id=\"splash\">", Publish.GenerateWebIndexHtml("Test", splash: false));
        Assert.DoesNotContain("#splash {", Publish.GenerateWebIndexHtml("Test", splash: false));
        foreach (var script in new[] { Publish.GenerateWebMainJs(), Publish.GenerateWebWorkerJs() })
            Assert.True(script.IndexOf("WebBoot.BootAsync", StringComparison.Ordinal) < script.IndexOf("reportStarted();", StringComparison.Ordinal));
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
        await File.WriteAllBytesAsync(Path.Combine(webDir, "pic.png"), PngCodec.Encode(new RgbaImage(1, 1, [255, 0, 0, 255])));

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

        var aotCsproj = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]));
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

        var aotWithImporters = Publish.GenerateDesktopCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([], Importers: true));
        Assert.Contains("<PublishAot>true</PublishAot>", aotWithImporters);
        Assert.Contains("<InvariantGlobalization>true</InvariantGlobalization>", aotWithImporters);
        Assert.Contains("Icicle.Importers.csproj", aotWithImporters);

        var webCsproj = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]));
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

        var webAotThreaded = Publish.GenerateWebCsproj("MyGame", repo, codeDir, sources, new PublishFeatures([]), profile: PublishProfile.Aot, wasmThreads: true);
        Assert.Contains("<RunAOTCompilation>true</RunAOTCompilation>", webAotThreaded);
        Assert.Contains("<WasmStripILAfterAOT>true</WasmStripILAfterAOT>", webAotThreaded);
        Assert.Contains("<WasmEnableThreads>true</WasmEnableThreads>", webAotThreaded);

        var html = Publish.GenerateWebIndexHtml("A <B> & \"C\"");
        Assert.Contains("<title>A &lt;B&gt; &amp; &quot;C&quot;</title>", html);
        Assert.Contains("id=\"icicle-canvas\" tabindex=\"0\" autofocus", html);
        Assert.Contains("<script type=\"importmap\"></script>", html);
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

    private const string EngineLicenses = "LICENSES/FidelityFX-FSR-MIT.txt LICENSES/dotnet-LICENSE.txt LICENSES/dotnet-ThirdPartyNotices.txt ";
    private const string WebGpuLicenses = "LICENSES/LICENSE.wgpu-native-APACHE LICENSES/LICENSE.wgpu-native-MIT ";
    private const string TextLicenses = "LICENSES/FTL.txt LICENSES/HarfBuzz-MIT.txt ";
    private const string SoundLicenses = "LICENSES/IRC_Composite-PublicDomain.txt LICENSES/miniaudio-MIT-0.txt LICENSES/stb_vorbis-MIT.txt ";
    private const string FontLicenses = "LICENSES/Lucide-ISC.txt LICENSES/OFL-1.1-Inter.txt LICENSES/OFL-1.1-JetBrainsMono.txt LICENSES/OFL-1.1-NotoSansSC.txt ";
    private const string UiLicenses = "LICENSES/WindowsTerminal-MIT.txt " + FontLicenses;

    /// <summary>What a release has of the engine beside its code, the calls that make it ready and the permissions: without any Plugin, and what each Plugin adds. One that is not here adds nothing.</summary>
    private static (string Always, Dictionary<string, string> Brought) WhatIsCarried(PublishTarget target) => target switch
    {
        PublishTarget.Desktop => (
            "wgpu_native icicle_desktop icicle_text LICENSES/GLFW-Zlib.txt " + EngineLicenses + WebGpuLicenses + TextLicenses + SoundLicenses,
            new()
            {
                ["icicle.physics.jolt"] = "icicle_jolt LICENSES/JoltPhysics-MIT.txt",
                ["icicle.ui"] = "BuiltInFonts.Register " + UiLicenses,
            }),
        PublishTarget.Web => (
            "icicle-browser.js " + EngineLicenses,
            new()
            {
                ["icicle.physics.jolt"] = "icicle-jolt.wasm JoltPhysicsBackend.RegisterDefaultBridge BrowserJoltBridge.LoadAsync LICENSES/JoltPhysics-MIT.txt",
                ["icicle.net"] = "icicle-net.js BrowserConnection.LoadAsync",
                ["icicle.ui"] = "icicle-text.wasm BrowserTextBackend.RegisterAsync BuiltInFonts.Register " + TextLicenses + UiLicenses,
            }),
        _ => (
            "wgpu_native icicle_text " + (target == PublishTarget.Android ? "LICENSES/dotnet-android-ThirdPartyNotices.txt " : "") + EngineLicenses + WebGpuLicenses + TextLicenses,
            new()
            {
                ["icicle.physics.jolt"] = "icicle_jolt LICENSES/JoltPhysics-MIT.txt",
                ["icicle.audio"] = "icicle_mobile_audio game.UseAudio " + SoundLicenses,
                ["icicle.net"] = target == PublishTarget.Android ? "android.permission.INTERNET" : "",
                ["icicle.ui"] = "BuiltInFonts.Register " + UiLicenses,
            }),
    };

    [Theory]
    [InlineData(PublishTarget.Desktop)]
    [InlineData(PublishTarget.Web)]
    [InlineData(PublishTarget.Android)]
    [InlineData(PublishTarget.Ios)]
    public async Task AReleaseCarriesWhatThePluginsThatAreOnBringAndNothingElse(PublishTarget target)
    {
        var (always, brought) = WhatIsCarried(target);
        string[] all = [.. CliEnginePlugins.Default.Optional.Select(static plugin => plugin.Name)];
        foreach (var on in (string[][])[[], .. brought.Keys.Select(static plugin => (string[])[plugin]), all])
        {
            var expected = on.Select(plugin => brought.GetValueOrDefault(plugin, "")).Prepend(always).SelectMany(static text => text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(expected.Distinct().Order(StringComparer.Ordinal), await CarriedAsync(target, on));
        }
    }

    [Fact]
    public async Task ReleasesWhoseCodeDrawsTextCarryTheFontsWithoutTheUi()
    {
        foreach (var target in new[] { PublishTarget.Desktop, PublishTarget.Web, PublishTarget.Android })
            Assert.Equal((await CarriedAsync(target, ["icicle.ui"])).Except(["LICENSES/WindowsTerminal-MIT.txt"]), await CarriedAsync(target, [], includeFonts: true));
    }

    /// <summary>A release with loose Assets imports them while it runs.</summary>
    [Fact]
    public async Task AReleaseThatIsNotBakedNamesWhoseCodeImports() =>
        Assert.Equal(["LICENSES/MikkTSpace-Zlib.txt", "LICENSES/meshoptimizer-MIT.txt"],
            (await CarriedAsync(PublishTarget.Desktop, [], bake: false)).Except(await CarriedAsync(PublishTarget.Desktop, [])));

    [Theory]
    [InlineData(PublishTarget.Desktop, "Native/Desktop/Licenses/GLFW-Zlib.txt")]
    [InlineData(PublishTarget.Web, "Native/Text/Licenses/FTL.txt")]
    [InlineData(PublishTarget.Android, "Native/WebGpu/LICENSE.wgpu-native-MIT")]
    public async Task AReleaseWithoutTheLicenceOfWhatItCarriesIsRefusedBeforeAnythingIsBuilt(PublishTarget target, string license)
    {
        var engine = Path.Combine(_tempRoot, "engine");
        foreach (var folder in new[] { "Src/Icicle.Host.Native/Licenses", "Src/Icicle.Importers/Licenses", "Src/Icicle.Render/Licenses", "Src/Icicle.UI/Licenses", "Native/Desktop/Licenses", "Native/Text/Licenses", "Native/WebGpu", "Native/Wasm", "Src/Icicle.Host.Browser/wwwroot", "Mobile/Android" })
        {
            var to = Directory.CreateDirectory(Path.Combine(engine, folder)).FullName;
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Publish.FindRepoRoot()!, folder))) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
        File.Delete(Path.Combine(engine, license));

        var error = await Assert.ThrowsAsync<IcicleError>(() => CarriedAsync(target, ["icicle.ui"], repoRoot: engine, build: false));
        Assert.Contains(license, error.Message);
    }

    /// <summary>What a release of a Project with these Plugins has of the engine beside its code, the calls that make it ready and the permissions.</summary>
    private async Task<string[]> CarriedAsync(PublishTarget target, string[] plugins, bool includeFonts = false, string? repoRoot = null, bool build = true, bool bake = true)
    {
        var project = CreateMinimalCSharpProject($"carried-{Guid.NewGuid():N}");
        foreach (var plugin in plugins) TurnOn(project, plugin);
        var libraries = Directory.CreateDirectory(Path.Combine(_tempRoot, "libraries")).FullName;
        string[] names = ["wgpu_native", "icicle_desktop", "icicle_text", "icicle_jolt"];
        foreach (var name in names)
            await File.WriteAllBytesAsync(Path.Combine(libraries, Publish.SharedLibFileName(name)), NativeLibraryFixture.Library());

        var program = "";
        var result = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = project,
            Target = target,
            OutDir = Path.Combine(_tempRoot, "carried"),
            Name = "demo",
            IncludeFonts = includeFonts,
            Bake = bake,
            NativeBuildDir = libraries,
            RepoRoot = repoRoot,
            RunProcess = async (_, args, workDir, ct) =>
            {
                Assert.True(build, "Nothing is built.");
                program = await File.ReadAllTextAsync(Path.Combine(workDir, "Program.cs"), ct);
                var to = Directory.CreateDirectory(args[args.ToList().IndexOf("-o") + 1]).FullName;
                await File.WriteAllTextAsync(Path.Combine(to, OperatingSystem.IsWindows() ? "demo.exe" : "demo"), "", ct);
                return new PublishProcessResult(0, "", "");
            },
        });

        string[] files = [.. Directory.EnumerateFiles(result.OutputDir, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(result.OutputDir, file).Replace('\\', '/'))];
        var linked = names.Where(name => files.Contains(Publish.SharedLibFileName(name)));
        if (target is PublishTarget.Android or PublishTarget.Ios)
        {
            program = await File.ReadAllTextAsync(Path.Combine(result.OutputDir, "MobileBoot.cs"));
            linked = Regex.Matches(await File.ReadAllTextAsync(result.Entry), @"(?:android-arm64/lib(\w+)\.so|\$\(RuntimeIdentifier\)/lib(\w+)\.a)").Select(static library => library.Groups[1].Value + library.Groups[2].Value);
        }
        var calls = Regex.Matches(program, @"(\w+\.(?:Register\w*|LoadAsync|UseAudio)|android\.permission\.\w+)[(""]").Select(static call => call.Groups[1].Value);
        return
        [
            .. files.Where(static file => file.StartsWith("LICENSES/", StringComparison.Ordinal) || file.StartsWith("icicle-", StringComparison.Ordinal))
                .Concat(linked).Concat(calls).Order(StringComparer.Ordinal),
        ];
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

        var mainJsPath = Path.Combine(threadedRes.OutputDir, "main.js");
        var workerJsPath = Path.Combine(threadedRes.OutputDir, "worker.js");
        Assert.True(File.Exists(mainJsPath));
        Assert.True(File.Exists(workerJsPath));

        var mainJs = await File.ReadAllTextAsync(mainJsPath);
        var workerJs = await File.ReadAllTextAsync(workerJsPath);
        // The two scripts only name files; both halves of the page live in icicle-browser.js, next to them.
        var browserJs = await File.ReadAllTextAsync(Path.Combine(threadedRes.OutputDir, "icicle-browser.js"));
        foreach (var (script, imports) in new[] { (mainJs, "giveCanvasToWorker, reportFailure"), (workerJs, "holdThreadStarts, receiveCanvas, reportFailure, reportStarted") })
        {
            Assert.StartsWith($"import {{ {imports} }} from './icicle-browser.js';", script);
            foreach (var name in imports.Split(", ")) Assert.Contains($"export function {name}(", browserJs);
        }
        Assert.Contains("giveCanvasToWorker('#icicle-canvas', worker, dotnetUrl)", mainJs);
        Assert.Contains("new URL('./worker.js', import.meta.url), { type: 'module' }", mainJs);
        Assert.Contains("import.meta.resolve('./_framework/dotnet.js')", mainJs);

        // The runtime takes this worker for its host only when the mark is set before dotnet.js is imported.
        var sidecarIdx = workerJs.IndexOf("dotnetSidecar", StringComparison.Ordinal);
        var importIdx = workerJs.IndexOf("await import(dotnetUrl)", StringComparison.Ordinal);
        Assert.True(sidecarIdx >= 0 && importIdx > sidecarIdx, "globalThis.dotnetSidecar must be set before importing dotnet.js in a Dedicated Worker.");
        Assert.Contains("DangerousAllowBlockingWait", workerJs);
        Assert.Contains("pthreadPoolInitialSize", workerJs);
        Assert.Contains("pthreadPoolUnusedSize: 1,", workerJs);
        Assert.InRange(workerJs.IndexOf("holdThreadStarts(runtime.Module.PThread);", StringComparison.Ordinal),
            workerJs.IndexOf(".create();", StringComparison.Ordinal), workerJs.IndexOf("getAssemblyExports(", StringComparison.Ordinal));
        Assert.Contains("WorkerGlobalScope", workerJs);
        Assert.DoesNotContain("document.", workerJs);
        Assert.DoesNotContain("window.", workerJs);

        await AssertJsModuleSyntaxAsync("main-single.mjs", Publish.GenerateWebMainJs());
        await AssertJsModuleSyntaxAsync("main-threads.mjs", mainJs);
        await AssertJsModuleSyntaxAsync("worker.mjs", workerJs);
        foreach (var script in new[] { Publish.GenerateWebMainJs(), workerJs })
            Assert.Contains("WebBoot.BootAsync(new URL('./', import.meta.url).href);", script);
    }

    [Theory]
    [InlineData("icicle.scene:missing999", "names a missing file")]
    [InlineData("icicle.scene:sc00000001#part", "names an Asset its file does not make")]
    public async Task PublishRollsBackPartialOutputOnBrokenAssetRefAndRejectsInvalidTargets(string reference, string why)
    {
        var projDir = CreateMinimalCSharpProject("broken-proj");
        await File.WriteAllTextAsync(
            Path.Combine(projDir, "assets", "scenes", "main.scene"),
            $"""
            id = "sc00000001"
            format = "icicle.scene@1"
            [[entities]]
            id = "e1"
            [entities."game.Ref"]
            part = "{reference}"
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
        Assert.Contains($"\"{reference}\"", err.Message);
        Assert.Contains(why, err.Message);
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
    public async Task ABuildThatIsInterruptedEndsWithAllThatItStarted()
    {
        if (OperatingSystem.IsWindows())
            return;
        var beat = Path.Combine(_tempRoot, "beat");
        using var stop = new CancellationTokenSource();
        var build = Publish.DefaultProcessRunner("sh", ["-c", "for i in $(seq 300); do echo >> beat; sleep 0.02; done & wait"], _tempRoot, stop.Token);
        while (!File.Exists(beat))
            await Task.Delay(10);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);

        var written = new FileInfo(beat).Length;
        await Task.Delay(300);
        Assert.Equal(written, new FileInfo(beat).Length);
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

    private static void TurnOn(string project, string plugin) =>
        File.AppendAllText(Path.Combine(project, "project.icicle"), $"\n[plugins.\"{plugin}\"]\n");

    private string CreateMinimalCSharpProject(string folderName)
    {
        var root = TestProject.WriteWithIds(Path.Combine(_tempRoot, folderName), "assets", "src");
        Directory.CreateDirectory(Path.Combine(root, "assets", "textures"));
        File.WriteAllBytes(
            Path.Combine(root, "assets", "textures", "dot.png"),
            PngCodec.Encode(new RgbaImage(2, 2, new byte[16])));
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
