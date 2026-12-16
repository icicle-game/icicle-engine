using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Hosts.Tests;

public sealed class DesktopAndTransportTests : IDisposable
{
    private readonly string _tempRoot;

    public DesktopAndTransportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-transport-test-{Guid.NewGuid():N}");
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
            // Ignore temp cleanup races on shutdown.
        }
    }

    private string CreateMinimalProject(string name)
    {
        var dir = Path.Combine(_tempRoot, name);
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

    [Fact]
    public void DesktopNativeAddon_ExportsAll39SymbolsAndRemovesLegacyExports()
    {
        var handle = DesktopNativeBindings.EnsureLoaded();
        Assert.NotEqual(nint.Zero, handle);
        Assert.Equal(39, DesktopNativeBindings.ExportedSymbols.Count);
        Assert.Contains("icicle_desktop_offer_restart", DesktopNativeBindings.ExportedSymbols);

        foreach (var symbol in DesktopNativeBindings.ExportedSymbols)
            Assert.True(NativeLibrary.TryGetExport(handle, symbol, out var addr) && addr != 0, $"Missing export: {symbol}");

        string[] removed =
        [
            "icicle_desktop_get_window_metrics",
            "icicle_desktop_poll_events",
            "icicle_desktop_evaluate_upscaler",
        ];
        foreach (var legacy in removed)
            Assert.False(NativeLibrary.TryGetExport(handle, legacy, out _), $"Legacy export still present: {legacy}");
    }

    [Fact]
    public async Task ADesktopHttpWriteSentMidStepWaitsForTheStepAndRunsOnTheWindowThread()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        var addon = DesktopNativeAddon.Load();
        addon.SetEnv("ICICLE_GLFW_PLATFORM", "null");
        var gate = new StepGate();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = gate.Plugin, GpuAdapter = Icicle.Gpu.GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions { Width = 160, Height = 100, Headless = true },
                WatchCode = false,
            },
            Http = new HttpServeOptions(Port: 0),
            OnListening = u => url.TrySetResult(u),
        }, cts.Token);
        try
        {
            if (await Task.WhenAny(url.Task, run) == run) await run;
            await gate.WriteMidStepAsync(HttpRpcClient.ConnectHttp($"{await url.Task}/main"), cts.Token);
        }
        finally
        {
            await cts.CancelAsync();
            await run;
        }
    }

    [Fact]
    public async Task AnInProcessWriteSentMidStepWaitsForTheStepAndRunsOnTheAppThread()
    {
        var gate = new StepGate();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var served = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = gate.Plugin },
            WatchCode = false,
        }, cts.Token);
        await new ProtocolClient(served.Send).CallAsync("app.resume", new JsonObject(), cts.Token);
        await gate.WriteMidStepAsync(served.Send, cts.Token);
    }

    [Fact]
    public async Task InProcessServing_ConcurrentCloseAsync_ReturnsSameTaskAndCompletesOnce()
    {
        var served = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.close") },
            RequestFrame = _ => { },
            WatchCode = false,
        });

        const int Callers = 8;
        using var gate = new Barrier(Callers);
        var returned = new Task[Callers];
        var runners = Enumerable.Range(0, Callers).Select(i => Task.Run(() =>
        {
            gate.SignalAndWait();
            returned[i] = served.CloseAsync();
        })).ToArray();

        await Task.WhenAll(runners);
        await Task.WhenAll(returned);

        for (var i = 1; i < Callers; i++)
            Assert.Same(returned[0], returned[i]);
        Assert.True(served.Closed.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task HttpServing_ConcurrentCloseAsync_ReturnsSameTaskAndCleansSwitchedEndpoint()
    {
        var projDir = CreateMinimalProject("switch-proj");
        HttpServing? server = null;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            OnAppsChanged = () => server?.AppsChanged(),
        });

        server = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0));
        var endpointPath = Path.Combine(projDir, EndpointFile.EndpointFileName);
        Assert.True(File.Exists(endpointPath));

        // Close the project so AppsChanged() retires oldHandle, then immediately close concurrently.
        await host.CloseProjectAsync();

        const int Callers = 8;
        using var gate = new Barrier(Callers);
        var returned = new Task[Callers];
        var runners = Enumerable.Range(0, Callers).Select(i => Task.Run(() =>
        {
            gate.SignalAndWait();
            returned[i] = server.CloseAsync();
        })).ToArray();

        await Task.WhenAll(runners);
        await Task.WhenAll(returned);

        for (var i = 1; i < Callers; i++)
            Assert.Same(returned[0], returned[i]);
        Assert.False(File.Exists(endpointPath));
    }

    [Fact]
    public async Task HttpRpcClient_PinnedDiscovery_FirstCallerCancelDoesNotAbortSecondCaller()
    {
        var discoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryCanceled = false;
        var discoveryCalls = 0;

        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/__icicle/apps")
            {
                Interlocked.Increment(ref discoveryCalls);
                discoveryEntered.TrySetResult();
                using var reg = ct.Register(() => discoveryCanceled = true);
                await releaseDiscovery.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse("[{\"appId\":\"main\",\"role\":\"game\"}]");
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/__icicle/rpc/main")
            {
                return JsonResponse("[{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"ok\":true}},{\"jsonrpc\":\"2.0\",\"id\":\"icicle.pin\",\"result\":{\"instance\":\"inst-1\"}}]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var send = HttpRpcClient.ConnectHttp(
            "http://127.0.0.1:9/__icicle/rpc",
            new HttpRpcClientOptions(Pin: true, HttpClient: http));

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var call1 = send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", cts1.Token);
        await discoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var call2 = send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}", cts2.Token);

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call1);
        Assert.False(discoveryCanceled);

        releaseDiscovery.SetResult();
        var reply = await call2;
        Assert.NotNull(reply);
        var obj = JsonNode.Parse(reply!)!.AsObject();
        Assert.True(obj["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal(1, Volatile.Read(ref discoveryCalls));
    }

    [Fact]
    public async Task HttpRpcClient_PinnedDiscovery_AllCallersCanceledAbortsInFlightAndRetries()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryCalls = 0;

        using var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/__icicle/apps")
            {
                var attempt = Interlocked.Increment(ref discoveryCalls);
                if (attempt == 1)
                {
                    firstEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        firstCanceled.TrySetResult();
                        // Keep the aborted discovery unwinding while the next caller arrives.
                        await releaseFirst.Task.ConfigureAwait(false);
                        throw;
                    }
                }
                return JsonResponse("[{\"appId\":\"main\",\"role\":\"game\"}]");
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/__icicle/rpc/main")
            {
                return JsonResponse("[{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"retry\":true}},{\"jsonrpc\":\"2.0\",\"id\":\"icicle.pin\",\"result\":{\"instance\":\"inst-2\"}}]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var send = HttpRpcClient.ConnectHttp(
            "http://127.0.0.1:9/__icicle/rpc",
            new HttpRpcClientOptions(Pin: true, HttpClient: http));

        using var cts1 = new CancellationTokenSource();
        var call1 = send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", cts1.Token);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call1);
        await firstCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var reply = await send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(reply);
        Assert.True(JsonNode.Parse(reply!)!["result"]!["retry"]!.GetValue<bool>());
        Assert.Equal(2, Volatile.Read(ref discoveryCalls));
        releaseFirst.SetResult();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
