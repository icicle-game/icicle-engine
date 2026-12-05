using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.Mcp;

namespace Icicle.Cli.Tests;

public sealed class BoundarySecurityTests : IDisposable
{
    private readonly string _tempRoot;

    public BoundarySecurityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-cli-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private string CreateMinimalProject(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "assets", "scenes"));
        File.WriteAllText(Path.Combine(root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:gm00000001"
            startScene = "icicle.scene:sc00000001"
            assets = "assets"
            code = "src"
            """);
        File.WriteAllText(Path.Combine(root, "src", "Game.cs"), """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sec");
            }
            """);
        File.WriteAllText(Path.Combine(root, "src", "Game.cs.uid"), "id = \"gm00000001\"\n");
        File.WriteAllText(Path.Combine(root, "assets", "scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            """);
        return root;
    }

    private static ProtocolClient MakeEchoClient(Func<string, JsonNode?> respond, List<string> seenMethods) =>
        new((raw, _) =>
        {
            var req = JsonNode.Parse(raw)!.AsObject();
            var id = req["id"]!.DeepClone();
            var method = req["method"]!.GetValue<string>();
            seenMethods.Add(method);
            var res = respond(method);
            return Task.FromResult<string?>(JsonUtil.ToCompactJson(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = res,
            }));
        });

    private static async Task<JsonObject> CallToolAsync(McpServer server, string tool, JsonObject args)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = args,
            },
        };
        var raw = await server.HandleMessageAsync(JsonUtil.ToCompactJson(req));
        return JsonNode.Parse(raw!)!["result"]!.AsObject();
    }

    private static JsonObject ErrorJsonOf(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    [Fact]
    public async Task McpReadOnlyFailsClosedWhenMethodEffectIsUndeclaredOrDiscoverMissing()
    {
        var seen = new List<string>();
        var client = MakeEchoClient(method => method switch
        {
            "rpc.discover" => new JsonObject
            {
                ["methods"] = new JsonArray(
                    (JsonNode?)new JsonObject { ["name"] = "demo.read", ["x-icicle-effect"] = "read" },
                    (JsonNode?)new JsonObject { ["name"] = "demo.no_effect" },
                    (JsonNode?)new JsonObject { ["name"] = "demo.bad_effect", ["x-icicle-effect"] = "unknown" }),
            },
            _ => new JsonObject { ["ok"] = true },
        }, seen);

        var server = new McpServer(client, new McpServerOptions { ReadOnly = true });

        // rpc.discover and declared read methods still succeed.
        Assert.Null((await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "rpc.discover" }))["isError"]);
        Assert.Null((await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = "demo.read" }))["isError"]);

        // Unknown, missing-effect, and unrecognized-effect methods must fail closed without reaching backend.
        foreach (var method in new[] { "demo.undeclared", "demo.no_effect", "demo.bad_effect" })
        {
            var res = await CallToolAsync(server, "icicle_call", new JsonObject { ["method"] = method });
            Assert.True(res["isError"]!.GetValue<bool>());
            Assert.Equal(IcicleErrorCodes.Forbidden, ErrorJsonOf(res)["kind"]!.GetValue<string>());
            Assert.DoesNotContain(method, seen);
        }

        // Null/malformed discover document must also fail closed.
        var nullSeen = new List<string>();
        var nullServer = new McpServer(
            MakeEchoClient(_ => null, nullSeen),
            new McpServerOptions { ReadOnly = true });
        var blocked = await CallToolAsync(nullServer, "icicle_call", new JsonObject { ["method"] = "app.info" });
        Assert.True(blocked["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.Forbidden, ErrorJsonOf(blocked)["kind"]!.GetValue<string>());
        Assert.DoesNotContain("app.info", nullSeen);
    }

    [Fact]
    public async Task McpRunRejectsTraversalAbsoluteAndSymlinkScriptAndScenePaths()
    {
        var proj = CreateMinimalProject("mcp-run-proj");
        var outsideDir = Path.Combine(_tempRoot, "mcp-outside");
        Directory.CreateDirectory(outsideDir);
        var outsideScript = Path.Combine(outsideDir, "outside.run");
        var outsideScene = Path.Combine(outsideDir, "outside.scene");
        await File.WriteAllTextAsync(outsideScript, "format = \"icicle.run@1\"\nsteps = []\n");
        await File.WriteAllTextAsync(outsideScene, "format = \"icicle.scene@1\"\nentities = []\n");

        var linkScript = Path.Combine(proj, "escape.run");
        var hasLink = false;
        try { File.CreateSymbolicLink(linkScript, outsideScript); hasLink = true; }
        catch { /* Skip symlink assertion on restricted filesystems. */ }

        var server = new McpServer(
            MakeEchoClient(_ => new JsonObject(), []),
            new McpServerOptions
            {
                Project = proj,
                Root = proj,
                App = new McpAppInputs { GamePlugin = new PluginDefinition("game.sec") },
            });

        foreach (var badScript in new[] { "../mcp-outside/outside.run", outsideScript })
        {
            var res = await CallToolAsync(server, "icicle_run", new JsonObject { ["script"] = badScript });
            Assert.True(res["isError"]!.GetValue<bool>());
            Assert.Equal(IcicleErrorCodes.InvalidInput, ErrorJsonOf(res)["kind"]!.GetValue<string>());
        }

        if (hasLink)
        {
            var res = await CallToolAsync(server, "icicle_run", new JsonObject { ["script"] = "escape.run" });
            Assert.True(res["isError"]!.GetValue<bool>());
            Assert.Equal(IcicleErrorCodes.InvalidInput, ErrorJsonOf(res)["kind"]!.GetValue<string>());
        }

        var badScene = await CallToolAsync(server, "icicle_run", new JsonObject
        {
            ["script"] = new JsonObject { ["format"] = "icicle.run@1", ["steps"] = new JsonArray() },
            ["scene"] = "../mcp-outside/outside.scene",
        });
        Assert.True(badScene["isError"]!.GetValue<bool>());
        Assert.Equal(IcicleErrorCodes.InvalidInput, ErrorJsonOf(badScene)["kind"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("$1")]
    [InlineData("$$")]
    [InlineData("$&")]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a?x=1")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("bad id")]
    public void McpAppEndpointUrlRejectsInvalidAppIds(string badAppId)
    {
        Assert.ThrowsAny<Exception>(() =>
            McpServer.AppEndpointUrl("http://127.0.0.1:15710/__icicle/rpc/main", badAppId));
        Assert.ThrowsAny<Exception>(() =>
            McpServer.AppEndpointUrl("auto", badAppId));
    }

    [Theory]
    [InlineData("$(whoami)")]
    [InlineData("a;b")]
    [InlineData("-leading")]
    [InlineData(".hidden")]
    [InlineData("a..b")]
    [InlineData("bad name")]
    [InlineData("a:b")]
    public async Task PublishRejectsUnsafeBundleNamesAndOverlongNames(string badName)
    {
        var proj = CreateMinimalProject($"badname-{Guid.NewGuid():N}");
        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-bad"),
            Name = badName,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("dotnet publish must not be invoked"),
        }));

        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-bad"),
            Name = new string('a', 65),
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("dotnet publish must not be invoked"),
        }));
    }

    [Fact]
    public async Task PublishEscapesMsBuildMetacharactersAndXmlInCsprojAndPropertyArgs()
    {
        var desk = Publish.GenerateDesktopCsproj(
            "App$(Evil);@i%9&<x>",
            "/repo/$(Root);%1",
            "/proj/$(Dir)/src",
            ["/proj/$(Dir)/src/Sub@1/Code$(X);%2.cs"]);
        var web = Publish.GenerateWebCsproj(
            "App$(Evil);@i%9&<x>",
            "/repo/$(Root);%1",
            "/proj/$(Dir)/src",
            ["/proj/$(Dir)/src/Sub@1/Code$(X);%2.cs"]);

        foreach (var xml in new[] { desk, web })
        {
            Assert.DoesNotContain("$(", xml, StringComparison.Ordinal);
            Assert.Contains("<AssemblyName>App%24%28Evil%29%3B%40i%259&amp;&lt;x&gt;</AssemblyName>", xml, StringComparison.Ordinal);
            Assert.Contains("Link=\"game/Sub%401/Code%24%28X%29%3B%252.cs\"", xml, StringComparison.Ordinal);
            Assert.Contains("/repo/%24%28Root%29%3B%251", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("&amp%3B", xml, StringComparison.Ordinal);
        }

        // -p:ArtifactsPath= escapes MSBuild metacharacters in project directory path.
        var proj = CreateMinimalProject("proj$1;x%2");
        IReadOnlyList<string>? capturedArgs = null;
        await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Web,
            OutDir = Path.Combine(_tempRoot, "out-esc"),
            Name = "esc-demo",
            Profile = PublishProfile.Fast,
            RunProcess = async (_, args, _, ct) =>
            {
                capturedArgs = args;
                var pubWww = Path.Combine(args[args.ToList().IndexOf("-o") + 1], "wwwroot", "_framework");
                Directory.CreateDirectory(pubWww);
                await File.WriteAllTextAsync(Path.Combine(pubWww, "dotnet.js"), "export const dotnet = {};", ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        var artifactsArg = Assert.Single(capturedArgs!, a => a.StartsWith("-p:ArtifactsPath=", StringComparison.Ordinal));
        Assert.DoesNotContain("$", artifactsArg, StringComparison.Ordinal);
        Assert.DoesNotContain(";", artifactsArg, StringComparison.Ordinal);
        Assert.Contains("proj%241%3Bx%252", artifactsArg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishRejectsTraversalRidPreservesExistingDirAndSkipsSymlinksOnNoBake()
    {
        var proj = CreateMinimalProject("pub-sym-proj");
        var victim = Path.Combine(_tempRoot, "rid-victim");
        Directory.CreateDirectory(victim);
        var victimFile = Path.Combine(victim, "keep.txt");
        await File.WriteAllTextAsync(victimFile, "stay");

        var outRoot = Path.Combine(_tempRoot, "rid-out", "sub");
        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Desktop,
            OutDir = outRoot,
            Name = "demo",
            RuntimeIdentifier = "../../../rid-victim",
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("dotnet publish must not be invoked"),
        }));
        Assert.True(File.Exists(victimFile));

        // Web --no-bake failure must not delete a pre-existing outputDir.
        var existingWebOut = Path.Combine(_tempRoot, "existing-web");
        var existingBundle = Path.Combine(existingWebOut, "demo-web");
        Directory.CreateDirectory(existingBundle);
        var keepWeb = Path.Combine(existingBundle, "keep.txt");
        await File.WriteAllTextAsync(keepWeb, "stay");
        await Assert.ThrowsAsync<IcicleError>(() => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Web,
            OutDir = existingWebOut,
            Name = "demo",
            Bake = false,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("dotnet publish must not be invoked"),
        }));
        Assert.True(File.Exists(keepWeb));

        // Desktop --no-bake skips symlink files and symlink directories.
        var outsideDir = Path.Combine(_tempRoot, "pub-outside");
        Directory.CreateDirectory(outsideDir);
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "SECRET");
        var hasLinks = false;
        try
        {
            File.CreateSymbolicLink(Path.Combine(proj, "assets", "leak.txt"), outsideFile);
            Directory.CreateSymbolicLink(Path.Combine(proj, "assets", "leak-dir"), outsideDir);
            hasLinks = true;
        }
        catch { /* Skip on restricted filesystems. */ }

        if (!hasLinks) return;

        var fakeNativeDir = Path.Combine(_tempRoot, "fake-native-sec");
        Directory.CreateDirectory(fakeNativeDir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            await File.WriteAllBytesAsync(Path.Combine(fakeNativeDir, Publish.SharedLibFileName(lib)), [1, 2, 3, 4]);

        var deskRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = proj,
            Target = PublishTarget.Desktop,
            OutDir = Path.Combine(_tempRoot, "out-nobake-sym"),
            Name = "sym-demo",
            Bake = false,
            NativeBuildDir = fakeNativeDir,
            RunProcess = async (_, args, _, ct) =>
            {
                var pubOut = args[args.ToList().IndexOf("-o") + 1];
                Directory.CreateDirectory(pubOut);
                var exe = OperatingSystem.IsWindows() ? "sym-demo.exe" : "sym-demo";
                await File.WriteAllBytesAsync(Path.Combine(pubOut, exe), [0x7f, 0x45, 0x4c, 0x46], ct);
                return new PublishProcessResult(0, "ok", string.Empty);
            },
        });

        Assert.False(File.Exists(Path.Combine(deskRes.OutputDir, "assets", "leak.txt")));
        Assert.False(Directory.Exists(Path.Combine(deskRes.OutputDir, "assets", "leak-dir")));
    }

    [Fact]
    public void PublishEscapesUnicodeLineSeparatorsInGeneratedProgramsAndChecksWorkerDotnetOrigin()
    {
        var deskProg = Publish.GenerateDesktopProgram("global::G.CreatePlugin()", "A\u2028B\u2029C\u0085D");
        var webProg = Publish.GenerateWebProgram("global::G.CreatePlugin()", "assets\u2028", "src\u2029", "assets/s\u0085.scene");

        foreach (var src in new[] { deskProg, webProg })
        {
            Assert.DoesNotContain("\u2028", src, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2029", src, StringComparison.Ordinal);
            Assert.DoesNotContain("\u0085", src, StringComparison.Ordinal);
            Assert.Contains("\\u2028", src, StringComparison.Ordinal);
            Assert.Contains("\\u2029", src, StringComparison.Ordinal);
            Assert.Contains("\\u0085", src, StringComparison.Ordinal);
        }

        var workerJs = Publish.GenerateWebWorkerJs();
        var originIdx = workerJs.IndexOf("self.location.origin", StringComparison.Ordinal);
        var urlIdx = workerJs.IndexOf("new URL(", StringComparison.Ordinal);
        var importIdx = workerJs.IndexOf("await import(dotnetUrl)", StringComparison.Ordinal);
        Assert.True(originIdx >= 0 && urlIdx >= 0 && originIdx < importIdx);
    }

    [Fact]
    public async Task PreviewServerRejectsNonLocalHostOnLoopbackBlocksDotfilesAndSetsSecurityHeaders()
    {
        var webDir = Path.Combine(_tempRoot, "preview-sec");
        Directory.CreateDirectory(Path.Combine(webDir, ".git"));
        Directory.CreateDirectory(Path.Combine(webDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(webDir, "index.html"), "<h1>ok</h1>");
        await File.WriteAllTextAsync(Path.Combine(webDir, ".env"), "SECRET=1");
        await File.WriteAllTextAsync(Path.Combine(webDir, ".git", "config"), "[core]");
        await File.WriteAllTextAsync(Path.Combine(webDir, "sub", ".hidden"), "nope");

        await using var server = await PreviewServer.StartAsync(new PreviewServerOptions(webDir, "127.0.0.1", 0));

        var okResp = await SendRawGetAsync("127.0.0.1", server.Port, "/", $"127.0.0.1:{server.Port}");
        Assert.StartsWith("HTTP/1.1 200", okResp, StringComparison.Ordinal);
        Assert.Contains("X-Content-Type-Options: nosniff", okResp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Referrer-Policy: no-referrer", okResp, StringComparison.OrdinalIgnoreCase);

        Assert.False(PreviewServer.IsHostAllowed("127.0.0.1", $"evil.example:{server.Port}"));
        Assert.False(PreviewServer.IsHostAllowed("localhost", "evil.example:4173"));
        Assert.False(PreviewServer.IsHostAllowed("[::1]", "evil.example:4173"));
        Assert.False(PreviewServer.IsHostAllowed("::1", null));
        Assert.True(PreviewServer.IsHostAllowed("127.0.0.1", $"127.0.0.1:{server.Port}"));
        Assert.True(PreviewServer.IsHostAllowed("127.0.0.1", "localhost:4173"));
        Assert.True(PreviewServer.IsHostAllowed("0.0.0.0", "192.168.1.10:4173"));

        var evilHost = await SendRawGetAsync("127.0.0.1", server.Port, "/", $"evil.example:{server.Port}");
        Assert.True(
            evilHost.StartsWith("HTTP/1.1 403", StringComparison.Ordinal) ||
            evilHost.StartsWith("HTTP/1.1 404", StringComparison.Ordinal) ||
            evilHost.StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
            $"Unexpected response for non-local Host header: {evilHost}");
        Assert.DoesNotContain("<h1>ok</h1>", evilHost, StringComparison.Ordinal);

        foreach (var dotPath in new[] { "/.env", "/.git/config", "/sub/.hidden", "/%2eenv", "/%2egit/config" })
        {
            var resp = await SendRawGetAsync("127.0.0.1", server.Port, dotPath, $"127.0.0.1:{server.Port}");
            Assert.StartsWith("HTTP/1.1 403", resp, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET=1", resp, StringComparison.Ordinal);
            Assert.DoesNotContain("[core]", resp, StringComparison.Ordinal);
            Assert.DoesNotContain("nope", resp, StringComparison.Ordinal);
        }
    }

    private static async Task<string> SendRawGetAsync(string connectHost, int port, string rawPath, string hostHeader)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(connectHost, port);
        await using var stream = tcp.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: {hostHeader}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
