using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.WebGpu.Native;

namespace Icicle.Hosts.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DesktopConsoleErrorCollection
{
    public const string Name = "DesktopConsoleError";
}

[Collection(DesktopConsoleErrorCollection.Name)]
public sealed class DesktopSurfaceAcquireLoggingTests
{
    [Fact]
    public void TryGetCurrentTexture_EdgeTriggersSkipWarningLogs()
    {
        var prevErr = Console.Error;
        using var sw = new StringWriter();
        using var syncErr = TextWriter.Synchronized(sw);
        Console.SetError(syncErr);
        try
        {
            var (win, addon, surface) = DesktopSurfaceAcquireTests.CreateWindow(120, 80);
            using (win)
            {
                addon.Metrics = new WindowMetricsInfo(120, 80, 120, 80, 1.0);
                surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
                surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
                surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Occluded));
                surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Occluded));

                Assert.Null(win.Target.TryGetCurrentTexture());
                Assert.Null(win.Target.TryGetCurrentTexture());
                Assert.Null(win.Target.TryGetCurrentTexture());
                Assert.Null(win.Target.TryGetCurrentTexture());

                // Success clears last skipped status so a subsequent Timeout logs again.
                Assert.NotNull(win.Target.TryGetCurrentTexture());
                surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
                Assert.Null(win.Target.TryGetCurrentTexture());
            }
        }
        finally
        {
            Console.SetError(prevErr);
        }

        var lines = sw.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Contains("window 'main' skipped frame:", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(3, lines.Length);
        Assert.Contains("status=Timeout (0x3)", lines[0], StringComparison.Ordinal);
        Assert.Contains("status=Occluded (0x30001)", lines[1], StringComparison.Ordinal);
        Assert.Contains("status=Timeout (0x3)", lines[2], StringComparison.Ordinal);
    }
}

public sealed class DesktopSurfaceAcquireTests
{
    [Theory]
    [InlineData(1u, false, GpuSurfaceAcquireStatus.SuccessOptimal, false)]
    [InlineData(2u, false, GpuSurfaceAcquireStatus.SuccessSuboptimal, false)]
    [InlineData(3u, false, GpuSurfaceAcquireStatus.Timeout, true)]
    [InlineData(4u, false, GpuSurfaceAcquireStatus.Outdated, true)]
    [InlineData(5u, false, GpuSurfaceAcquireStatus.Lost, true)]
    [InlineData(6u, false, GpuSurfaceAcquireStatus.Error, false)]
    [InlineData(0x00030001u, false, GpuSurfaceAcquireStatus.Occluded, true)]
    [InlineData(0x99u, false, GpuSurfaceAcquireStatus.Unknown, false)]
    [InlineData(1u, true, GpuSurfaceAcquireStatus.SuccessOptimal, false)]
    [InlineData(2u, true, GpuSurfaceAcquireStatus.SuccessSuboptimal, false)]
    [InlineData(3u, true, GpuSurfaceAcquireStatus.DeviceLost, false)]
    [InlineData(4u, true, GpuSurfaceAcquireStatus.DeviceLost, false)]
    [InlineData(5u, true, GpuSurfaceAcquireStatus.DeviceLost, false)]
    [InlineData(6u, true, GpuSurfaceAcquireStatus.DeviceLost, false)]
    [InlineData(0x00030001u, true, GpuSurfaceAcquireStatus.DeviceLost, false)]
    public void ClassifyAcquireStatus_MapsNativeCodesAndDeviceLoss(
        uint rawStatus,
        bool deviceLost,
        GpuSurfaceAcquireStatus expected,
        bool expectedTransient)
    {
        var classified = NativeCanvasContext.ClassifyAcquireStatus(rawStatus, deviceLost);
        Assert.Equal(expected, classified);

        var ex = new GpuSurfaceException(classified, rawStatus);
        Assert.IsAssignableFrom<GpuException>(ex);
        Assert.Equal(classified, ex.Status);
        Assert.Equal(rawStatus, ex.RawStatus);
        Assert.Equal(expectedTransient, ex.IsTransient);
        Assert.Contains($"status={classified} (0x{rawStatus:X})", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GpuSurfaceException_OutOfMemoryAndDeviceLostAreFatal()
    {
        var oom = new GpuSurfaceException(GpuSurfaceAcquireStatus.OutOfMemory);
        Assert.False(oom.IsTransient);
        Assert.Equal(7u, oom.RawStatus);
        Assert.Contains("status=OutOfMemory (0x7)", oom.Message, StringComparison.Ordinal);

        var lost = new GpuSurfaceException(GpuSurfaceAcquireStatus.DeviceLost, rawStatus: 5u);
        Assert.False(lost.IsTransient);
        Assert.Equal(5u, lost.RawStatus);
        Assert.Contains("status=DeviceLost (0x5)", lost.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryGetCurrentTexture_TimeoutUnchangedSkipsWithoutReconfigure_ChangedSizeReconfiguresOnce()
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            addon.Metrics = new WindowMetricsInfo(120, 80, 120, 80, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));

            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(1, surface.ConfigureCount);
            Assert.Equal(0, surface.UnconfigureCount);
            Assert.Equal(0, surface.PresentCount);
            Assert.Equal(1, surface.AcquireCount);
            Assert.Equal(1, addon.GetMetricsCount);

            // Resize observed on timeout triggers one reconfigure + retry and succeeds.
            addon.Metrics = new WindowMetricsInfo(240, 160, 240, 160, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));

            var tex = win.Target.TryGetCurrentTexture();
            Assert.NotNull(tex);
            Assert.Equal(2, surface.ConfigureCount);
            Assert.Equal(240u, surface.LastConfig!.Width);
            Assert.Equal(160u, surface.LastConfig.Height);
            Assert.Equal(3, surface.AcquireCount);

            // Resize observed on timeout whose retry still times out skips cleanly.
            addon.Metrics = new WindowMetricsInfo(300, 200, 300, 200, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));

            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(3, surface.ConfigureCount);
            Assert.Equal(0, surface.PresentCount);
        }
    }

    [Fact]
    public void TryGetCurrentTexture_OccludedSkipsWithoutReconfigureOrMetricsQuery()
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Occluded));

            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(1, surface.ConfigureCount);
            Assert.Equal(0, surface.UnconfigureCount);
            Assert.Equal(0, addon.GetMetricsCount);
            Assert.Equal(1, surface.AcquireCount);
        }
    }

    [Fact]
    public void WaitEventsWhileHidden_BlocksOnWindowEventsOnlyWhileOccluded()
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            Assert.False(win.WaitEventsWhileHidden());

            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Occluded));
            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.True(win.WaitEventsWhileHidden());
            Assert.Equal(1, addon.WaitEventsCount);

            Assert.NotNull(win.Target.TryGetCurrentTexture());
            Assert.False(win.WaitEventsWhileHidden());
            Assert.Equal(1, addon.WaitEventsCount);
        }
    }

    [Theory]
    [InlineData(GpuSurfaceAcquireStatus.Outdated)]
    [InlineData(GpuSurfaceAcquireStatus.Lost)]
    public void TryGetCurrentTexture_OutdatedAndLost_RetryUnconfigureAndAutoRecover(GpuSurfaceAcquireStatus status)
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            // First acquire fails once -> reconfigures & retries -> succeeds.
            addon.Metrics = new WindowMetricsInfo(160, 90, 160, 90, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(status));
            var recovered = win.Target.TryGetCurrentTexture();
            Assert.NotNull(recovered);
            Assert.Equal(2, surface.ConfigureCount);
            Assert.Equal(0, surface.UnconfigureCount);

            // Second acquire fails twice -> unconfigures and skips frame.
            surface.EnqueueFailure(new GpuSurfaceException(status));
            surface.EnqueueFailure(new GpuSurfaceException(status));
            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(3, surface.ConfigureCount);
            Assert.Equal(1, surface.UnconfigureCount);

            // Next frame with positive size automatically reconfigures and succeeds.
            var next = win.Target.TryGetCurrentTexture();
            Assert.NotNull(next);
            Assert.Equal(4, surface.ConfigureCount);
            Assert.Equal(160u, surface.LastConfig!.Width);
            Assert.Equal(90u, surface.LastConfig.Height);
        }
    }

    [Theory]
    [InlineData(GpuSurfaceAcquireStatus.Outdated)]
    [InlineData(GpuSurfaceAcquireStatus.Timeout)]
    public void TryGetCurrentTexture_ZeroByZeroRace_SkipsUnconfiguresAndRecoversWhenMetricsRestore(GpuSurfaceAcquireStatus status)
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            addon.Metrics = new WindowMetricsInfo(0, 0, 0, 0, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(status));

            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(1, surface.UnconfigureCount);
            Assert.Equal(0u, win.Target.Width);
            Assert.Equal(0u, win.Target.Height);

            // Still minimized on next frame: stays null without reconfiguring.
            Assert.Null(win.Target.TryGetCurrentTexture());
            Assert.Equal(1, surface.ConfigureCount);

            // Restored metrics (> 0) trigger automatic reconfigure and recovery.
            addon.Metrics = new WindowMetricsInfo(320, 200, 320, 200, 1.5);
            var tex = win.Target.TryGetCurrentTexture();
            Assert.NotNull(tex);
            Assert.Equal(2, surface.ConfigureCount);
            Assert.Equal(320u, surface.LastConfig!.Width);
            Assert.Equal(200u, surface.LastConfig.Height);
            Assert.Equal(320u, win.Target.Width);
            Assert.Equal(200u, win.Target.Height);
        }
    }

    [Theory]
    [InlineData(GpuSurfaceAcquireStatus.DeviceLost, 5u)]
    [InlineData(GpuSurfaceAcquireStatus.OutOfMemory, 7u)]
    [InlineData(GpuSurfaceAcquireStatus.Error, 6u)]
    public void TryGetCurrentTexture_FatalStatuses_PropagateWithoutRetryAndPreserveStatusMessage(
        GpuSurfaceAcquireStatus status,
        uint rawStatus)
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            surface.EnqueueFailure(new GpuSurfaceException(status, rawStatus));

            var ex = Assert.Throws<GpuSurfaceException>(() => win.Target.TryGetCurrentTexture());
            Assert.False(ex.IsTransient);
            Assert.Equal(status, ex.Status);
            Assert.Equal(rawStatus, ex.RawStatus);
            Assert.Contains($"status={status} (0x{rawStatus:X})", ex.Message, StringComparison.Ordinal);
            Assert.Equal(1, surface.ConfigureCount);
            Assert.Equal(1, surface.AcquireCount);
            Assert.Equal(0, addon.GetMetricsCount);
        }
    }

    [Fact]
    public void TryGetCurrentTexture_OutdatedRetryHittingFatalDeviceLost_Propagates()
    {
        var (win, _, surface) = CreateWindow(120, 80);
        using (win)
        {
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated));
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.DeviceLost, rawStatus: 5u));

            var ex = Assert.Throws<GpuSurfaceException>(() => win.Target.TryGetCurrentTexture());
            Assert.Equal(GpuSurfaceAcquireStatus.DeviceLost, ex.Status);
            Assert.Contains("status=DeviceLost (0x5)", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RenderWindow_TryEnsureTexture_PreservesPriorNonZeroSizeWhenSkipped()
    {
        var (win, addon, surface) = CreateWindow(640, 480);
        using var session = GpuSession.CreateBorrowed(new StubGpuDevice());
        using (win)
        using (surface)
        {
            var rw = new RenderWindow
            {
                Id = "main",
                Size = new WindowSize(640, 480),
                Presented = win.Target,
            };

            Assert.NotNull(rw.TryEnsureTexture(session));
            Assert.Equal(new WindowSize(640, 480), rw.Size);
            Assert.NotNull(rw.LastTarget);

            // Transient 0x0 race returns null, clears LastTarget, and keeps prior non-zero Size.
            addon.Metrics = new WindowMetricsInfo(0, 0, 0, 0, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated));
            Assert.Null(rw.TryEnsureTexture(session));
            Assert.Null(rw.LastTarget);
            Assert.Equal(0u, win.Target.Width);
            Assert.Equal(new WindowSize(640, 480), rw.Size);

            // Recovery updates Size to restored positive dimensions.
            addon.Metrics = new WindowMetricsInfo(800, 600, 800, 600, 1.0);
            Assert.NotNull(rw.TryEnsureTexture(session));
            Assert.Equal(new WindowSize(800, 600), rw.Size);
        }
    }

    [Fact]
    public async Task RenderPlugin_SkipsPresentAndPreservesMainSize_OnTransientFailureAndRecovers()
    {
        var addon = new StubDesktopAddon { Metrics = new WindowMetricsInfo(120, 80, 120, 80, 1.0) };
        using var surface = new ScriptedCanvasContext();
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions
        {
            Width = 120,
            Height = 80,
            Headless = false,
            CreateSurface = _ => surface,
        });
        var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new StubRenderHost(gpu, win.Target);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            Assert.Equal(1, surface.ConfigureCount);

            // Frame 1: transient Timeout skips Present() without crashing.
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.AcquireCount);
            Assert.Equal(0, surface.PresentCount);
            Assert.Equal(0, win.Presentation.PresentedFrames);

            // Frame 2: normal acquire presents once.
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, win.Presentation.PresentedFrames);

            // Frame 3: 0x0 minimization race during Outdated skips and unconfigures cleanly.
            addon.Metrics = new WindowMetricsInfo(0, 0, 0, 0, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, surface.UnconfigureCount);
            Assert.Equal(0u, win.Target.Width);

            // Frame 4: restore resize event reconfigures surface and resumes presenting.
            addon.Metrics = new WindowMetricsInfo(240, 160, 240, 160, 1.0);
            addon.NextPoll = new PollEventsResult([], [new WindowResizedEvent("main", 240, 160, 240, 160, 1.0)], [], []);
            _ = win.Input.Drain();
            app.Step(1.0 / 60.0);
            Assert.Equal(2, surface.PresentCount);
            Assert.Equal(240u, surface.LastConfig!.Width);
            Assert.Equal(160u, surface.LastConfig.Height);
        }
        finally
        {
            surface.Dispose();
            await app.DisposeAsync();
            (gpu as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task RenderPlugin_RecoversFromZeroByZeroMinimization_WithoutWindowResizedEvent()
    {
        var addon = new StubDesktopAddon { Metrics = new WindowMetricsInfo(120, 80, 120, 80, 1.0) };
        using var surface = new ScriptedCanvasContext();
        using var win = DesktopWindow.Create(addon, new DesktopWindowOptions
        {
            Width = 120,
            Height = 80,
            Headless = false,
            CreateSurface = _ => surface,
        });
        var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new StubRenderHost(gpu, win.Target);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.PresentCount);

            addon.Metrics = new WindowMetricsInfo(0, 0, 0, 0, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Outdated));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, surface.UnconfigureCount);
            Assert.Equal(0u, win.Target.Width);

            // Still minimized: stays skipped without reconfiguring.
            app.Step(1.0 / 60.0);
            Assert.Equal(1, surface.PresentCount);

            // Restore metrics with NO WindowResizedEvent / Input.Drain().
            addon.Metrics = new WindowMetricsInfo(240, 160, 240, 160, 1.0);
            app.Step(1.0 / 60.0);
            Assert.Equal(2, surface.PresentCount);
            Assert.Equal(2, win.Presentation.PresentedFrames);
            Assert.Equal(240u, surface.LastConfig!.Width);
            Assert.Equal(160u, surface.LastConfig.Height);
            Assert.Equal(240u, win.Target.Width);
            Assert.Equal(160u, win.Target.Height);
        }
        finally
        {
            surface.Dispose();
            await app.DisposeAsync();
            (gpu as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void PresentationTargetDefaultTryGetCurrentTexture_ReturnsNullWhenZeroSized()
    {
        IPresentationTarget target = new ZeroSizedDefaultTarget();
        Assert.Null(target.TryGetCurrentTexture());
    }

    [Fact]
    public void Present_AfterSkippedFrameOrWithoutAcquire_DoesNotPresentOrIncrementCounter()
    {
        var (win, addon, surface) = CreateWindow(120, 80);
        using (win)
        {
            // No texture acquired yet.
            win.Target.Present();
            Assert.Equal(0, surface.PresentCount);
            Assert.Equal(0, win.Presentation.PresentedFrames);

            // Skipped frame (Timeout).
            addon.Metrics = new WindowMetricsInfo(120, 80, 120, 80, 1.0);
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Timeout));
            Assert.Null(win.Target.TryGetCurrentTexture());
            win.Target.Present();
            Assert.Equal(0, surface.PresentCount);
            Assert.Equal(0, win.Presentation.PresentedFrames);

            // Normal acquire followed by Present increments once; duplicate Present is ignored.
            Assert.NotNull(win.Target.TryGetCurrentTexture());
            win.Target.Present();
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, win.Presentation.PresentedFrames);
            win.Target.Present();
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, win.Presentation.PresentedFrames);

            // Skipped frame (Occluded) leaves counters untouched.
            surface.EnqueueFailure(new GpuSurfaceException(GpuSurfaceAcquireStatus.Occluded));
            Assert.Null(win.Target.TryGetCurrentTexture());
            win.Target.Present();
            Assert.Equal(1, surface.PresentCount);
            Assert.Equal(1, win.Presentation.PresentedFrames);
        }
    }

    private sealed class ZeroSizedDefaultTarget : IPresentationTarget
    {
        public uint Width => 0u;
        public uint Height => 80u;
        public float ScaleFactor => 1f;
        public GpuTextureFormat Format => GpuTextureFormat.Bgra8Unorm;
        public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment) { }
        public void Unconfigure() { }
        public IGpuTexture GetCurrentTexture() => throw new InvalidOperationException("should not be called for 0x0 target");
        public void Present() { }
    }

    private sealed class StubRenderHost(IGpu gpu, IPresentationTarget mainTarget) : IRenderHost
    {
        public string Name => "test-desktop";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public IReadOnlyDictionary<string, IPresentationTarget> PresentationTargets { get; } =
            new Dictionary<string, IPresentationTarget>(StringComparer.Ordinal) { ["main"] = mainTarget };
    }

    internal static (DesktopWindow Window, StubDesktopAddon Addon, ScriptedCanvasContext Surface) CreateWindow(int width, int height)
    {
        var addon = new StubDesktopAddon { Metrics = new WindowMetricsInfo(width, height, width, height, 1.0) };
        var surface = new ScriptedCanvasContext();
        var win = DesktopWindow.Create(addon, new DesktopWindowOptions
        {
            Width = width,
            Height = height,
            Headless = false,
            CreateSurface = _ => surface,
        });
        win.Target.Configure(new StubGpuDevice());
        return (win, addon, surface);
    }

    internal sealed class ScriptedCanvasContext : IGpuCanvasContext
    {
        private readonly Queue<Exception?> _outcomes = new();
        private readonly List<IGpuTexture> _created = [];
        public int ConfigureCount { get; private set; }
        public int UnconfigureCount { get; private set; }
        public int AcquireCount { get; private set; }
        public int PresentCount { get; private set; }
        public GpuCanvasConfiguration? LastConfig { get; private set; }

        public void EnqueueFailure(Exception ex) => _outcomes.Enqueue(ex);

        public void Configure(GpuCanvasConfiguration configuration)
        {
            ConfigureCount++;
            LastConfig = configuration;
        }

        public void Unconfigure() => UnconfigureCount++;
        public GpuCanvasConfiguration? GetConfiguration() => LastConfig;

        public IGpuTexture GetCurrentTexture()
        {
            AcquireCount++;
            if (_outcomes.Count > 0 && _outcomes.Dequeue() is { } ex)
                throw ex;
            var w = LastConfig?.Width is > 0 ? LastConfig.Width : 120u;
            var h = LastConfig?.Height is > 0 ? LastConfig.Height : 80u;
            if (LastConfig is { Device: { } dev })
            {
                var tex = dev.CreateTexture(new GpuTextureDescriptor
                {
                    Label = "scripted-surface",
                    Size = new GpuExtent3D(w, h, 1),
                    Format = LastConfig.Format,
                    Usage = LastConfig.Usage,
                });
                _created.Add(tex);
                return tex;
            }
            return new StubTexture(w, h);
        }

        public void Present() => PresentCount++;
        public void Dispose()
        {
            foreach (var tex in _created)
            {
                tex.Destroy();
                tex.Dispose();
            }
            _created.Clear();
        }
    }

    internal sealed class StubDesktopAddon : IDesktopNativeAddon
    {
        public PollEventsResult NextPoll { get; set; } = new([], [], [], []);
        public WindowMetricsInfo Metrics { get; set; } = new(120, 80, 120, 80, 1.0);
        public int GetMetricsCount { get; private set; }

        public void SetEnv(string name, string? value) { }
        public void SyncUpscalerEnv(IReadOnlyDictionary<string, string?>? env = null) { }
        public string LastError() => string.Empty;
        public string LastReason() => string.Empty;
        public DesktopAddonVersion GetVersion() => new("0.3.0", 1, "linux", "x64", true, "3.4", "x11", "C");
        public VulkanProbeResult ProbeVulkan() => new(true, "libvulkan.so.1", "", []);
        public UpscalerProbeReport ProbeUpscalers() => new("linux", null, []);
        public CreatedWindowInfo CreateWindow(string id, string title, int width, int height, bool decorated, bool hidden) =>
            new(id, 1, width, height, width, height, 1.0, new NativeWindowHandleInfo("x11", "0x10", "0x20", ""));
        public bool DestroyWindow(string windowId) => true;
        public WindowMetricsInfo GetWindowMetrics(string windowId) { GetMetricsCount++; return Metrics; }
        public bool SetWindowSize(string windowId, int width, int height) => true;
        public bool MinimizeWindow(string windowId) => true;
        public bool ToggleMaximizeWindow(string windowId) => true;
        public bool RestoreWindow(string windowId) => true;
        public bool SetWindowFullscreen(string windowId, bool fullscreen) => true;
        public NativeWindowFlags GetWindowState(string windowId) => new(false, false, false, true);
        public bool StartWindowDrag(string windowId, string mode) => true;
        public string GetClipboardText(string windowId) => string.Empty;
        public bool SetClipboardText(string windowId, string text) => true;
        public PollEventsResult PollEvents()
        {
            var r = NextPoll;
            NextPoll = new([], [], [], []);
            return r;
        }
        public bool SetImeState(string windowId, HostImeState? state) => true;
        public bool SetCursor(string windowId, string cursor) => true;
        public bool SetPointerLock(string windowId, bool locked) => true;
        public int WaitEventsCount { get; private set; }
        public void WaitEvents(double timeoutSeconds) => WaitEventsCount++;
        public void PostEmptyEvent() { }
        public uint PollGamepads(Span<int> outIds, Span<uint> outButtons, Span<float> outAxes) => 0;
        public ulong CreateUpscalerContext(UpscalerContextCreateRequest request) => 1UL;
        public UpscalerEvaluateResult EvaluateUpscaler(ulong contextId, UpscalerEvaluateRequest request) => new(true, true, "ok");
        public bool DestroyUpscalerContext(ulong contextId) => true;
        public ulong AudioCreate(bool headlessNull) => 0;
        public void AudioDestroy(ulong handle) { }
        public int AudioGetState(ulong handle) => 0;
        public uint AudioGetSampleRate(ulong handle) => 48000;
        public bool AudioLoadClip(ulong handle, uint clipId, ReadOnlySpan<byte> data) => true;
        public void AudioUnloadClip(ulong handle, uint clipId) { }
        public bool AudioPlayVoice(ulong handle, uint voiceId, uint clipId, float gain, float pitch, bool loop, float offsetSeconds, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) => true;
        public void AudioUpdateVoice(ulong handle, uint voiceId, float gain, float pitch, bool loop, bool spatial, float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) { }
        public void AudioStopVoice(ulong handle, uint voiceId) { }
        public void AudioSetListener(ulong handle, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) { }
    }

    private sealed class StubGpuDevice : IGpuDevice, IGpuQueue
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

        public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) { }
        public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }
        public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size) { }
        public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new StubTexture(descriptor.Size.Width, descriptor.Size.Height, descriptor.Format, descriptor.Usage);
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

    private sealed class StubTexture(
        uint width,
        uint height,
        GpuTextureFormat format = GpuTextureFormat.Bgra8Unorm,
        GpuTextureUsage usage = GpuTextureUsage.RenderAttachment) : IGpuTexture, IGpuTextureView
    {
        public string Label { get; set; } = string.Empty;
        public uint Width { get; } = width;
        public uint Height { get; } = height;
        public uint DepthOrArrayLayers => 1;
        public uint MipLevelCount => 1;
        public uint SampleCount => 1;
        public GpuTextureDimension Dimension => GpuTextureDimension.D2;
        public GpuTextureFormat Format { get; } = format;
        public GpuTextureUsage Usage { get; } = usage;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => this;
        public void Destroy() { }
        public void Dispose() { }
    }
}
