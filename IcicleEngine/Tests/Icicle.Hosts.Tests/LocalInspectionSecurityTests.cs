using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Hosts.Tests;

public sealed class LocalInspectionSecurityTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix = "icicle-sec-")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("text/plain")]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=abc")]
    [InlineData("application/problem+json")]
    [InlineData("application/json, text/plain")]
    public async Task LocalInspectionHttp_RejectsNonJsonContentTypeWith415(string? contentType)
    {
        var handler = new EchoHandler();
        var req = new LocalHttpRequest(
            "POST",
            "/__icicle/rpc",
            "127.0.0.1:15710",
            Origin: null,
            new MemoryStream("{}"u8.ToArray()),
            ContentType: contentType);

        var res = await LocalInspectionHttp.HandleAsync(req, handler);
        Assert.Equal(415, res.StatusCode);
        Assert.Equal(0, handler.RpcCalls);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("Application/JSON")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/json ; charset=UTF-8")]
    public async Task LocalInspectionHttp_AcceptsJsonContentTypeWithParameters(string contentType)
    {
        var handler = new EchoHandler();
        var req = new LocalHttpRequest(
            "POST",
            "/__icicle/rpc",
            "127.0.0.1:15710",
            Origin: null,
            new MemoryStream("{}"u8.ToArray()),
            ContentType: contentType);

        var res = await LocalInspectionHttp.HandleAsync(req, handler);
        Assert.Equal(200, res.StatusCode);
        Assert.Equal(1, handler.RpcCalls);
    }

    [Theory]
    [InlineData("127.0.0.1:15710", null, true)]
    [InlineData("127.0.0.1:15710", "http://127.0.0.1:15710", true)]
    [InlineData("127.0.0.1:15710", "https://127.0.0.1:15710", true)]
    [InlineData("localhost:15710", "http://LOCALHOST:15710", true)]
    [InlineData("[::1]:15710", "http://[::1]:15710", true)]
    [InlineData("app.localhost:15710", "http://app.localhost:15710", true)]
    [InlineData("127.0.0.1", "http://127.0.0.1", true)]
    [InlineData("127.0.0.1:80", "http://127.0.0.1", true)]
    [InlineData("127.0.0.1:15710", "http://127.0.0.1:5173", false)]
    [InlineData("127.0.0.1:15710", "http://127.0.0.1", false)]
    [InlineData("127.0.0.1", "https://127.0.0.1", false)]
    [InlineData("127.0.0.1:15710", "http://localhost:15710", false)]
    [InlineData("127.0.0.1:15710", "http://[::1]:15710", false)]
    [InlineData("127.0.0.1:15710", "http://app.localhost:15710", false)]
    [InlineData("127.0.0.1:15710", "ws://127.0.0.1:15710", false)]
    [InlineData("127.0.0.1:15710", "file://localhost/etc/passwd", false)]
    [InlineData("127.0.0.1:15710", "ftp://127.0.0.1:15710", false)]
    [InlineData("127.0.0.1:15710", "http://user@127.0.0.1:15710", false)]
    [InlineData("127.0.0.1:15710", "http://127.0.0.1:15710/path", false)]
    [InlineData("127.0.0.1:15710", "null", false)]
    [InlineData("127.0.0.1:15710", "", false)]
    public void LocalInspectionHttp_IsLocalRequestRequiresExactSameHostAndPort(
        string host,
        string? origin,
        bool expected)
    {
        Assert.Equal(expected, LocalInspectionHttp.IsLocalRequest(host, origin));
    }

    [Fact]
    public async Task LocalInspectionHttp_EnforcesBearerTokenOnAppsAndRpc()
    {
        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var handler = new EchoHandler();

        foreach (var badAuth in new string?[]
        {
            null,
            "",
            "Bearer",
            "Bearer ",
            $"Basic {token}",
            "Bearer wrong-token",
            $"Bearer 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdee",
            $"Bearer {token} ",
        })
        {
            var appsRes = await LocalInspectionHttp.HandleAsync(
                new LocalHttpRequest("GET", "/__icicle/apps", "127.0.0.1:15710", null, Stream.Null, Authorization: badAuth),
                handler,
                authToken: token);
            Assert.Equal(401, appsRes.StatusCode);

            var rpcRes = await LocalInspectionHttp.HandleAsync(
                new LocalHttpRequest("POST", "/__icicle/rpc/main", "127.0.0.1:15710", null, new MemoryStream("{}"u8.ToArray()), ContentType: "application/json", Authorization: badAuth),
                handler,
                authToken: token);
            Assert.Equal(401, rpcRes.StatusCode);
        }

        Assert.Equal(0, handler.RpcCalls);

        var okApps = await LocalInspectionHttp.HandleAsync(
            new LocalHttpRequest("GET", "/__icicle/apps", "127.0.0.1:15710", null, Stream.Null, Authorization: $"Bearer {token}"),
            handler,
            authToken: token);
        Assert.Equal(200, okApps.StatusCode);

        var okRpc = await LocalInspectionHttp.HandleAsync(
            new LocalHttpRequest("POST", "/__icicle/rpc", "127.0.0.1:15710", null, new MemoryStream("{}"u8.ToArray()), ContentType: "application/json", Authorization: $"bearer {token}"),
            handler,
            authToken: token);
        Assert.Equal(200, okRpc.StatusCode);
        Assert.Equal(1, handler.RpcCalls);
    }

    [Fact]
    public async Task LocalInspectionHttp_HttpListenerExtractsAuthAndContentTypeHeaders()
    {
        const string token = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        var prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var handler = new EchoHandler();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 5; i++)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(cts.Token);
                await LocalInspectionHttp.HandleAsync(ctx, handler, maxBodyBytes: 32, authToken: token, cancellationToken: cts.Token);
            }
        }, cts.Token);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(prefix) };

        // 1. Missing token -> 401 on GET /__icicle/apps.
        using (var r = await client.GetAsync("/__icicle/apps", cts.Token))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        // 2. Oversized POST without token -> 401 (auth checked before 413).
        using (var r = await client.PostAsync("/__icicle/rpc", new StringContent(new string('x', 64), Encoding.UTF8, "application/json"), cts.Token))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        // 3. Valid token + text/plain -> 415.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/__icicle/rpc")
        {
            Content = new StringContent("{}", Encoding.UTF8, "text/plain"),
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var r = await client.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, r.StatusCode);
        }

        // 4. Valid token + cross-port localhost Origin -> 403.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/__icicle/rpc")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("Origin", $"http://127.0.0.1:{(port == 65535 ? 65534 : port + 1)}");
            using var r = await client.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 5. Valid token + application/json + exact same Origin -> 200.
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/__icicle/rpc")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("Origin", $"http://127.0.0.1:{port}");
            using var r = await client.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        await serverTask;
        Assert.Equal(1, handler.RpcCalls);
    }

    [Theory]
    [InlineData("main", true)]
    [InlineData("editor", true)]
    [InlineData("game.1_dev-2", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("../admin", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a?x=1", false)]
    [InlineData("a#frag", false)]
    [InlineData("bad id", false)]
    [InlineData("a%2fb", false)]
    public void LocalInspectionHttp_ValidatesAppId(string? appId, bool expected)
    {
        Assert.Equal(expected, LocalInspectionHttp.IsValidAppId(appId));
    }

    [Fact]
    public async Task AtomicFile_WriteWholeAsync_AppliesUnixCreateMode0600()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var root = CreateTempDir("icicle-mode-");
        var file = Path.Combine(root, "secret.json");
        await File.WriteAllTextAsync(file, "old");
        File.SetUnixFileMode(
            file,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await AtomicFile.WriteWholeAsync(file, "new"u8.ToArray(), unixCreateMode: mode);

        Assert.Equal("new", await File.ReadAllTextAsync(file));
        Assert.Equal(mode, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task EndpointFileHandle_Writes0600AndToken_AndResolvesSafely()
    {
        var token1 = EndpointFileHandle.GenerateAuthToken();
        var token2 = EndpointFileHandle.GenerateAuthToken();
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), token1);
        Assert.NotEqual(token1, token2);

        var root = CreateTempDir("icicle-ep-sec-");
        var file = Path.Combine(root, EndpointFile.EndpointFileName);
        await using var handle = EndpointFileHandle.Create(root);
        await handle.WriteAsync("http://127.0.0.1:4107/__icicle/rpc", ["main", "editor"], token: token1);

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        var rawText = await File.ReadAllTextAsync(file);
        Assert.Equal(token1, JsonNode.Parse(rawText)!["token"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:4107/__icicle/rpc", EndpointFile.Parse(rawText).Url);

        var autoResolved = await EndpointFileHandle.ResolveEndpointAsync("auto", root);
        Assert.Equal("http://127.0.0.1:4107/__icicle/rpc", autoResolved.Url);
        Assert.Equal(token1, autoResolved.Token);

        var autoApp = await EndpointFileHandle.ResolveEndpointAsync("auto/editor", root);
        Assert.Equal("http://127.0.0.1:4107/__icicle/rpc/editor", autoApp.Url);
        Assert.Equal(token1, autoApp.Token);

        // Explicit URL on exact same http host, port, and RPC path gets the token.
        var explicitMatch = await EndpointFileHandle.ResolveEndpointAsync("http://127.0.0.1:4107/__icicle/rpc/editor", root);
        Assert.Equal(token1, explicitMatch.Token);

        // Different port, host, scheme, or path MUST NOT receive the token.
        foreach (var otherUrl in new[]
        {
            "http://127.0.0.1:4108/__icicle/rpc",
            "http://localhost:4107/__icicle/rpc",
            "http://evil.example:4107/__icicle/rpc",
            "https://127.0.0.1:4107/__icicle/rpc",
            "http://127.0.0.1:4107/other",
        })
        {
            var r = await EndpointFileHandle.ResolveEndpointAsync(otherUrl, root);
            Assert.Equal(otherUrl, r.Url);
            Assert.Null(r.Token);
        }
    }

    [Theory]
    [InlineData("https://127.0.0.1:4107/__icicle/rpc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://127.0.0.1:4107/__icicle/rpc")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://evil.example:4107/__icicle/rpc")]
    [InlineData("http://10.0.0.1:4107/__icicle/rpc")]
    [InlineData("http://127.0.0.2:4107/__icicle/rpc")]
    [InlineData("http://user:pass@127.0.0.1:4107/__icicle/rpc")]
    [InlineData("http://127.0.0.1:4107/__icicle/rpc?q=1")]
    [InlineData("http://127.0.0.1:4107/__icicle/rpc#frag")]
    public async Task EndpointFileHandle_RejectsSsrfAndNonHttpEndpointUrls(string badUrl)
    {
        var root = CreateTempDir("icicle-ep-ssrf-");
        var file = Path.Combine(root, EndpointFile.EndpointFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, $"{{\"format\":\"icicle.endpoint@1\",\"url\":\"{badUrl}\",\"apps\":[\"main\"],\"token\":\"abc\"}}");

        var err = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.EndpointUrlAsync("auto", root));
        Assert.Equal(IcicleErrorCodes.Disconnected, err.Code);
    }

    [Theory]
    [InlineData("auto/")]
    [InlineData("auto/.")]
    [InlineData("auto/..")]
    [InlineData("auto/../admin")]
    [InlineData("auto/a/b")]
    [InlineData("auto/main?x=1")]
    [InlineData("auto/bad id")]
    public async Task EndpointFileHandle_RejectsInvalidAutoAppId(string badAutoUrl)
    {
        var root = CreateTempDir("icicle-ep-appid-");
        await using var handle = EndpointFileHandle.Create(root);
        await handle.WriteAsync("http://127.0.0.1:4107/__icicle/rpc", ["main"], token: "t1");

        var err = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.ResolveEndpointAsync(badAutoUrl, root));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
    }

    [Fact]
    public async Task EndpointFileHandle_RejectsSymlinkEscapingProjectRoot()
    {
        var outside = CreateTempDir("icicle-ep-out-");
        var externalFile = Path.Combine(outside, "endpoint.json");
        await File.WriteAllTextAsync(externalFile, "{\"format\":\"icicle.endpoint@1\",\"url\":\"http://127.0.0.1:4107/__icicle/rpc\",\"apps\":[\"main\"],\"token\":\"stolen\"}");

        // 1. Symlink file escaping project root.
        var root1 = CreateTempDir("icicle-ep-sym1-");
        Directory.CreateDirectory(Path.Combine(root1, ".icicle"));
        File.CreateSymbolicLink(Path.Combine(root1, EndpointFile.EndpointFileName), externalFile);
        var err1 = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.EndpointUrlAsync("auto", root1));
        Assert.Equal(IcicleErrorCodes.Disconnected, err1.Code);
        var explicit1 = await EndpointFileHandle.ResolveEndpointAsync("http://127.0.0.1:4107/__icicle/rpc", root1);
        Assert.Null(explicit1.Token);

        // 2. Symlink .icicle directory escaping project root.
        var root2 = CreateTempDir("icicle-ep-sym2-");
        Directory.CreateSymbolicLink(Path.Combine(root2, ".icicle"), outside);
        var err2 = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.ResolveEndpointAsync("auto", root2));
        Assert.Equal(IcicleErrorCodes.Disconnected, err2.Code);
    }

    [Fact]
    public async Task ServeHttpAsync_RequiresGeneratedBearerToken_AndPreservesTokenAcrossAppsChanged()
    {
        var projDir = CreateMinimalProject();
        HttpServing? server = null;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            OnAppsChanged = () => server?.AppsChanged(),
        });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0, AuthToken: "   ")));

        server = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0));
        await using var _ = server;

        Assert.Matches(new Regex("^[0-9a-f]{64}$"), server.AuthToken);
        var endpointPath = Path.Combine(projDir, EndpointFile.EndpointFileName);
        Assert.Equal(server.AuthToken, JsonNode.Parse(await File.ReadAllTextAsync(endpointPath))!["token"]!.GetValue<string>());
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(endpointPath));

        using var rawHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var appsUrl = server.Url.Replace("/__icicle/rpc", "/__icicle/apps", StringComparison.Ordinal);

        using (var r = await rawHttp.GetAsync(appsUrl))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        using (var r = await rawHttp.PostAsync(server.Url, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        // auto, explicit URL + Project, and explicit URL + AuthToken all succeed.
        var autoClient = new ProtocolClient(HttpRpcClient.ConnectHttp("auto", new HttpRpcClientOptions(Project: projDir)));
        Assert.NotNull(await autoClient.AppInfoAsync());

        var projectUrlClient = new ProtocolClient(HttpRpcClient.ConnectHttp(server.Url, new HttpRpcClientOptions(Project: projDir)));
        Assert.NotNull(await projectUrlClient.AppInfoAsync());

        var tokenClient = new ProtocolClient(HttpRpcClient.ConnectHttp(server.Url, new HttpRpcClientOptions(AuthToken: server.AuthToken)));
        Assert.NotNull(await tokenClient.AppInfoAsync());

        // AppsChanged must retain the token in endpoint.json.
        await host.RebuildAsync("main");
        Assert.Equal(server.AuthToken, JsonNode.Parse(await File.ReadAllTextAsync(endpointPath))!["token"]!.GetValue<string>());
        Assert.NotNull(await autoClient.AppInfoAsync());

        // Custom explicit token is honored.
        await using var customServer = await InspectionTransport.ServeHttpAsync(
            host,
            new HttpServeOptions(Port: 0, AuthToken: "custom-secret-token"));
        Assert.Equal("custom-secret-token", customServer.AuthToken);
        var customClient = new ProtocolClient(HttpRpcClient.ConnectHttp(customServer.Url, new HttpRpcClientOptions(AuthToken: "custom-secret-token")));
        Assert.NotNull(await customClient.AppInfoAsync());
    }

    [Fact]
    public async Task HttpRpcClient_DoesNotFollowRedirects()
    {
        var portA = PickFreePort();
        var portB = PickFreePort();
        using var listenerA = new HttpListener();
        using var listenerB = new HttpListener();
        listenerA.Prefixes.Add($"http://127.0.0.1:{portA}/");
        listenerB.Prefixes.Add($"http://127.0.0.1:{portB}/");
        listenerA.Start();
        listenerB.Start();

        var bHits = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var taskA = Task.Run(async () =>
        {
            var ctx = await listenerA.GetContextAsync().WaitAsync(cts.Token);
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers["Location"] = $"http://127.0.0.1:{portB}/__icicle/rpc";
            ctx.Response.Close();
        }, cts.Token);
        var taskB = Task.Run(async () =>
        {
            try
            {
                var ctx = await listenerB.GetContextAsync().WaitAsync(cts.Token);
                Interlocked.Increment(ref bHits);
                ctx.Response.StatusCode = 200;
                ctx.Response.Close();
            }
            catch
            {
                // Expected when no redirect is followed.
            }
        }, cts.Token);

        var send = HttpRpcClient.ConnectHttp($"http://127.0.0.1:{portA}/__icicle/rpc");
        var err = await Assert.ThrowsAsync<IcicleError>(() =>
            send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", cts.Token));
        Assert.Equal(IcicleErrorCodes.Disconnected, err.Code);
        await taskA;
        await cts.CancelAsync();
        listenerB.Stop();
        await taskB;
        Assert.Equal(0, Volatile.Read(ref bHits));
    }

    [Fact]
    public async Task HttpRpcClient_RejectsResponsesExceeding16MiB()
    {
        const int limit = LocalInspectionHttp.DefaultMaxRequestBodyBytes;
        var postStream = new RepeatingByteStream(limit + 64 * 1024, (byte)'a');
        using var postHandler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(postStream),
            }));
        using var postHttp = new HttpClient(postHandler);
        var send = HttpRpcClient.ConnectHttp(
            "http://127.0.0.1:9/__icicle/rpc",
            new HttpRpcClientOptions(HttpClient: postHttp));

        var postErr = await Assert.ThrowsAsync<IcicleError>(() =>
            send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", CancellationToken.None));
        Assert.Equal(IcicleErrorCodes.Disconnected, postErr.Code);
        Assert.True(postStream.BytesRead <= limit + 16384, $"Expected bounded read, got {postStream.BytesRead}.");

        var appsStream = new RepeatingByteStream(limit + 64 * 1024, (byte)' ');
        using var appsHandler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(appsStream),
            }));
        using var appsHttp = new HttpClient(appsHandler);
        var pinnedSend = HttpRpcClient.ConnectHttp(
            "http://127.0.0.1:9/__icicle/rpc",
            new HttpRpcClientOptions(Pin: true, HttpClient: appsHttp));

        var appsErr = await Assert.ThrowsAsync<IcicleError>(() =>
            pinnedSend("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", CancellationToken.None));
        Assert.Equal(IcicleErrorCodes.Disconnected, appsErr.Code);
        Assert.True(appsStream.BytesRead <= limit + 16384, $"Expected bounded read, got {appsStream.BytesRead}.");
    }

    [Theory]
    [InlineData("../admin")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("bad?x=1")]
    [InlineData("bad id")]
    public async Task HttpRpcClient_PinnedDiscovery_RejectsInvalidAppId(string badAppId)
    {
        var postCalls = 0;
        using var handler = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/__icicle/apps")
            {
                var json = $"[{{\"appId\":\"{badAppId}\",\"role\":\"game\"}}]";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }
            Interlocked.Increment(ref postCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var http = new HttpClient(handler);
        var send = HttpRpcClient.ConnectHttp(
            "http://127.0.0.1:9/__icicle/rpc",
            new HttpRpcClientOptions(Pin: true, HttpClient: http));

        var err = await Assert.ThrowsAsync<IcicleError>(() =>
            send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", CancellationToken.None));
        Assert.Equal(IcicleErrorCodes.Disconnected, err.Code);
        Assert.Equal(0, Volatile.Read(ref postCalls));
    }

    [Fact]
    public async Task ServeHttpAsync_EnforcesConcurrencyCapAndReadTimeout()
    {
        Assert.Equal(64, new HttpServeOptions().MaxConcurrentRequests);

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.game") },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        await using var server = await InspectionTransport.ServeHttpAsync(
            host,
            new HttpServeOptions(
                Port: 0,
                MaxConcurrentRequests: 2,
                RequestReadTimeout: TimeSpan.FromMilliseconds(600)));

        var uri = new Uri(server.Url);
        var stalledHeader = Encoding.ASCII.GetBytes(
            $"POST /__icicle/rpc HTTP/1.1\r\nHost: 127.0.0.1:{uri.Port}\r\nAuthorization: Bearer {server.AuthToken}\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{{");

        using var slow1 = new TcpClient();
        using var slow2 = new TcpClient();
        await slow1.ConnectAsync(IPAddress.Loopback, uri.Port);
        await slow2.ConnectAsync(IPAddress.Loopback, uri.Port);
        await slow1.GetStream().WriteAsync(stalledHeader);
        await slow2.GetStream().WriteAsync(stalledHeader);
        await slow1.GetStream().FlushAsync();
        await slow2.GetStream().FlushAsync();

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthToken);
        var appsUrl = $"http://127.0.0.1:{uri.Port}/__icicle/apps";

        // Poll briefly until both stalled sockets occupy the 2 worker slots and trigger 503.
        HttpStatusCode? observed = null;
        var capDeadline = DateTime.UtcNow.AddMilliseconds(450);
        while (DateTime.UtcNow < capDeadline)
        {
            using var resp = await http.GetAsync(appsUrl);
            observed = resp.StatusCode;
            if (observed == HttpStatusCode.ServiceUnavailable)
                break;
            await Task.Delay(15);
        }
        Assert.Equal(HttpStatusCode.ServiceUnavailable, observed);

        // Once the 350ms read timeout aborts the stalled requests, slots recover and 200 succeeds.
        HttpStatusCode recovered = HttpStatusCode.ServiceUnavailable;
        var recoverDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < recoverDeadline)
        {
            using var resp = await http.GetAsync(appsUrl);
            recovered = resp.StatusCode;
            if (recovered == HttpStatusCode.OK)
                break;
            await Task.Delay(30);
        }
        Assert.Equal(HttpStatusCode.OK, recovered);
    }

    private string CreateMinimalProject()
    {
        var dir = CreateTempDir("icicle-sec-proj-");
        Directory.CreateDirectory(Path.Combine(dir, "Assets"));
        Directory.CreateDirectory(Path.Combine(dir, "Src"));
        File.WriteAllText(
            Path.Combine(dir, "project.icicle"),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n");
        File.WriteAllText(
            Path.Combine(dir, "Src", "Game.cs"),
            """
            using Icicle.Core;
            public sealed class Game : IPlugin
            {
                public string Name => "test.game";
                public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
            }
            """);
        return dir;
    }

    private static int PickFreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class RepeatingByteStream(int totalBytes, byte value) : Stream
    {
        private int _remaining = totalBytes;
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0) return 0;
            var n = Math.Min(buffer.Length, Math.Min(_remaining, 4096));
            buffer[..n].Fill(value);
            _remaining -= n;
            BytesRead += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class EchoHandler : ILocalInspectionHandler
    {
        public int RpcCalls { get; private set; }
        public IReadOnlyList<ListedApp> GetApps() => [new ListedApp("main", "inst-1", "game")];

        public Task<RpcDispatchResult> DispatchRpcAsync(string? appId, string body, CancellationToken cancellationToken = default)
        {
            RpcCalls++;
            return Task.FromResult(RpcDispatchResult.Ok("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":true}"));
        }
    }
}
