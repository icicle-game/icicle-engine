using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Desktop;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

[Collection(NativeWindowCollection.Name)]
public sealed partial class DesktopAndTransportTests : IDisposable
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
        return TestProject.Write(Path.Combine(_tempRoot, name),
            """
            using Icicle.Core;
            public sealed class Game : IPlugin
            {
                public string Name => "test.game";
                public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
            }
            """);
    }

    [GeneratedRegex(@"\bICICLE_API [^(]*?\b(icicle_desktop_\w+)\(")]
    private static partial Regex ExportedFunction();

    [Fact]
    public void TheDesktopLibraryExportsTheFunctionsThatTheEngineImportsAndNoOther()
    {
        string[] imported =
        [
            "icicle_desktop_abi_version", // looked up by its name, before any other is called
            .. typeof(DesktopNativeBindings).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(static method => method.Name).Where(static name => name.StartsWith("icicle_desktop_", StringComparison.Ordinal)),
        ];
        var exported = Directory.GetFiles(Path.Combine(TestBytes.FindRepoRoot(), "Native", "Desktop", "Src"), "*.cpp")
            .SelectMany(static file => ExportedFunction().Matches(File.ReadAllText(file)))
            .Select(static match => match.Groups[1].Value);
        Assert.Equal(exported.Order(StringComparer.Ordinal), imported.Order(StringComparer.Ordinal));

        var library = DesktopNativeBindings.EnsureLoaded();
        Assert.All(imported, name => Assert.True(NativeLibrary.TryGetExport(library, name, out _), name));
    }

    /// <summary>Its functions would take the parameters of this engine for something else.</summary>
    [Fact]
    public void ALibraryOfAnotherVersionIsRefused()
    {
        var other = NativeLibrary.GetMainProgramHandle();
        var error = Assert.Throws<InvalidOperationException>(() => { DesktopNativeBindings.RefuseOtherVersion(other); });
        Assert.StartsWith("The native library icicle_desktop has version 0, and this engine needs ", error.Message, StringComparison.Ordinal);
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
        }, cancellationToken: cts.Token);
        await new ProtocolClient(served.Send).CallAsync("app.resume", new JsonObject(), cts.Token);
        await gate.WriteMidStepAsync(served.Send, cts.Token);
    }

    [Fact]
    public async Task AHeadlessAppThreadRunsAnAppThatAsksForEveryFrameOncePerFramePeriod()
    {
        var clock = new ManualClock();
        var thread = new HeadlessAppThread(clock);
        using var ran = new SemaphoreSlim(0);
        var frames = 0;
        var lastNowMs = 0.0;
        // Like the driver of a running Play-mode App, each frame asks for the next one at once.
        void Frame(double nowMs)
        {
            thread.RunFrame(Frame);
            lastNowMs = nowMs;
            Interlocked.Increment(ref frames);
            ran.Release();
        }
        thread.Start();
        thread.RunFrame(Frame);
        try
        {
            for (var i = 1; i <= 3; i++)
            {
                Assert.Equal(0, clock.Advance(TimeSpan.FromMilliseconds(15)));
                Assert.Equal(1, clock.Advance(TimeSpan.FromMilliseconds(1)));
                Assert.True(await ran.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Equal(i, Volatile.Read(ref frames));
                Assert.Equal(16.0 * i, lastNowMs);
            }
        }
        finally
        {
            await thread.StopAsync();
        }
    }

    [Fact]
    public async Task AHeadlessAppThreadRunsAFrameAskedForBeforeItStartedAheadOfAnyRequest()
    {
        // The clock never moves, so only a frame that skips the frame period can run.
        var thread = new HeadlessAppThread(new ManualClock());
        var order = new List<string>();
        thread.RunFrame(_ => order.Add("frame"));
        thread.Start();
        try
        {
            var send = thread.Serve((_, _) =>
            {
                order.Add("request");
                return Task.FromResult<string?>(null);
            });
            await send("{}", default).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(["frame", "request"], order);
        }
        finally
        {
            await thread.StopAsync();
        }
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

        // The host runs no frames, so requests may start on the calling thread.
        server = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0), static send => send);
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

    // A clock that moves only when the test advances it; timers that come due fire inside Advance.
    private sealed class ManualClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate) return _now.Ticks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Moves the clock on by <paramref name="by"/> and returns how many timers fired.</summary>
        public int Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_gate)
            {
                _now += by;
                due = _timers.Where(t => t.Due <= _now).ToArray();
                foreach (var t in due) _timers.Remove(t);
            }
            foreach (var t in due) t.Fire();
            return due.Length;
        }

        // One-shot: the timers Task.Delay creates have no period.
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate)
                {
                    clock._timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock._now + dueTime;
                    clock._timers.Add(this);
                }
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock._gate) clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
