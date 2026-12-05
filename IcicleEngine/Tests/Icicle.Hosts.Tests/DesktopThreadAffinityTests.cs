using System.Collections.Concurrent;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class DesktopThreadAffinityTests
{
    [Fact]
    public async Task DesktopDriver_RunAsync_ExecutesAllNativeAndSurfaceCallsOnSingleWindowThread()
    {
        var addon = new RecordingDesktopAddon();
        RecordingCanvasContext? surface = null;
        var device = new AsyncFlushGpuDevice();
        IPresentationTarget? target = null;
        IHostInput? input = null;

        var plugin = new PluginDefinition(
            "test.affinity",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [
                SystemDefinition.Define("test.affinity.frame", sys =>
                {
                    input!.SetCursor("main", "pointer");
                    input.SetPointerLock("main", true);
                    input.SetImeState("main", new HostImeState((10f, 20f, 4f, 16f)));
                    target!.GetCurrentTexture();
                    target.Present();
                    input.SetPointerLock("main", false);
                    input.SetCursor("main", "default");
                    input.SetImeState("main", null);
                }),
            ]),
            start: async (ctx, _, ct) =>
            {
                var rh = (NativeHost)ctx.Host;
                target = rh.PresentationTargets!["main"];
                input = rh.Input!;
                await Task.Run(() => { }, ct).ConfigureAwait(false);
                target.Configure(device, GpuTextureUsage.RenderAttachment);
            },
            dispose: async (_, _) =>
            {
                await Task.Run(() => { }).ConfigureAwait(false);
                target?.Unconfigure();
            });

        var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions
            {
                Addon = addon,
                App = new AppLaunchInputs { GamePlugin = plugin, GpuAdapter = GpuAdapterPreference.Software },
                Window = new DesktopWindowOptions
                {
                    Title = "Affinity Test",
                    Width = 320,
                    Height = 200,
                    Headless = false,
                    CreateSurface = _ =>
                    {
                        addon.Record("CreateSurface");
                        surface = new RecordingCanvasContext(addon);
                        return surface;
                    },
                },
                FixedDt = 1.0 / 60.0,
                Upscaler = "auto",
                WatchCode = false,
            },
            MaxFrames = 12,
        });

        Assert.True(result.Ok);
        Assert.Equal(12, result.Frames);
        Assert.Equal(12, result.PresentedFrames);
        Assert.NotNull(surface);

        var calls = addon.Calls.ToArray();
        Assert.Contains(calls, c => c.Op == "ProbeVulkan");
        Assert.Contains(calls, c => c.Op == "ProbeUpscalers");
        Assert.Contains(calls, c => c.Op == "CreateWindow");
        Assert.Contains(calls, c => c.Op == "CreateSurface");
        Assert.Contains(calls, c => c.Op == "AudioCreate");
        Assert.Contains(calls, c => c.Op == "Surface.Configure");
        Assert.Contains(calls, c => c.Op == "PollEvents");
        Assert.Contains(calls, c => c.Op == "PollGamepads");
        Assert.Contains(calls, c => c.Op == "SetCursor");
        Assert.Contains(calls, c => c.Op == "SetPointerLock");
        Assert.Contains(calls, c => c.Op == "SetImeState");
        Assert.Contains(calls, c => c.Op == "Surface.GetCurrentTexture");
        Assert.Contains(calls, c => c.Op == "Surface.Present");
        Assert.Contains(calls, c => c.Op == "Surface.Unconfigure");
        Assert.Contains(calls, c => c.Op == "Surface.Dispose");
        Assert.Contains(calls, c => c.Op == "AudioDestroy");
        Assert.Contains(calls, c => c.Op == "DestroyWindow");

        AssertSingleThread(calls);
    }

    [Fact]
    public async Task DesktopAppHost_ConcurrentOffThreadRpcAndClipboard_StayOnSingleWindowThread()
    {
        var addon = new RecordingDesktopAddon();
        var game = new PluginDefinition("test.game");
        var editor = new PluginDefinition("test.editor");

        await using var host = await DesktopAppHost.CreateAsync(new DesktopAppHostOptions
        {
            Addon = addon,
            App = new AppLaunchInputs { GamePlugin = game, GpuAdapter = GpuAdapterPreference.Software },
            Editor = _ => editor,
            Window = new DesktopWindowOptions { Title = "RPC Test", Width = 320, Height = 200, Headless = true },
            Upscaler = "none",
            WatchCode = false,
        });

        // Press a pointer button so start_move / start_resize invoke StartWindowDrag.
        addon.NextPoll = new(
            [new PointerInputEvent("main", PointerPhase.Down, 1, 10, 10, Button: 0, Buttons: 1, InputModifier.None)],
            [],
            [],
            []);
        host.Frame(1.0);

        // Give each App distinct cursor/lock/IME outputs so switching focus calls native setters.
        var mainInput = host.InputRouter.InputFor("main");
        mainInput.SetCursor("main", "crosshair");
        mainInput.SetPointerLock("main", true);
        mainInput.SetImeState("main", new HostImeState((1f, 2f, 3f, 4f)));

        var send = host.AppHost.Connect("editor");
        static void AssertNoRpcError(string? answer)
        {
            Assert.NotNull(answer);
            Assert.DoesNotContain("\"error\"", answer, StringComparison.Ordinal);
        }

        var rpcTasks = new List<Task>
        {
            Task.Run(async () =>
            {
                for (var i = 0; i < 6; i++)
                {
                    AssertNoRpcError(await send($"{{\"jsonrpc\":\"2.0\",\"id\":{100 + i},\"method\":\"host.window\",\"params\":{{\"appId\":\"main\",\"window\":\"main\"}}}}", CancellationToken.None));
                    AssertNoRpcError(await send($"{{\"jsonrpc\":\"2.0\",\"id\":{200 + i},\"method\":\"host.set_input_focus\",\"params\":{{\"appId\":\"main\",\"window\":\"main\"}}}}", CancellationToken.None));
                    AssertNoRpcError(await send($"{{\"jsonrpc\":\"2.0\",\"id\":{300 + i},\"method\":\"host.set_input_focus\",\"params\":{{\"appId\":\"editor\",\"window\":\"main\"}}}}", CancellationToken.None));
                }
            }),
            Task.Run(async () =>
            {
                string[] actions =
                [
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"minimize\"}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"maximize\"}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"fullscreen\"}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"restore\"}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"resize\",\"width\":640,\"height\":480}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"start_move\"}",
                    "{\"appId\":\"main\",\"window\":\"main\",\"action\":\"start_resize\",\"edge\":\"se\"}",
                ];
                for (var i = 0; i < actions.Length; i++)
                {
                    AssertNoRpcError(await send($"{{\"jsonrpc\":\"2.0\",\"id\":{400 + i},\"method\":\"host.window_control\",\"params\":{actions[i]}}}", CancellationToken.None));
                }
            }),
            Task.Run(async () =>
            {
                await host.Window.Input.WriteClipboardAsync("updated");
                var text = await host.Window.Input.ReadClipboardAsync();
                Assert.Equal("updated", text);
            }),
            Task.Run(() =>
            {
                for (var i = 0; i < 6; i++)
                    host.Frame(2.0 + i);
            }),
        };

        await Task.WhenAll(rpcTasks);
        await host.CloseAsync();

        var calls = addon.Calls.ToArray();
        Assert.Contains(calls, c => c.Op == "SetEnv:ICICLE_GLFW_PLATFORM");
        Assert.Contains(calls, c => c.Op == "GetWindowMetrics");
        Assert.Contains(calls, c => c.Op == "GetWindowState");
        Assert.Contains(calls, c => c.Op == "MinimizeWindow");
        Assert.Contains(calls, c => c.Op == "ToggleMaximizeWindow");
        Assert.Contains(calls, c => c.Op == "SetWindowFullscreen");
        Assert.Contains(calls, c => c.Op == "RestoreWindow");
        Assert.Contains(calls, c => c.Op == "SetWindowSize");
        Assert.Contains(calls, c => c.Op == "StartWindowDrag");
        Assert.Contains(calls, c => c.Op == "SetCursor");
        Assert.Contains(calls, c => c.Op == "SetPointerLock");
        Assert.Contains(calls, c => c.Op == "SetImeState");
        Assert.Contains(calls, c => c.Op == "GetClipboardText");
        Assert.Contains(calls, c => c.Op == "SetClipboardText");
        Assert.Contains(calls, c => c.Op == "DestroyWindow");

        AssertSingleThread(calls);
    }

    [Fact]
    public async Task DesktopWindow_ControlClose_DoesNotBlockWhenWindowThreadIsStalled()
    {
        var addon = new RecordingDesktopAddon();
        using var enteredPoll = new ManualResetEventSlim(false);
        using var releasePoll = new ManualResetEventSlim(false);
        addon.OnPollEvents = () =>
        {
            enteredPoll.Set();
            releasePoll.Wait(TimeSpan.FromSeconds(5));
        };

        await using var host = await DesktopAppHost.CreateAsync(new DesktopAppHostOptions
        {
            Addon = addon,
            App = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.game"), GpuAdapter = GpuAdapterPreference.Software },
            Window = new DesktopWindowOptions { Title = "Modal Drag Test", Width = 320, Height = 200, Headless = true },
            Upscaler = "none",
            WatchCode = false,
        });

        var stalledFrame = Task.Run(() => host.Frame(1.0));
        Assert.True(enteredPoll.Wait(TimeSpan.FromSeconds(2)), "Window thread did not enter PollEvents.");

        try
        {
            var send = host.AppHost.Connect("main");
            var rpcClose = send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"host.window_control\",\"params\":{\"appId\":\"main\",\"window\":\"main\",\"action\":\"close\"}}", CancellationToken.None);
            var answer = await rpcClose.WaitAsync(TimeSpan.FromMilliseconds(500));
            Assert.NotNull(answer);
            Assert.Contains("\"done\":true", answer, StringComparison.Ordinal);
            Assert.True(host.Window.CloseRequested);

            var directClose = Task.Run(() => host.Window.Control(new WindowControlParams("close")));
            Assert.True(await directClose.WaitAsync(TimeSpan.FromMilliseconds(500)));
        }
        finally
        {
            releasePoll.Set();
            await stalledFrame.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DesktopWindowThread_PendingAndPostDisposeCalls_ThrowObjectDisposedWithoutHanging()
    {
        var thread = new DesktopWindowThread();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var active = thread.InvokeAsync(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return 1;
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var pendingAsync = thread.InvokeAsync(() => 2);
        var pendingSync = Task.Run(() => thread.Invoke(() => 3));
        await Task.Delay(20);

        var disposing = Task.Run(thread.Dispose);
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingAsync.WaitAsync(TimeSpan.FromMilliseconds(500)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingSync.WaitAsync(TimeSpan.FromMilliseconds(500)));
            Assert.Throws<ObjectDisposedException>(() => thread.Invoke(() => { }));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => thread.InvokeAsync(() => 4));
        }
        finally
        {
            release.Set();
            Assert.Equal(1, await active.WaitAsync(TimeSpan.FromSeconds(2)));
            await disposing.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DesktopWindowThread_ReentrancyAndSelfDispose_DoNotDeadlock()
    {
        var thread = new DesktopWindowThread();
        var outerTid = 0;
        var innerSyncTid = 0;
        var innerAsyncTid = 0;
        string? threadName = null;
        bool isBackground = false;

        thread.Invoke(() =>
        {
            Assert.True(thread.IsCurrentThread);
            outerTid = Environment.CurrentManagedThreadId;
            threadName = Thread.CurrentThread.Name;
            isBackground = Thread.CurrentThread.IsBackground;

            innerSyncTid = thread.Invoke(() => Environment.CurrentManagedThreadId);
            var inlineTask = thread.InvokeAsync(() => Environment.CurrentManagedThreadId);
            Assert.True(inlineTask.IsCompletedSuccessfully);
            innerAsyncTid = inlineTask.Result;

            thread.Dispose();
        });

        Assert.Equal(thread.ManagedThreadId, outerTid);
        Assert.Equal(outerTid, innerSyncTid);
        Assert.Equal(outerTid, innerAsyncTid);
        Assert.Equal("icicle-window", threadName);
        Assert.True(isBackground);

        Assert.Throws<ObjectDisposedException>(() => thread.Invoke(() => { }));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => thread.InvokeAsync(() => { }));
    }

    [Fact]
    public async Task DesktopAppHost_CreateAsyncFailure_DisposesWindowAndAudioOnWindowThread()
    {
        var addon = new RecordingDesktopAddon();
        var failingPlugin = new PluginDefinition(
            "test.fail",
            start: async (_, _, ct) =>
            {
                await Task.Run(() => { }, ct).ConfigureAwait(false);
                throw new InvalidOperationException("boom during start");
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DesktopAppHost.CreateAsync(new DesktopAppHostOptions
        {
            Addon = addon,
            App = new AppLaunchInputs { GamePlugin = failingPlugin, GpuAdapter = GpuAdapterPreference.Software },
            Window = new DesktopWindowOptions
            {
                Title = "Rollback Test",
                Width = 320,
                Height = 200,
                Headless = false,
                CreateSurface = _ =>
                {
                    addon.Record("CreateSurface");
                    return new RecordingCanvasContext(addon);
                },
            },
            Upscaler = "auto",
            WatchCode = false,
        }));

        Assert.Equal("boom during start", ex.Message);

        var calls = addon.Calls.ToArray();
        Assert.Contains(calls, c => c.Op == "CreateWindow");
        Assert.Contains(calls, c => c.Op == "CreateSurface");
        Assert.Contains(calls, c => c.Op == "AudioCreate");
        Assert.Contains(calls, c => c.Op == "AudioDestroy");
        Assert.Contains(calls, c => c.Op == "Surface.Dispose");
        Assert.Contains(calls, c => c.Op == "DestroyWindow");
        AssertSingleThread(calls);
    }

    [Fact]
    public async Task DesktopAppHost_CloseAsyncFromOffThread_RunsBeforeDeviceDestroyOnWindowThreadAndIsIdempotent()
    {
        var addon = new RecordingDesktopAddon();
        var device = new AsyncFlushGpuDevice();

        var host = await DesktopAppHost.CreateAsync(new DesktopAppHostOptions
        {
            Addon = addon,
            App = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.game"), GpuAdapter = GpuAdapterPreference.Software },
            Window = new DesktopWindowOptions
            {
                Title = "Close Test",
                Width = 320,
                Height = 200,
                Headless = false,
                CreateSurface = _ =>
                {
                    addon.Record("CreateSurface");
                    return new RecordingCanvasContext(addon);
                },
            },
            Upscaler = "none",
            WatchCode = false,
        });

        await Task.Run(() => host.Window.Target.Configure(device, GpuTextureUsage.RenderAttachment));
        await Task.Run(() => host.CloseAsync());
        await host.CloseAsync();

        var calls = addon.Calls.ToArray();
        Assert.Contains(calls, c => c.Op == "Surface.Configure");
        Assert.Contains(calls, c => c.Op == "Surface.Unconfigure");
        Assert.Contains(calls, c => c.Op == "Surface.Dispose");
        Assert.Contains(calls, c => c.Op == "AudioDestroy");
        Assert.Single(calls, c => c.Op == "DestroyWindow");
        AssertSingleThread(calls);
    }

    [Fact]
    public async Task DesktopAppHost_ReplacingActiveWindow_DisposesPreviousOnPreviousWindowThread()
    {
        var addon = new RecordingDesktopAddon();
        DesktopAppHostOptions MakeOptions(string title) => new()
        {
            Addon = addon,
            App = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.game"), GpuAdapter = GpuAdapterPreference.Software },
            Window = new DesktopWindowOptions { Title = title, Width = 320, Height = 200, Headless = true },
            Upscaler = "none",
            WatchCode = false,
        };

        await using var first = await DesktopAppHost.CreateAsync(MakeOptions("First"));
        var firstCreateTid = addon.Calls.First(c => c.Op == "CreateWindow").ThreadId;

        await using var second = await DesktopAppHost.CreateAsync(MakeOptions("Second"));
        var creates = addon.Calls.Where(c => c.Op == "CreateWindow").ToArray();
        var destroysAfterReplace = addon.Calls.Where(c => c.Op == "DestroyWindow").ToArray();

        Assert.Equal(2, creates.Length);
        var secondCreateTid = creates[1].ThreadId;
        Assert.NotEqual(firstCreateTid, secondCreateTid);
        Assert.Single(destroysAfterReplace);
        Assert.Equal(firstCreateTid, destroysAfterReplace[0].ThreadId);

        await second.CloseAsync();
        await first.CloseAsync();

        var allDestroys = addon.Calls.Where(c => c.Op == "DestroyWindow").ToArray();
        Assert.Equal(2, allDestroys.Length);
        Assert.Equal(secondCreateTid, allDestroys[1].ThreadId);
    }

    private static void AssertSingleThread(IReadOnlyList<(string Op, int ThreadId)> calls)
    {
        var create = calls.First(c => c.Op == "CreateWindow");
        var mismatches = calls
            .Where(c => c.ThreadId != create.ThreadId)
            .Select(c => $"{c.Op}@{c.ThreadId} (expected {create.ThreadId})")
            .ToArray();
        Assert.True(mismatches.Length == 0, $"Cross-thread native calls detected:\n{string.Join('\n', mismatches)}");
    }

    private sealed class RecordingDesktopAddon : IDesktopNativeAddon
    {
        public ConcurrentQueue<(string Op, int ThreadId)> Calls { get; } = new();
        public Action? OnPollEvents { get; set; }
        public string Clipboard { get; set; } = "hello";
        public PollEventsResult NextPoll { get; set; } = new([], [], [], []);

        public void Record(string op) => Calls.Enqueue((op, Environment.CurrentManagedThreadId));

        public void SetEnv(string name, string? value) => Record($"SetEnv:{name}");
        public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) => Record("SyncUpscalerEnv");
        public string LastError() => string.Empty;
        public string LastReason() => string.Empty;
        public DesktopAddonVersion GetVersion() => new("0.3.0", 1, "linux", "x64", true, "3.4", "x11", "C");
        public VulkanProbeResult ProbeVulkan() { Record("ProbeVulkan"); return new(true, "libvulkan.so.1", "", []); }
        public UpscalerProbeReport ProbeUpscalers() { Record("ProbeUpscalers"); return new("linux", null, []); }
        public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden)
        {
            Record("CreateWindow");
            return new(id, 1, width, height, width, height, 1.0, new NativeWindowHandleInfo("x11", "0x10", "0x20", ""));
        }
        public bool DestroyWindow(string windowId) { Record("DestroyWindow"); return true; }
        public WindowMetricsInfo GetWindowMetrics(string windowId) { Record("GetWindowMetrics"); return new(320, 200, 320, 200, 1.0); }
        public bool SetWindowSize(string windowId, int width, int height) { Record("SetWindowSize"); return true; }
        public bool MinimizeWindow(string windowId) { Record("MinimizeWindow"); return true; }
        public bool ToggleMaximizeWindow(string windowId) { Record("ToggleMaximizeWindow"); return true; }
        public bool RestoreWindow(string windowId) { Record("RestoreWindow"); return true; }
        public bool SetWindowFullscreen(string windowId, bool fullscreen) { Record("SetWindowFullscreen"); return true; }
        public NativeWindowFlags GetWindowState(string windowId) { Record("GetWindowState"); return new(false, false, false, true); }
        public bool StartWindowDrag(string windowId, string mode) { Record("StartWindowDrag"); return true; }
        public string GetClipboardText(string windowId) { Record("GetClipboardText"); return Clipboard; }
        public bool SetClipboardText(string windowId, string text) { Record("SetClipboardText"); Clipboard = text; return true; }
        public PollEventsResult PollEvents()
        {
            Record("PollEvents");
            OnPollEvents?.Invoke();
            var next = NextPoll;
            NextPoll = new([], [], [], []);
            return next;
        }
        public bool SetImeState(string windowId, HostImeState? state) { Record("SetImeState"); return true; }
        public bool SetCursor(string windowId, string cursor) { Record("SetCursor"); return true; }
        public bool SetPointerLock(string windowId, bool locked) { Record("SetPointerLock"); return true; }
        public uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes) { Record("PollGamepads"); return 0; }
        public ulong CreateUpscalerContext(UpscalerContextCreateRequest request) => 1UL;
        public UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest request) => new(true, true, "ok");
        public bool DestroyUpscalerContext(ulong contextId) => true;
        public ulong AudioCreate(bool headlessNull) { Record("AudioCreate"); return 42UL; }
        public void AudioDestroy(ulong handle) => Record("AudioDestroy");
        public int AudioGetState(ulong handle) => 1;
        public uint AudioGetSampleRate(ulong handle) => 48000;
        public bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data) => true;
        public void AudioUnloadClip(ulong handle, uint clipId) { }
        public bool AudioPlayVoice(ulong handle, uint voiceId, uint clipId, float gain, float pitch, bool loop, float offsetSeconds, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => true;
        public void AudioUpdateVoice(ulong handle, uint voiceId, float gain, float pitch, bool loop, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) { }
        public void AudioStopVoice(ulong handle, uint voiceId) { }
        public void AudioSetListener(ulong handle, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) { }
    }

    private sealed class RecordingCanvasContext(RecordingDesktopAddon addon) : IGpuCanvasContext
    {
        private GpuCanvasConfiguration? _last;
        public void Configure(GpuCanvasConfiguration configuration) { addon.Record("Surface.Configure"); _last = configuration; }
        public void Unconfigure() => addon.Record("Surface.Unconfigure");
        public GpuCanvasConfiguration? GetConfiguration() => _last;
        public IGpuTexture GetCurrentTexture()
        {
            addon.Record("Surface.GetCurrentTexture");
            return new FakeTexture(GpuTextureFormat.Bgra8Unorm, GpuTextureUsage.RenderAttachment);
        }
        public void Present() => addon.Record("Surface.Present");
        public void Dispose() => addon.Record("Surface.Dispose");
    }

    private sealed class AsyncFlushGpuDevice : INativeGpuDevice, IGpuQueue
    {
        private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new();
        public string Label { get; set; } = string.Empty;
        public IReadOnlySet<string> Features { get; } = new HashSet<string>();
        public GpuLimits Limits { get; } = new();
        public GpuAdapterInfo AdapterInfo { get; } = new();
        public IGpuQueue Queue => this;
        public Task<GpuDeviceLostInfo> Lost => _lost.Task;
        public event Action<GpuError>? UncapturedError { add { } remove { } }
        public double TimestampPeriod => 1.0;
        public bool Poll() => false;
        public NativeVulkanHandles? GetVulkanHandles() => null;
        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) { }
        public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }
        public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size) { }
        public async Task OnSubmittedWorkDoneAsync() => await Task.Delay(1).ConfigureAwait(false);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new FakeTexture(descriptor.Format, descriptor.Usage);
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => throw new NotSupportedException();
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => throw new NotSupportedException();
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => throw new NotSupportedException();
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => throw new NotSupportedException();
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => throw new NotSupportedException();
        public void PushErrorScope(GpuErrorFilter filter) { }
        public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);
        public void Destroy() { }
        public void Dispose() { }
    }

    private sealed class FakeTexture(GpuTextureFormat format, GpuTextureUsage usage) : IGpuTexture
    {
        public string Label { get; set; } = string.Empty;
        public uint Width => 320;
        public uint Height => 200;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public GpuTextureDimension Dimension => GpuTextureDimension.D2;
        public GpuTextureFormat Format { get; } = format;
        public GpuTextureUsage Usage { get; } = usage;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => throw new NotSupportedException();
        public void Destroy() { }
        public void Dispose() { }
    }
}
