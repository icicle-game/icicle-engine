using Icicle.Gpu;

namespace Icicle.Gpu.Tests;

[CollectionDefinition("CoreGpuConsoleSerial", DisableParallelization = true)]
public sealed class CoreGpuConsoleSerialCollection;

[Collection("CoreGpuConsoleSerial")]
public sealed class CoreGpuUnitTests
{
    private sealed record TestAnchor(string Id, IReadOnlyList<string>? Before = null, IReadOnlyList<string>? After = null, ScenePoint? Point = null)
        : IAnchoredFeature;

    [Fact]
    public void CapabilityTierDetectsT0T1AndT2()
    {
        Assert.Equal(CapabilityTier.T0, GpuSession.DetectTier(new HashSet<string>()));
        Assert.Equal(CapabilityTier.T0, GpuSession.DetectTier(new HashSet<string> { "multi-draw-indirect" }));
        Assert.Equal(CapabilityTier.T1, GpuSession.DetectTier(new HashSet<string> { "indirect-first-instance" }));
        Assert.Equal(CapabilityTier.T2, GpuSession.DetectTier(new HashSet<string> { "indirect-first-instance", "multi-draw-indirect" }));
        Assert.Equal(CapabilityTier.T2, GpuSession.DetectTier(new HashSet<string> { "indirect-first-instance", "chromium-experimental-multi-draw-indirect" }));
    }

    [Fact]
    public async Task GpuSessionForcedDowngradeStripsHigherTierFeaturesAndKeepsOptionalFeatures()
    {
        var adapter = new FakeGpuAdapter("indirect-first-instance", "multi-draw-indirect", "timestamp-query");
        using var session = await GpuSession.CreateAsync(new FakeGpu(adapter), new GpuSessionOptions { Tier = CapabilityTier.T0, Generation = 3 });

        Assert.Equal(CapabilityTier.T0, session.Tier);
        Assert.Equal(3, session.Generation);
        Assert.Contains("timestamp-query", session.Features);
        Assert.DoesNotContain("indirect-first-instance", session.Features);
        Assert.DoesNotContain("multi-draw-indirect", session.Features);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GpuSession.CreateAsync(new FakeGpu(new FakeGpuAdapter()), new GpuSessionOptions { Tier = CapabilityTier.T1 }));
    }

    [Theory]
    [InlineData(GpuTextureFormat.Rgba8Unorm, 4u, 4u, 1u, 1u, GpuTextureDimension.D2, 1u, 64UL)]
    [InlineData(GpuTextureFormat.Rgba8Unorm, 8u, 8u, 1u, 4u, GpuTextureDimension.D2, 1u, 340UL)]
    [InlineData(GpuTextureFormat.Depth32Float, 4u, 4u, 2u, 1u, GpuTextureDimension.D2, 1u, 128UL)]
    [InlineData(GpuTextureFormat.Rgba16Float, 4u, 4u, 1u, 1u, GpuTextureDimension.D2, 4u, 512UL)]
    [InlineData(GpuTextureFormat.R8Unorm, 4u, 4u, 4u, 2u, GpuTextureDimension.D3, 1u, 72UL)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnorm, 6u, 6u, 1u, 1u, GpuTextureDimension.D2, 1u, 32UL)]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, 8u, 8u, 1u, 2u, GpuTextureDimension.D2, 1u, 80UL)]
    [InlineData(GpuTextureFormat.Astc6x6Unorm, 12u, 12u, 1u, 1u, GpuTextureDimension.D2, 1u, 64UL)]
    public void TextureBytesEstimateCountsEveryMipLayerAndSample(
        GpuTextureFormat format, uint width, uint height, uint depth, uint mips, GpuTextureDimension dimension, uint samples, ulong expected)
    {
        var tex = new FakeGpuTexture(new GpuTextureDescriptor
        {
            Label = "t",
            Size = new(width, height, depth),
            Format = format,
            MipLevelCount = mips,
            Dimension = dimension,
            SampleCount = samples,
            Usage = GpuTextureUsage.TextureBinding,
        });
        Assert.Equal(expected, GpuSession.TextureBytes(tex));
    }

    [Fact]
    public async Task GpuSessionBorrowedDoesNotDestroyDeviceAndRejectsForcedTier()
    {
        var device = new FakeGpuDevice(["indirect-first-instance", "multi-draw-indirect"]);
        Assert.Throws<InvalidOperationException>(() =>
            GpuSession.CreateBorrowed(device, new GpuSessionOptions { Tier = CapabilityTier.T1 }));

        var session = GpuSession.CreateBorrowed(device);
        var buf = session.CreateBuffer(new GpuBufferDescriptor { Label = "b", Size = 64, Usage = GpuBufferUsage.CopyDst });
        var tex = session.CreateTexture(new GpuTextureDescriptor { Label = "t", Size = new(4, 4), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.CopySrc });
        Assert.Equal(new ResourceStats(1, 64, 1, 64), session.Stats());

        session.Dispose();

        Assert.False(device.Destroyed);
        Assert.True(GpuUnwrap.Unwrap<FakeGpuBuffer>(buf).Destroyed);
        Assert.True(GpuUnwrap.Unwrap<FakeGpuTexture>(tex).Destroyed);
        Assert.Equal(new ResourceStats(0, 0, 0, 0), session.Stats());

        var ownedAdapter = new FakeGpuAdapter();
        var ownedSession = await GpuSession.CreateAsync(new FakeGpu(ownedAdapter));
        ownedSession.Dispose();
        Assert.True(ownedAdapter.LastDevice!.Destroyed);
    }

    [Fact]
    public async Task GpuSessionReadTextureRemoves256ByteRowPaddingAndMapsLostError()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device, new GpuSessionOptions
        {
            LostError = () => new TimeoutException("custom lost"),
        });
        var tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "non-aligned",
            Size = new(3, 2),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });
        var pixels = new byte[3 * 2 * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i + 1);
        device.Queue.WriteTexture(new GpuTexelCopyTextureInfo { Texture = tex }, pixels, new GpuTexelCopyBufferLayout(), new(3, 2));

        var read = await session.ReadTextureAsync(tex);
        Assert.Equal(pixels, read);

        var sub = await session.ReadTextureAsync(tex, new GpuTextureRegion(1, 1, 2, 1));
        Assert.Equal(pixels.AsSpan((1 * 3 + 1) * 4, 2 * 4).ToArray(), sub);

        device.AbortNextMap = true;
        await Assert.ThrowsAsync<TimeoutException>(() => session.ReadTextureAsync(tex));
    }

    [Fact]
    public void GpuSessionMultiDrawIndirectUsesNativeOnT2AndLoopsOnLowerTiers()
    {
        var devT2 = new FakeGpuDevice(["indirect-first-instance", "multi-draw-indirect"]);
        using var s2 = GpuSession.CreateBorrowed(devT2);
        var buf2 = s2.CreateBuffer(new GpuBufferDescriptor { Label = "ind", Size = 64, Usage = GpuBufferUsage.Indirect });
        var pass2 = new FakeRenderPassEncoder("p2");
        s2.MultiDrawIndirect(pass2, buf2, 16, 3);
        Assert.Equal([(16UL, 3u)], pass2.IndirectCalls);

        var devT1 = new FakeGpuDevice(["indirect-first-instance"]);
        using var s1 = GpuSession.CreateBorrowed(devT1);
        var buf1 = s1.CreateBuffer(new GpuBufferDescriptor { Label = "ind", Size = 64, Usage = GpuBufferUsage.Indirect });
        var pass1 = new FakeRenderPassEncoder("p1");
        s1.MultiDrawIndirect(pass1, buf1, 16, 3);
        Assert.Equal([(16UL, (uint?)null), (32UL, null), (48UL, null)], pass1.IndirectCalls);
    }

    [Fact]
    public void AFeatureRunsAtItsPointWhereverItIsRegisteredAndAnchorsDecideAmongThoseAtOne()
    {
        var ordered = FeatureOrder.Sort<TestAnchor>([
            new("tonemap", Point: ScenePoint.Tonemap),
            new("sky", Point: ScenePoint.BeforeTransparent),
            new("fog", Before: ["sky"], Point: ScenePoint.BeforeTransparent),
            new("overlay", After: ["tonemap"]),
            new("surfaces", Point: ScenePoint.Surfaces),
        ]);
        Assert.Equal(["surfaces", "fog", "sky", "tonemap", "overlay"], ordered.Select(f => f.Id).ToArray());

        var error = Assert.Throws<InvalidOperationException>(() => FeatureOrder.Sort<TestAnchor>([
            new("sky", Point: ScenePoint.BeforeTransparent), new("late", Before: ["sky"], Point: ScenePoint.AfterTonemap)]));
        Assert.Contains("\"sky\", \"late\"", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FeatureOrderSortsByAnchorsPreservesRegistrationOrderAndDetectsErrors()
    {
        var ordered = FeatureOrder.Sort<TestAnchor>([
            new("c", After: ["a"]),
            new("a", Before: ["missing"]),
            new("b"),
            new("d", Before: ["b"]),
        ]);
        Assert.Equal(["a", "c", "d", "b"], ordered.Select(f => f.Id).ToArray());

        Assert.Throws<InvalidOperationException>(() =>
            FeatureOrder.Sort<TestAnchor>([new("dup"), new("dup")]));

        Assert.Throws<InvalidOperationException>(() =>
            FeatureOrder.Sort<TestAnchor>([new("x", After: ["y"]), new("y", After: ["x"])]));
    }

    [Fact]
    public async Task PipelineCacheDeduplicatesMapsDiagnosticsAndUsesFallback()
    {
        var device = new FakeGpuDevice([]);
        var code = "line1\nlet bad = 1;";
        device.CompileHook = src => src.Contains("bad", StringComparison.Ordinal)
            ? [new GpuCompilationMessage("syntax error", GpuCompilationMessageType.Error, LineNum: 2, LinePos: 5, Offset: 10)]
            : [];
        var cache = new PipelineCache(device);
        var layout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { Label = "L", BindGroupLayouts = [] });

        var descA = new ComputePipelineState { Label = "label-a", Layout = layout, Compute = new ComputeStageState { EntryPoint = "main" } };
        var descB = new ComputePipelineState { Label = "label-b", Layout = layout, Compute = new ComputeStageState { EntryPoint = "main" } };

        var p1 = cache.Compute("k1", new ComputePipelineRequest(() => ShaderSource.RawShader("mod.ok", "ok"), descA));
        var p2 = cache.Compute("k2", new ComputePipelineRequest(() => ShaderSource.RawShader("mod.ok", "ok"), descB));
        Assert.Same(p1, p2);

        var pFail = cache.Compute("k-fail", new ComputePipelineRequest(
            () => ShaderSource.RawShader("mod.bad", code),
            descA,
            Fallback: ShaderSource.RawShader("mod.fb", "fallback-ok")));

        await cache.ReadyAsync();

        Assert.Equal(PipelineStatus.Ready, p1.Status);
        Assert.NotNull(p1.Pipeline);
        Assert.Equal(1, device.ComputePipelineCreates - 1); // 1 for k1/k2 + 1 for fallback

        Assert.Equal(PipelineStatus.Failed, pFail.Status);
        Assert.NotNull(pFail.Pipeline); // fallback built
        var diag = Assert.Single(pFail.Diagnostics);
        Assert.Equal("syntax error", diag.Message);
        Assert.Equal("mod.bad", diag.Module);
        Assert.Equal(2, diag.Line);
        Assert.Equal(5, diag.Column);

        var (key, reasons) = Assert.Single(cache.TakeFailures());
        Assert.Equal(("k-fail", "syntax error"), (key, Assert.Single(reasons).Message));
        Assert.Empty(cache.TakeFailures());
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference<string> RequestLargeShader(PipelineCache cache, string key, ComputePipelineState desc)
    {
        var code = string.Concat("// large ", new string('x', 4096), "\nfn main() {}");
        cache.Compute(key, new ComputePipelineRequest(() => ShaderSource.RawShader("large.wgsl", code), desc));
        return new WeakReference<string>(code);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool IsAlive<T>(WeakReference<T> weak) where T : class => weak.TryGetTarget(out _);

    [Fact]
    public async Task PipelineCacheSharesModulesByContentAndDoesNotRetainShaderStrings()
    {
        var device = new FakeGpuDevice([]);
        var cache = new PipelineCache(device);
        var desc = new ComputePipelineState { Label = "c", Compute = new ComputeStageState { EntryPoint = "main" } };

        var weakCode = RequestLargeShader(cache, "large-1", desc);
        await cache.ReadyAsync();

        // Identical content in a fresh string instance deduplicates via 256-bit SHA-256 hash.
        var copy = string.Concat("// large ", new string('x', 4096), "\nfn main() {}");
        var twin = cache.Compute("large-2", new ComputePipelineRequest(() => ShaderSource.RawShader("large.wgsl", copy), desc));
        await cache.ReadyAsync();
        Assert.Equal(1, device.ComputePipelineCreates);
        Assert.Equal(PipelineStatus.Ready, twin.Status);

        // Original WGSL string is not retained as a dictionary key after compilation settles.
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!IsAlive(weakCode)) break;
        }
        Assert.False(IsAlive(weakCode));
        GC.KeepAlive(cache);
    }

    private static readonly RenderPipelineState Draw = new() { Vertex = new VertexStageState { EntryPoint = "vs" } };

    private static RenderPipelineRequest DrawRequest(string code, string label = "", ShaderSource? fallback = null) =>
        new(() => ShaderSource.RawShader($"{code}.wgsl", code), Draw with { Label = label }, fallback);

    [Fact]
    public async Task EndingABorrowedSessionReleasesEveryPipelineAndShaderModuleOnce()
    {
        var device = new FakeGpuDevice([]);
        device.CompileHook = code => code == "broken"
            ? [new GpuCompilationMessage("syntax error", GpuCompilationMessageType.Error, LineNum: 1, LinePos: 1, Offset: 0)]
            : [];
        var session = GpuSession.CreateBorrowed(device);
        var a = session.Pipelines.Render("a", DrawRequest("draw", "a"));
        var b = session.Pipelines.Render("b", DrawRequest("draw", "b"));
        var broken = session.Pipelines.Render("broken", DrawRequest("broken", fallback: ShaderSource.RawShader("fallback.wgsl", "fallback")));
        session.Pipelines.Compute("c", new ComputePipelineRequest(() => ShaderSource.RawShader("c.wgsl", "compute"), new ComputePipelineState()));
        await session.Pipelines.ReadyAsync();
        Assert.Same(a, b);
        Assert.Equal((PipelineStatus.Failed, true), (broken.Status, broken.Pipeline is not null));

        session.Dispose();

        // Modules: draw, broken, fallback, compute. Render pipelines: the one a and b share, the fallback.
        Assert.Equal([1, 1, 1, 1], device.ShaderModules.Select(m => m.Disposals));
        Assert.Equal([1, 1], device.RenderPipelines.Select(p => p.Disposals));
        Assert.Equal([1], device.ComputePipelines.Select(p => p.Disposals));
        Assert.False(device.Destroyed);

        using var next = GpuSession.CreateBorrowed(device);
        var again = next.Pipelines.Render("a", DrawRequest("draw", "a"));
        await next.Pipelines.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, again.Status);
        Assert.Equal(0, device.RenderPipelines[^1].Disposals);
    }

    [Fact]
    public async Task APipelineFinishingAfterTheSessionEndsIsReleasedAndMarkedFailed()
    {
        Exception? unobserved = null;
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs e)
        {
            unobserved = e.Exception;
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var device = new FakeGpuDevice([]) { HoldPipelines = created.Task };
            var session = GpuSession.CreateBorrowed(device);
            var late = session.Pipelines.Render("late", DrawRequest("draw"));
            Assert.True(session.Pipelines.HasPending);

            session.Dispose();
            Assert.Equal(0, Assert.Single(device.ShaderModules).Disposals);
            created.SetResult();
            await session.Pipelines.ReadyAsync();
            Assert.True(SpinWait.SpinUntil(() => !session.Pipelines.HasPending, TimeSpan.FromSeconds(5)));
            GC.Collect();
            GC.WaitForPendingFinalizers();

            Assert.Equal(1, Assert.Single(device.RenderPipelines).Disposals);
            Assert.Equal(1, Assert.Single(device.ShaderModules).Disposals);
            Assert.Equal((PipelineStatus.Failed, null), (late.Status, late.Pipeline));
            Assert.Equal("The GPU Session ended before the pipeline was built.", Assert.Single(late.Diagnostics).Message);
            Assert.Empty(session.Pipelines.Entries());
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
        Assert.Null(unobserved);
    }

    [Fact]
    public async Task AShaderModuleABuildIsUsingOutlivesTheSessionUntilTheBuildLetsGo()
    {
        var compiled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new FakeGpuDevice([]) { HoldCompilation = compiled.Task };
        var session = GpuSession.CreateBorrowed(device);
        var held = session.Pipelines.Render("held", DrawRequest("draw"));
        var module = Assert.Single(device.ShaderModules);

        session.Dispose();
        Assert.Equal(0, module.Disposals);

        compiled.SetResult();
        await session.Pipelines.ReadyAsync();
        Assert.True(SpinWait.SpinUntil(() => !session.Pipelines.HasPending, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, module.Disposals);
        Assert.Empty(device.RenderPipelines);
        Assert.Equal((PipelineStatus.Failed, null), (held.Status, held.Pipeline));
    }

    [Fact]
    public void RequestingAPipelineFromAnEndedSessionThrows()
    {
        var device = new FakeGpuDevice([]);
        var session = GpuSession.CreateBorrowed(device);
        session.Pipelines.Render("drawn", DrawRequest("draw"));
        session.Dispose();

        Assert.Throws<ObjectDisposedException>(() => session.Pipelines.Render("drawn", DrawRequest("draw")));
        Assert.Throws<ObjectDisposedException>(() =>
            session.Pipelines.Compute("c", new ComputePipelineRequest(() => ShaderSource.RawShader("c.wgsl", "compute"), new ComputePipelineState())));
        Assert.Single(device.ShaderModules);
    }

    [Fact]
    public async Task GpuSessionRequestsExpandedAdapterBufferLimitsAndIgnoresBaselineOrZero()
    {
        var defaultAdapter = new FakeGpuAdapter();
        Assert.Null(GpuSession.BuildRequiredLimits(defaultAdapter));
        using (await GpuSession.CreateAsync(new FakeGpu(defaultAdapter)))
            Assert.Null(defaultAdapter.LastRequestedLimits);

        var zeroAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = 0, MaxBufferSize = 0 } };
        Assert.Null(GpuSession.BuildRequiredLimits(zeroAdapter));

        var smallAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = 64UL << 20, MaxBufferSize = 128UL << 20 } };
        Assert.Null(GpuSession.BuildRequiredLimits(smallAdapter));

        var undefAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = ulong.MaxValue, MaxBufferSize = ulong.MaxValue } };
        Assert.Null(GpuSession.BuildRequiredLimits(undefAdapter));

        var undefMaxBufAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = 512UL << 20, MaxBufferSize = ulong.MaxValue } };
        var undefMaxBuf = GpuSession.BuildRequiredLimits(undefMaxBufAdapter);
        Assert.NotNull(undefMaxBuf);
        Assert.Equal(256UL << 20, undefMaxBuf!["maxStorageBufferBindingSize"]);
        Assert.False(undefMaxBuf.ContainsKey("maxBufferSize"));

        var clampedAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = 512UL << 20, MaxBufferSize = 256UL << 20 } };
        var clamped = GpuSession.BuildRequiredLimits(clampedAdapter);
        Assert.NotNull(clamped);
        Assert.Equal(256UL << 20, clamped!["maxStorageBufferBindingSize"]);
        Assert.False(clamped.ContainsKey("maxBufferSize"));

        var bigAdapter = new FakeGpuAdapter { Limits = new GpuLimits { MaxStorageBufferBindingSize = 512UL << 20, MaxBufferSize = 1024UL << 20 } };
        using (await GpuSession.CreateAsync(new FakeGpu(bigAdapter)))
        {
            Assert.NotNull(bigAdapter.LastRequestedLimits);
            Assert.Equal(512UL << 20, bigAdapter.LastRequestedLimits!["maxStorageBufferBindingSize"]);
            Assert.Equal(1024UL << 20, bigAdapter.LastRequestedLimits["maxBufferSize"]);
        }
    }

    [Fact]
    public void GpuSessionLogsRateLimitedUncapturedErrorsAndUnsubscribesOnDispose()
    {
        var device = new FakeGpuDevice([]);
        var prevErr = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            var session = GpuSession.CreateBorrowed(device);
            for (var i = 1; i <= 20; i++)
                device.RaiseUncapturedError(new GpuError(GpuErrorType.Validation, $"boom-{i}"));
            session.Dispose();

            // Borrowed device must not keep logging after session disposal.
            device.RaiseUncapturedError(new GpuError(GpuErrorType.Validation, "after-dispose"));
        }
        finally
        {
            Console.SetError(prevErr);
        }

        var text = writer.ToString();
        Assert.Contains("boom-1", text, StringComparison.Ordinal);
        Assert.Contains("boom-16", text, StringComparison.Ordinal);
        Assert.DoesNotContain("boom-17", text, StringComparison.Ordinal);
        Assert.Contains("4", text, StringComparison.Ordinal);
        Assert.DoesNotContain("after-dispose", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(GpuTextureFormat.Undefined, false, false, null)]
    [InlineData(GpuTextureFormat.Rgba8Unorm, false, false, null)]
    [InlineData(GpuTextureFormat.Rgba8UnormSrgb, false, true, null)]
    [InlineData(GpuTextureFormat.Bgra8UnormSrgb, false, true, null)]
    [InlineData(GpuTextureFormat.Depth32Float, false, false, null)]
    [InlineData(GpuTextureFormat.Bc1RgbaUnorm, true, false, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc1RgbaUnormSrgb, true, true, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc3RgbaUnormSrgb, true, true, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc4RUnorm, true, false, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc5RgSnorm, true, false, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc7RgbaUnorm, true, false, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Bc7RgbaUnormSrgb, true, true, "texture-compression-bc")]
    [InlineData(GpuTextureFormat.Etc2Rgb8Unorm, true, false, "texture-compression-etc2")]
    [InlineData(GpuTextureFormat.Etc2Rgba8UnormSrgb, true, true, "texture-compression-etc2")]
    [InlineData(GpuTextureFormat.EacRg11Snorm, true, false, "texture-compression-etc2")]
    [InlineData(GpuTextureFormat.Astc4x4Unorm, true, false, "texture-compression-astc")]
    [InlineData(GpuTextureFormat.Astc4x4UnormSrgb, true, true, "texture-compression-astc")]
    [InlineData(GpuTextureFormat.Astc12x12UnormSrgb, true, true, "texture-compression-astc")]
    public void TextureFormatHelpersClassifyCompressionSrgbAndRequiredFeature(
        GpuTextureFormat format, bool expectedCompressed, bool expectedSrgb, string? expectedFeature)
    {
        Assert.Equal(expectedCompressed, format.IsCompressed());
        Assert.Equal(expectedSrgb, format.IsSrgb());
        Assert.Equal(expectedFeature, format.RequiredCompressionFeature());
    }
}
