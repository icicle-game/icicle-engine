using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.WebGpu.Native;
using Xunit.Abstractions;

namespace Icicle.Gpu.Tests;

[CollectionDefinition("LlvmpipeGpu", DisableParallelization = true)]
public sealed class LlvmpipeGpuCollection;

public sealed class WgpuAbiLayoutTests
{
    private static int Off<T>(string field) where T : unmanaged => (int)Marshal.OffsetOf<T>(field);

    [Fact]
    public void WgpuStructsMatchPinnedHeaderSizesAndOffsets()
    {
        if (IntPtr.Size != 8)
            return;

        Assert.Equal(16, Unsafe.SizeOf<WgpuChainedStruct>());
        Assert.Equal(8, Off<WgpuChainedStruct>(nameof(WgpuChainedStruct.SType)));

        Assert.Equal(16, Unsafe.SizeOf<WgpuStringView>());
        Assert.Equal(8, Off<WgpuStringView>(nameof(WgpuStringView.Length)));

        Assert.Equal(8, Unsafe.SizeOf<WgpuFuture>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuColor>());
        Assert.Equal(12, Unsafe.SizeOf<WgpuOrigin3D>());
        Assert.Equal(12, Unsafe.SizeOf<WgpuExtent3D>());

        Assert.Equal(32, Unsafe.SizeOf<WgpuInstanceDescriptor>());
        Assert.Equal(24, Off<WgpuInstanceDescriptor>(nameof(WgpuInstanceDescriptor.RequiredLimits)));

        Assert.Equal(24, Unsafe.SizeOf<WgpuNativeDisplayHandle>());
        Assert.Equal(8, Off<WgpuNativeDisplayHandle>(nameof(WgpuNativeDisplayHandle.Handle)));

        Assert.Equal(112, Unsafe.SizeOf<WgpuInstanceExtras>());
        Assert.Equal(16, Off<WgpuInstanceExtras>(nameof(WgpuInstanceExtras.Backends)));
        Assert.Equal(24, Off<WgpuInstanceExtras>(nameof(WgpuInstanceExtras.Flags)));
        Assert.Equal(48, Off<WgpuInstanceExtras>(nameof(WgpuInstanceExtras.DxcPath)));
        Assert.Equal(88, Off<WgpuInstanceExtras>(nameof(WgpuInstanceExtras.DisplayHandle)));

        Assert.Equal(16, Unsafe.SizeOf<WgpuInstanceEnumerateAdapterOptions>());
        Assert.Equal(8, Off<WgpuInstanceEnumerateAdapterOptions>(nameof(WgpuInstanceEnumerateAdapterOptions.Backends)));

        Assert.Equal(96, Unsafe.SizeOf<WgpuAdapterInfo>());
        Assert.Equal(72, Off<WgpuAdapterInfo>(nameof(WgpuAdapterInfo.BackendType)));
        Assert.Equal(76, Off<WgpuAdapterInfo>(nameof(WgpuAdapterInfo.AdapterType)));
        Assert.Equal(88, Off<WgpuAdapterInfo>(nameof(WgpuAdapterInfo.SubgroupMinSize)));
        Assert.Equal(92, Off<WgpuAdapterInfo>(nameof(WgpuAdapterInfo.SubgroupMaxSize)));

        Assert.Equal(16, Unsafe.SizeOf<WgpuSupportedFeatures>());

        Assert.Equal(152, Unsafe.SizeOf<WgpuLimits>());
        Assert.Equal(8, Off<WgpuLimits>(nameof(WgpuLimits.MaxTextureDimension1D)));
        Assert.Equal(64, Off<WgpuLimits>(nameof(WgpuLimits.MaxUniformBufferBindingSize)));
        Assert.Equal(72, Off<WgpuLimits>(nameof(WgpuLimits.MaxStorageBufferBindingSize)));
        Assert.Equal(80, Off<WgpuLimits>(nameof(WgpuLimits.MinUniformBufferOffsetAlignment)));
        Assert.Equal(88, Off<WgpuLimits>(nameof(WgpuLimits.MaxVertexBuffers)));
        Assert.Equal(96, Off<WgpuLimits>(nameof(WgpuLimits.MaxBufferSize)));
        Assert.Equal(104, Off<WgpuLimits>(nameof(WgpuLimits.MaxVertexAttributes)));
        Assert.Equal(144, Off<WgpuLimits>(nameof(WgpuLimits.MaxComputeWorkgroupsPerDimension)));
        Assert.Equal(148, Off<WgpuLimits>(nameof(WgpuLimits.MaxImmediateSize)));

        Assert.Equal(24, Unsafe.SizeOf<WgpuQueueDescriptor>());
        Assert.Equal(40, Unsafe.SizeOf<WgpuDeviceLostCallbackInfo>());
        Assert.Equal(16, Off<WgpuDeviceLostCallbackInfo>(nameof(WgpuDeviceLostCallbackInfo.Callback)));
        Assert.Equal(32, Unsafe.SizeOf<WgpuUncapturedErrorCallbackInfo>());
        Assert.Equal(8, Off<WgpuUncapturedErrorCallbackInfo>(nameof(WgpuUncapturedErrorCallbackInfo.Callback)));

        Assert.Equal(144, Unsafe.SizeOf<WgpuDeviceDescriptor>());
        Assert.Equal(48, Off<WgpuDeviceDescriptor>(nameof(WgpuDeviceDescriptor.DefaultQueue)));
        Assert.Equal(72, Off<WgpuDeviceDescriptor>(nameof(WgpuDeviceDescriptor.DeviceLostCallbackInfo)));
        Assert.Equal(112, Off<WgpuDeviceDescriptor>(nameof(WgpuDeviceDescriptor.UncapturedErrorCallbackInfo)));

        Assert.Equal(40, Unsafe.SizeOf<WgpuRequestDeviceCallbackInfo>());
        Assert.Equal(40, Unsafe.SizeOf<WgpuPopErrorScopeCallbackInfo>());
        Assert.Equal(40, Unsafe.SizeOf<WgpuBufferMapCallbackInfo>());
        Assert.Equal(40, Unsafe.SizeOf<WgpuQueueWorkDoneCallbackInfo>());

        Assert.Equal(48, Unsafe.SizeOf<WgpuBufferDescriptor>());
        Assert.Equal(40, Off<WgpuBufferDescriptor>(nameof(WgpuBufferDescriptor.MappedAtCreation)));

        Assert.Equal(80, Unsafe.SizeOf<WgpuTextureDescriptor>());
        Assert.Equal(36, Off<WgpuTextureDescriptor>(nameof(WgpuTextureDescriptor.Size)));
        Assert.Equal(48, Off<WgpuTextureDescriptor>(nameof(WgpuTextureDescriptor.Format)));
        Assert.Equal(64, Off<WgpuTextureDescriptor>(nameof(WgpuTextureDescriptor.ViewFormatCount)));

        Assert.Equal(64, Unsafe.SizeOf<WgpuTextureViewDescriptor>());
        Assert.Equal(48, Off<WgpuTextureViewDescriptor>(nameof(WgpuTextureViewDescriptor.Aspect)));
        Assert.Equal(56, Off<WgpuTextureViewDescriptor>(nameof(WgpuTextureViewDescriptor.Usage)));

        Assert.Equal(64, Unsafe.SizeOf<WgpuSamplerDescriptor>());
        Assert.Equal(48, Off<WgpuSamplerDescriptor>(nameof(WgpuSamplerDescriptor.LodMinClamp)));
        Assert.Equal(60, Off<WgpuSamplerDescriptor>(nameof(WgpuSamplerDescriptor.MaxAnisotropy)));

        Assert.Equal(24, Unsafe.SizeOf<WgpuBufferBindingLayout>());
        Assert.Equal(16, Unsafe.SizeOf<WgpuSamplerBindingLayout>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuTextureBindingLayout>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuStorageTextureBindingLayout>());
        Assert.Equal(120, Unsafe.SizeOf<WgpuBindGroupLayoutEntry>());
        Assert.Equal(16, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.Visibility)));
        Assert.Equal(24, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.BindingArraySize)));
        Assert.Equal(32, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.Buffer)));
        Assert.Equal(56, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.Sampler)));
        Assert.Equal(72, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.Texture)));
        Assert.Equal(96, Off<WgpuBindGroupLayoutEntry>(nameof(WgpuBindGroupLayoutEntry.StorageTexture)));

        Assert.Equal(40, Unsafe.SizeOf<WgpuBindGroupLayoutDescriptor>());
        Assert.Equal(48, Unsafe.SizeOf<WgpuPipelineLayoutDescriptor>());
        Assert.Equal(40, Off<WgpuPipelineLayoutDescriptor>(nameof(WgpuPipelineLayoutDescriptor.ImmediateSize)));

        Assert.Equal(56, Unsafe.SizeOf<WgpuBindGroupEntry>());
        Assert.Equal(16, Off<WgpuBindGroupEntry>(nameof(WgpuBindGroupEntry.Buffer)));
        Assert.Equal(40, Off<WgpuBindGroupEntry>(nameof(WgpuBindGroupEntry.Sampler)));
        Assert.Equal(48, Off<WgpuBindGroupEntry>(nameof(WgpuBindGroupEntry.TextureView)));
        Assert.Equal(48, Unsafe.SizeOf<WgpuBindGroupDescriptor>());

        Assert.Equal(32, Unsafe.SizeOf<WgpuShaderSourceWgsl>());
        Assert.Equal(16, Off<WgpuShaderSourceWgsl>(nameof(WgpuShaderSourceWgsl.Code)));
        Assert.Equal(24, Unsafe.SizeOf<WgpuShaderModuleDescriptor>());

        Assert.Equal(32, Unsafe.SizeOf<WgpuConstantEntry>());
        Assert.Equal(24, Off<WgpuConstantEntry>(nameof(WgpuConstantEntry.Value)));
        Assert.Equal(48, Unsafe.SizeOf<WgpuComputeState>());
        Assert.Equal(80, Unsafe.SizeOf<WgpuComputePipelineDescriptor>());
        Assert.Equal(32, Off<WgpuComputePipelineDescriptor>(nameof(WgpuComputePipelineDescriptor.Compute)));

        Assert.Equal(32, Unsafe.SizeOf<WgpuVertexAttribute>());
        Assert.Equal(16, Off<WgpuVertexAttribute>(nameof(WgpuVertexAttribute.Offset)));
        Assert.Equal(24, Off<WgpuVertexAttribute>(nameof(WgpuVertexAttribute.ShaderLocation)));
        Assert.Equal(40, Unsafe.SizeOf<WgpuVertexBufferLayout>());
        Assert.Equal(16, Off<WgpuVertexBufferLayout>(nameof(WgpuVertexBufferLayout.ArrayStride)));
        Assert.Equal(32, Off<WgpuVertexBufferLayout>(nameof(WgpuVertexBufferLayout.Attributes)));
        Assert.Equal(64, Unsafe.SizeOf<WgpuVertexState>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuPrimitiveState>());
        Assert.Equal(16, Unsafe.SizeOf<WgpuStencilFaceState>());
        Assert.Equal(72, Unsafe.SizeOf<WgpuDepthStencilState>());
        Assert.Equal(20, Off<WgpuDepthStencilState>(nameof(WgpuDepthStencilState.StencilFront)));
        Assert.Equal(36, Off<WgpuDepthStencilState>(nameof(WgpuDepthStencilState.StencilBack)));
        Assert.Equal(68, Off<WgpuDepthStencilState>(nameof(WgpuDepthStencilState.DepthBiasClamp)));
        Assert.Equal(24, Unsafe.SizeOf<WgpuMultisampleState>());
        Assert.Equal(12, Unsafe.SizeOf<WgpuBlendComponent>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuBlendState>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuColorTargetState>());
        Assert.Equal(24, Off<WgpuColorTargetState>(nameof(WgpuColorTargetState.WriteMask)));
        Assert.Equal(64, Unsafe.SizeOf<WgpuFragmentState>());
        Assert.Equal(168, Unsafe.SizeOf<WgpuRenderPipelineDescriptor>());
        Assert.Equal(32, Off<WgpuRenderPipelineDescriptor>(nameof(WgpuRenderPipelineDescriptor.Vertex)));
        Assert.Equal(96, Off<WgpuRenderPipelineDescriptor>(nameof(WgpuRenderPipelineDescriptor.Primitive)));
        Assert.Equal(128, Off<WgpuRenderPipelineDescriptor>(nameof(WgpuRenderPipelineDescriptor.DepthStencil)));
        Assert.Equal(136, Off<WgpuRenderPipelineDescriptor>(nameof(WgpuRenderPipelineDescriptor.Multisample)));
        Assert.Equal(160, Off<WgpuRenderPipelineDescriptor>(nameof(WgpuRenderPipelineDescriptor.Fragment)));

        Assert.Equal(32, Unsafe.SizeOf<WgpuQuerySetDescriptor>());
        Assert.Equal(16, Unsafe.SizeOf<WgpuTexelCopyBufferLayout>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuTexelCopyBufferInfo>());
        Assert.Equal(16, Off<WgpuTexelCopyBufferInfo>(nameof(WgpuTexelCopyBufferInfo.Buffer)));
        Assert.Equal(32, Unsafe.SizeOf<WgpuTexelCopyTextureInfo>());
        Assert.Equal(24, Off<WgpuTexelCopyTextureInfo>(nameof(WgpuTexelCopyTextureInfo.Aspect)));

        Assert.Equal(24, Unsafe.SizeOf<WgpuCommandEncoderDescriptor>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuCommandBufferDescriptor>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuPassTimestampWrites>());
        Assert.Equal(72, Unsafe.SizeOf<WgpuRenderPassColorAttachment>());
        Assert.Equal(16, Off<WgpuRenderPassColorAttachment>(nameof(WgpuRenderPassColorAttachment.DepthSlice)));
        Assert.Equal(24, Off<WgpuRenderPassColorAttachment>(nameof(WgpuRenderPassColorAttachment.ResolveTarget)));
        Assert.Equal(40, Off<WgpuRenderPassColorAttachment>(nameof(WgpuRenderPassColorAttachment.ClearValue)));
        Assert.Equal(48, Unsafe.SizeOf<WgpuRenderPassDepthStencilAttachment>());
        Assert.Equal(24, Off<WgpuRenderPassDepthStencilAttachment>(nameof(WgpuRenderPassDepthStencilAttachment.DepthClearValue)));
        Assert.Equal(44, Off<WgpuRenderPassDepthStencilAttachment>(nameof(WgpuRenderPassDepthStencilAttachment.StencilReadOnly)));
        Assert.Equal(64, Unsafe.SizeOf<WgpuRenderPassDescriptor>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuComputePassDescriptor>());
        Assert.Equal(56, Unsafe.SizeOf<WgpuRenderBundleEncoderDescriptor>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuRenderBundleDescriptor>());

        Assert.Equal(24, Unsafe.SizeOf<WgpuSurfaceDescriptor>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuSurfaceSourceXlibWindow>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuSurfaceSourceWaylandSurface>());
        Assert.Equal(32, Unsafe.SizeOf<WgpuSurfaceSourceWindowsHwnd>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuSurfaceSourceMetalLayer>());
        Assert.Equal(64, Unsafe.SizeOf<WgpuSurfaceCapabilities>());
        Assert.Equal(64, Unsafe.SizeOf<WgpuSurfaceConfiguration>());
        Assert.Equal(24, Unsafe.SizeOf<WgpuSurfaceTexture>());

        Assert.Equal(56, Unsafe.SizeOf<WgpuNativeVulkanHandles>());
        Assert.Equal(32, Off<WgpuNativeVulkanHandles>(nameof(WgpuNativeVulkanHandles.QueueFamilyIndex)));
        Assert.Equal(40, Off<WgpuNativeVulkanHandles>(nameof(WgpuNativeVulkanHandles.GetInstanceProcAddr)));
    }

    [Fact]
    public void WgpuEnumsMatchPinnedHeaderNumericValues()
    {
        // Texture format gaps (R16Unorm/Snorm 0x05..0x06, RG16Unorm/Snorm 0x11..0x12, RGBA16Unorm/Snorm 0x24..0x25).
        Assert.Equal(0x00u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Undefined));
        Assert.Equal(0x04u, WgpuEnums.ToTextureFormat(GpuTextureFormat.R8Sint));
        Assert.Equal(0x07u, WgpuEnums.ToTextureFormat(GpuTextureFormat.R16Uint));
        Assert.Equal(0x10u, WgpuEnums.ToTextureFormat(GpuTextureFormat.R32Sint));
        Assert.Equal(0x13u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Rg16Uint));
        Assert.Equal(0x16u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Rgba8Unorm));
        Assert.Equal(0x1Bu, WgpuEnums.ToTextureFormat(GpuTextureFormat.Bgra8Unorm));
        Assert.Equal(0x23u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Rg32Sint));
        Assert.Equal(0x26u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Rgba16Uint));
        Assert.Equal(0x28u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Rgba16Float));
        Assert.Equal(0x30u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Depth32Float));
        Assert.Equal(0x65u, WgpuEnums.ToTextureFormat(GpuTextureFormat.Astc12x12UnormSrgb));

        foreach (var fmt in Enum.GetValues<GpuTextureFormat>())
            Assert.Equal(fmt, WgpuEnums.FromTextureFormat(WgpuEnums.ToTextureFormat(fmt)));

        // LoadOp order is reversed vs GpuLoadOp (Clear=0, Load=1 -> Load=1, Clear=2).
        Assert.Equal(1u, WgpuEnums.ToLoadOp(GpuLoadOp.Load));
        Assert.Equal(2u, WgpuEnums.ToLoadOp(GpuLoadOp.Clear));
        Assert.Equal(1u, WgpuEnums.ToStoreOp(GpuStoreOp.Store));
        Assert.Equal(2u, WgpuEnums.ToStoreOp(GpuStoreOp.Discard));

        // Binding layout types offset by +2 (BindingNotUsed=0, Undefined=1).
        Assert.Equal(2u, WgpuEnums.ToBufferBindingType(GpuBufferBindingType.Uniform));
        Assert.Equal(4u, WgpuEnums.ToBufferBindingType(GpuBufferBindingType.ReadOnlyStorage));
        Assert.Equal(2u, WgpuEnums.ToSamplerBindingType(GpuSamplerBindingType.Filtering));
        Assert.Equal(4u, WgpuEnums.ToSamplerBindingType(GpuSamplerBindingType.Comparison));
        Assert.Equal(2u, WgpuEnums.ToTextureSampleType(GpuTextureSampleType.Float));
        Assert.Equal(6u, WgpuEnums.ToTextureSampleType(GpuTextureSampleType.Uint));
        Assert.Equal(2u, WgpuEnums.ToStorageTextureAccess(GpuStorageTextureAccess.WriteOnly));
        Assert.Equal(4u, WgpuEnums.ToStorageTextureAccess(GpuStorageTextureAccess.ReadWrite));

        // Vertex formats span 0x01..0x29.
        Assert.Equal(0x01u, WgpuEnums.ToVertexFormat(GpuVertexFormat.Uint8));
        Assert.Equal(0x1Cu, WgpuEnums.ToVertexFormat(GpuVertexFormat.Float32));
        Assert.Equal(0x29u, WgpuEnums.ToVertexFormat(GpuVertexFormat.Unorm8x4Bgra));

        // Critical SType / Feature / OptionalBool values.
        Assert.Equal(0x00000002u, WgpuSType.ShaderSourceWgsl);
        Assert.Equal(0x00030004u, WgpuSType.InstanceExtras);
        Assert.Equal(0x00000008u, WgpuSType.SurfaceSourceAndroidNativeWindow);
        Assert.Equal(4UL, WgpuInstanceBackend.Metal);
        Assert.Equal(1UL, WgpuInstanceBackend.Vulkan);
        Assert.Equal(Marshal.SizeOf<WgpuSurfaceSourceMetalLayer>(), Marshal.SizeOf<WgpuSurfaceSourceAndroidNativeWindow>());
        Assert.Equal(Marshal.SizeOf<WgpuChainedStruct>(), Marshal.OffsetOf<WgpuSurfaceSourceAndroidNativeWindow>("Window").ToInt32());
        Assert.Equal(2u, WgpuOptionalBool.Undefined);
        Assert.True(WgpuEnums.TryParseFeature("multi-draw-indirect", out var mdi));
        Assert.Equal(0x00030004u, mdi);
        Assert.Equal("multi-draw-indirect", WgpuEnums.FeatureToString(mdi));
        Assert.True(WgpuEnums.TryParseFeature("timestamp-query", out var tsq));
        Assert.Equal(0x00000009u, tsq);
        Assert.Equal("timestamp-query", WgpuEnums.FeatureToString(tsq));
        Assert.False(WgpuEnums.TryParseFeature("does-not-exist", out _));
    }

    [Fact]
    public void AllImportedWgpuSymbolsExistInLoadedNativeLibrary()
    {
        var lib = NativeBindings.EnsureLoaded();
        var methods = typeof(NativeBindings)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.Name.StartsWith("wgpu", StringComparison.Ordinal))
            .ToArray();

        Assert.True(methods.Length >= 120, $"Expected >=120 wgpu imports, found {methods.Length}");
        foreach (var m in methods)
            Assert.True(NativeLibrary.TryGetExport(lib, m.Name, out _), $"Missing export '{m.Name}' in wgpu_native");
    }

    [Fact]
    public void ResolveFromLegacyEnvPathFallsBackToSiblingWgpuNative()
    {
        var realLib = Environment.GetEnvironmentVariable("ICICLE_WEBGPU_LIB")
            ?? Environment.GetEnvironmentVariable("ICICLE_WGPU_NATIVE_LIB");
        if (string.IsNullOrEmpty(realLib) || !File.Exists(realLib))
            return;

        var dir = Path.GetDirectoryName(realLib)!;
        var missingWrapperPath = Path.Combine(dir, "nonexistent_legacy_wrapper.so");
        var resolved = NativeBindings.TryResolveFromEnvValue(missingWrapperPath);
        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFileName(realLib), Path.GetFileName(resolved));
    }

    [Fact]
    public void EnvOverrideNamingMissingWgpuNativeThrowsInsteadOfFallingBack()
    {
        const string envVar = "ICICLE_TEST_MISSING_WGPU_NATIVE_LIB";
        var missing = Path.Combine(Path.GetTempPath(), "icicle-missing-native", "libwgpu_native.so");
        Environment.SetEnvironmentVariable(envVar, missing);
        try
        {
            var ex = Assert.Throws<DllNotFoundException>(() => NativeBindings.TryLoadFromEnv(envVar));
            Assert.Contains(envVar, ex.Message, StringComparison.Ordinal);
            Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }

    [Fact]
    public void ParseNagaMessagesMapsLineAndColumnToUtf16Offset()
    {
        var code = "fn ok() {}\nlet x = broken;";
        var msg = "Shader error\n  ┌─ wgsl:2:9\n  │\n2 │ let x = broken;\n";
        var parsed = Assert.Single(NativeGpuShaderModule.ParseNagaMessages(msg, code));
        Assert.Equal(2, parsed.LineNum);
        Assert.Equal(9, parsed.LinePos);
        Assert.Equal(code.IndexOf("broken", StringComparison.Ordinal), parsed.Offset);
        var loc = ShaderSource.RawShader("test.mod", code).Locate(parsed.Offset);
        Assert.Equal(new ShaderLocation("test.mod", 2, 9), loc);
    }

    [Fact]
    public void TextureFormatStringRoundTripCoversAllCoreFormats()
    {
        GpuTextureFormat[] core =
        [
            GpuTextureFormat.Rgba16Float,
            GpuTextureFormat.Rgba8Unorm,
            GpuTextureFormat.Rgba8UnormSrgb,
            GpuTextureFormat.Bgra8Unorm,
            GpuTextureFormat.R32Uint,
            GpuTextureFormat.Rgba32Uint,
            GpuTextureFormat.R32Float,
            GpuTextureFormat.Rg16Float,
            GpuTextureFormat.R8Unorm,
            GpuTextureFormat.Depth32Float,
            GpuTextureFormat.Depth24Plus,
        ];
        foreach (var fmt in core)
        {
            var str = fmt.ToWebGpuString();
            Assert.False(string.IsNullOrEmpty(str));
            Assert.Equal(fmt, GpuEnumExtensions.ParseTextureFormat(str));
        }
    }

    [Fact]
    public void RenderGraphValidatesImportedUsageAndUndeclaredLookups()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var badTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "copy-only",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.CopySrc,
        });

        var missingUsageFeat = new SimpleViewFeature("f", (g, v) =>
            g.RasterPass("p", new RasterPassDeclaration { Color = [v.Target] }, (_, _) => { }));
        using var g1 = new RenderGraph(session, new RenderGraphOptions { Features = [missingUsageFeat] });
        var ex1 = Assert.Throws<InvalidOperationException>(() =>
            g1.Render([new RenderView("v", new RenderPath("p", ["f"]), badTarget)]));
        Assert.Contains("RENDER_ATTACHMENT", ex1.Message, StringComparison.Ordinal);

        var okTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "rt",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var undeclaredFeat = new SimpleViewFeature("u", (g, v) =>
        {
            var extra = g.CreateBuffer("secret", new GraphBufferDescriptor(16));
            g.RasterPass("p", new RasterPassDeclaration { Color = [v.Target] }, (pass, r) => { _ = pass; _ = r.Buffer(extra); });
        });
        using var g2 = new RenderGraph(session, new RenderGraphOptions { Features = [undeclaredFeat] });
        var ex2 = Assert.Throws<InvalidOperationException>(() =>
            g2.Render([new RenderView("v", new RenderPath("p", ["u"]), okTarget)]));
        Assert.Contains("without declaring it", ex2.Message, StringComparison.Ordinal);
    }

    private sealed class SimpleViewFeature(string id, Action<IGraphBuilder, ViewContext> setup) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }
}

[Collection("LlvmpipeGpu")]
public sealed class LlvmpipeNativeGpuTests(ITestOutputHelper output)
{
    private sealed class ViewFeatureImpl(
        string id,
        Action<IGraphBuilder, ViewContext> setup,
        IReadOnlyList<string>? after = null,
        IReadOnlyList<string>? publishes = null) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => after;
        public IReadOnlyList<string>? Publishes => publishes;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    private sealed class ProfileSink : IFrameProfileSink
    {
        public bool PassTiming => true;
        public List<GpuFrameProfile> Profiles { get; } = [];
        public void Keep(GpuFrameProfile profile) => Profiles.Add(profile);
    }

    [Fact]
    public async Task LlvmpipeCreatesOwnedAndBorrowedSessionsWithVulkanHandles()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        Assert.Equal(GpuTextureFormat.Bgra8Unorm, gpu.GetPreferredCanvasFormat());

        using var session = await GpuSession.CreateAsync(gpu);
        output.WriteLine($"Adapter: device='{session.Device.AdapterInfo.Device}', description='{session.Device.AdapterInfo.Description}', fallback={session.Device.AdapterInfo.IsFallbackAdapter}, tier={session.Tier}, features={session.Features.Count}");

        Assert.True(session.Device.AdapterInfo.IsFallbackAdapter);
        Assert.Contains("llvmpipe", session.Device.AdapterInfo.Description, StringComparison.OrdinalIgnoreCase);
        Assert.True(session.Limits.MaxTextureDimension2D >= 8192);
        Assert.True(session.Limits.MaxStorageBufferBindingSize >= 134217728);
        Assert.Equal(1, session.Generation);

        var nativeDev = Assert.IsAssignableFrom<INativeGpuDevice>(session.Device);
        var vk = nativeDev.GetVulkanHandles();
        Assert.NotNull(vk);
        Assert.StartsWith("0x", vk!.Device, StringComparison.Ordinal);

        // Borrowed session tracks only its own allocations and leaves the shared device alive.
        using (var borrowed = GpuSession.CreateBorrowed(session.Device, new GpuSessionOptions { Generation = 2 }))
        {
            Assert.Equal(session.Tier, borrowed.Tier);
            Assert.Equal(2, borrowed.Generation);
            _ = borrowed.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "borrowed-buf",
                Size = 256,
                Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
            });
            Assert.Equal(1, borrowed.Stats().Buffers);
        }

        Assert.False(session.Device.Lost.IsCompleted);
        await session.Device.Queue.OnSubmittedWorkDoneAsync();
    }

    [Fact]
    public async Task LlvmpipeComputeShaderAdds42ToEveryElement()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        const int count = 16;
        var input = new uint[count];
        for (var i = 0; i < count; i++) input[i] = (uint)(i * 10 + 3);
        var byteSize = (ulong)(count * sizeof(uint));

        var storage = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "compute-data",
            Size = byteSize,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
        });
        device.Queue.WriteBuffer(storage, 0, MemoryMarshal.AsBytes(input.AsSpan()));

        const string wgsl = """
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(16)
            fn main(@builtin(global_invocation_id) gid: vec3u) {
                let i = gid.x;
                if (i < arrayLength(&data)) {
                    data[i] = data[i] + 42u;
                }
            }
            """;

        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "add42", Code = wgsl });
        var compInfo = await module.GetCompilationInfoAsync();
        Assert.Empty(compInfo.Messages);

        using var pipeline = await device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "add42-pipe",
            Compute = new GpuProgrammableStage { Module = module, EntryPoint = "main" },
        });
        using var bgl = pipeline.GetBindGroupLayout(0);
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "add42-bg",
            Layout = bgl,
            Entries = [GpuBindGroupEntry.FromBuffer(0, storage)],
        });

        using (var enc = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "add42-enc" }))
        {
            using (var pass = enc.BeginComputePass(new GpuComputePassDescriptor { Label = "add42-pass" }))
            {
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, bg);
                pass.DispatchWorkgroups(1);
                pass.End();
            }
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        var resultBytes = await session.ReadBufferAsync(storage);
        var actual = MemoryMarshal.Cast<byte, uint>(resultBytes).ToArray();
        var expected = input.Select(v => v + 42u).ToArray();
        Assert.Equal(expected, actual);

        // Also verify zero-copy GetMappedMemory invalidation on Unmap and Poll() path.
        using var staging = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "zero-copy",
            Size = 16,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });
        using (var enc = device.CreateCommandEncoder())
        {
            enc.CopyBufferToBuffer(storage, 0, staging, 0, 16);
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }
        var mapTask = staging.MapAsync(GpuMapMode.Read);
        var nativeDev = (INativeGpuDevice)device;
        while (!mapTask.IsCompleted)
        {
            nativeDev.Poll();
            await Task.Delay(1);
        }
        await mapTask;
        var mem = staging.GetMappedMemory();
        Assert.Equal(45u, BinaryPrimitives.ReadUInt32LittleEndian(mem.Span.Slice(0, 4)));
        staging.Unmap();
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Span);
    }

    [Fact]
    public async Task LlvmpipeRenderPassFullscreenTriangleAndUnalignedTextureReadback()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        // 7x5 rgba8unorm: row = 28 bytes (not 256-byte aligned).
        const uint width = 7;
        const uint height = 5;
        var tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "offscreen",
            Size = new(width, height),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        const string wgsl = """
            @vertex
            fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4f {
                var pos = array<vec2f, 3>(
                    vec2f(-1.0, -1.0),
                    vec2f( 3.0, -1.0),
                    vec2f(-1.0,  3.0)
                );
                return vec4f(pos[vid], 0.0, 1.0);
            }
            @fragment
            fn fs() -> @location(0) vec4f {
                return vec4f(1.0, 0.0, 1.0, 1.0);
            }
            """;

        using var module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "tri", Code = wgsl });
        using var pipeline = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "tri-pipe",
            Vertex = new GpuVertexState { Module = module, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = module,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        });

        using (var view = tex.CreateView())
        using (var enc = device.CreateCommandEncoder())
        {
            using (var pass = enc.BeginRenderPass(new GpuRenderPassDescriptor
            {
                Label = "tri-pass",
                ColorAttachments =
                [
                    new GpuRenderPassColorAttachment
                    {
                        View = view,
                        LoadOp = GpuLoadOp.Clear,
                        StoreOp = GpuStoreOp.Store,
                        ClearValue = new GpuColor(0.0, 1.0, 0.0, 1.0),
                    },
                ],
            }))
            {
                pass.SetPipeline(pipeline);
                pass.Draw(3);
                pass.End();
            }
            using var cmd = enc.Finish();
            device.Queue.Submit([cmd]);
        }

        var pixels = await session.ReadTextureAsync(tex);
        Assert.Equal((int)(width * height * 4), pixels.Length);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(255, pixels[i + 0]);
            Assert.Equal(0, pixels[i + 1]);
            Assert.Equal(255, pixels[i + 2]);
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    [Fact]
    public async Task LlvmpipePipelineCacheReusesValidMapsErrorsAndFallsBack()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        const string validWgsl = """
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                return vec4f(0.0, 0.0, 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4f {
                return vec4f(0.0, 1.0, 0.0, 1.0);
            }
            """;
        const string invalidWgsl = """
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
                return undefined_symbol;
            }
            @fragment fn fs() -> @location(0) vec4f {
                return vec4f(1.0);
            }
            """;

        var state = new RenderPipelineState
        {
            Label = "a",
            Vertex = new VertexStageState { EntryPoint = "vs" },
            Fragment = new FragmentStageState
            {
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        };

        var linkCalls = 0;
        var ok1 = session.Pipelines.Render("ok.1", new RenderPipelineRequest(() =>
        {
            linkCalls++;
            return ShaderSource.RawShader("mod.ok", validWgsl);
        }, state));
        var ok2 = session.Pipelines.Render("ok.2", new RenderPipelineRequest(
            () => ShaderSource.RawShader("mod.ok", validWgsl),
            state with { Label = "b" }));
        Assert.Same(ok1, ok2);

        // Same key returns cached entry without re-running shader().
        var ok1Again = session.Pipelines.Render("ok.1", new RenderPipelineRequest(() =>
        {
            linkCalls++;
            return ShaderSource.RawShader("mod.ok", validWgsl);
        }, state));
        Assert.Same(ok1, ok1Again);
        Assert.Equal(1, linkCalls);

        var bad = session.Pipelines.Render("bad.1", new RenderPipelineRequest(
            () => ShaderSource.RawShader("mod.bad", invalidWgsl),
            state,
            Fallback: ShaderSource.RawShader("mod.fallback", validWgsl)));

        await session.Pipelines.ReadyAsync();

        Assert.Equal(PipelineStatus.Ready, ok1.Status);
        Assert.NotNull(ok1.Pipeline);
        Assert.Empty(ok1.Diagnostics);

        Assert.Equal(PipelineStatus.Failed, bad.Status);
        Assert.NotNull(bad.Pipeline); // fallback succeeded
        Assert.NotEmpty(bad.Diagnostics);
        Assert.Equal("mod.bad", bad.Diagnostics[0].Module);
        Assert.Equal(2, bad.Diagnostics[0].Line);
    }

    [Fact]
    public async Task LlvmpipeRenderGraphMultiViewTransientHistoryAndRedraw()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        const string solidWgsl = """
            @group(0) @binding(0) var<uniform> col: vec4f;
            @vertex fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4f {
                var pos = array<vec2f, 3>(vec2f(-1.0, -1.0), vec2f(3.0, -1.0), vec2f(-1.0, 3.0));
                return vec4f(pos[vid], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4f {
                return col;
            }
            """;

        var pipeEntry = session.Pipelines.Render("solid", new RenderPipelineRequest(
            () => ShaderSource.RawShader("solid", solidWgsl),
            new RenderPipelineState
            {
                Vertex = new VertexStageState { EntryPoint = "vs" },
                Fragment = new FragmentStageState
                {
                    EntryPoint = "fs",
                    Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
                },
            }));
        await session.Pipelines.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, pipeEntry.Status);
        var pipe = pipeEntry.Pipeline!;
        using var bgl = pipe.GetBindGroupLayout(0);

        float[] drawColor = [1f, 0f, 0f, 1f]; // red in frame 1
        var seenHistory = new List<string?>();

        var viewAFeat = new ViewFeatureImpl("writer", (g, v) =>
        {
            var tag = $"r={drawColor[0]}";
            var hist = g.History<string>("prevColor", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm }, tag);
            seenHistory.Add(hist.HasState ? hist.State : null);

            var uboBytes = MemoryMarshal.AsBytes(drawColor.AsSpan()).ToArray();
            var ubo = g.UploadBuffer("color-ubo", uboBytes);
            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });

            g.RasterPass("draw-scratch", new RasterPassDeclaration
            {
                Color = [scratch],
                Reads = [GraphAccess.Read(ubo, GraphBufferUsage.Uniform)],
            }, (pass, res) =>
            {
                using var bg = res.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = bgl,
                    Entries = [GpuBindGroupEntry.FromBuffer(0, res.Buffer(ubo))],
                });
                pass.SetPipeline(pipe);
                pass.SetBindGroup(0, bg);
                pass.Draw(3);
            });

            g.CopyPass("to-history", new PassDeclaration
            {
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(hist.Current, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(scratch) },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(hist.Current) },
                    new GpuExtent3D(v.Width, v.Height));
            });

            g.CopyPass("to-target", new PassDeclaration
            {
                Reads = [GraphAccess.Read(hist.HasState ? hist.Previous : hist.Current, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(v.Target, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                var src = res.Texture(hist.HasState ? hist.Previous : hist.Current);
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = src },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(v.Target) },
                    new GpuExtent3D(v.Width, v.Height));
            });

            g.Publish("icicle.latest", hist.Current);
        }, publishes: ["icicle.latest"]);

        var viewBFeat = new ViewFeatureImpl("mirror", (g, v) =>
        {
            var latest = g.Published<GraphTexture>("icicle.latest", "viewA");
            g.CopyPass("copy-from-a", new PassDeclaration
            {
                Reads = [GraphAccess.Read(latest, GraphTextureUsage.CopySrc)],
                Writes = [GraphAccess.Write(v.Target, GraphTextureUsage.CopyDst)],
            }, (enc, res) =>
            {
                enc.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(latest) },
                    new GpuTexelCopyTextureInfo { Texture = res.Texture(v.Target) },
                    new GpuExtent3D(v.Width, v.Height));
            });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [viewAFeat, viewBFeat] });
        var sink = new ProfileSink();
        double clock = 0;
        using var stats = new FrameStatsCollector(session, () => clock += 16.0, sink);

        var targetA = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "targetA",
            Size = new(5, 3),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        var targetB = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "targetB",
            Size = new(5, 3),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        var viewA = new RenderView("viewA", new RenderPath("pa", ["writer"]), targetA);
        var viewB = new RenderView("viewB", new RenderPath("pb", ["mirror"]), targetB);

        // Frame 1 (advances): writes RED (255,0,0,255) into history.current; no previous state yet so targetA & targetB get RED.
        drawColor = [1f, 0f, 0f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 1, Advances = true });
        var hash1 = graph.Snapshot().Hash;
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Redraw frame (advances = false): draws BLUE (0,0,255,255), must NOT pollute history.
        drawColor = [0f, 0f, 1f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Advances = false });
        Assert.Equal(hash1, graph.Snapshot().Hash);
        Assert.Equal([0, 0, 255, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Frame 2 (advances): previous history MUST still be RED from Frame 1 (not BLUE from redraw!), current becomes GREEN.
        drawColor = [0f, 1f, 0f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 2, Advances = true });
        var hash2 = graph.Snapshot().Hash;
        Assert.NotEqual(hash1, hash2); // now reads hist.Previous instead of hist.Current
        Assert.Equal([255, 0, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([0, 255, 0, 255], (await session.ReadTextureAsync(targetB)).Take(4).ToArray());

        // Frame 3 (advances): steady-state hash matches Frame 2; targetA gets GREEN from Frame 2.
        drawColor = [0f, 0f, 1f, 1f];
        graph.Render([viewA, viewB], new RenderFrameOptions { Stats = stats, Step = 3, Advances = true });
        Assert.Equal(hash2, graph.Snapshot().Hash);
        Assert.Equal([0, 255, 0, 255], (await session.ReadTextureAsync(targetA)).Take(4).ToArray());
        Assert.Equal([null, null, "r=1", "r=0"], seenHistory);
    }

    [Fact]
    public async Task LlvmpipeValidationErrorScopeCapturesInvalidCallsWithoutCrashing()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        // Clean scope returns null.
        device.PushErrorScope(GpuErrorFilter.Validation);
        var noErr = await device.PopErrorScopeAsync();
        Assert.Null(noErr);

        // Invalid buffer usage (MapRead | Storage is forbidden by WebGPU) produces a Validation error.
        device.PushErrorScope(GpuErrorFilter.Validation);
        using var invalidBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "invalid",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.Storage,
        });
        var err = await device.PopErrorScopeAsync();
        Assert.NotNull(err);
        Assert.Equal(GpuErrorType.Validation, err!.Type);
        Assert.False(string.IsNullOrWhiteSpace(err.Message));

        // Buffer mapAsync aborted cleanly if unmapped before resolution.
        using var mapBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "abort-test",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });
        var pendingMap = mapBuf.MapAsync(GpuMapMode.Read);
        mapBuf.Unmap();
        await Assert.ThrowsAsync<GpuAbortException>(() => pendingMap);

        // Uncaptured validation error is drained synchronously on Queue.Submit without per-call ThreadPool storms.
        var uncaptured = new List<GpuError>();
        device.UncapturedError += uncaptured.Add;
        using var badBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "uncaptured-invalid",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.Storage,
        });
        device.Queue.Submit([]);
        Assert.Equal(GpuErrorType.Validation, Assert.Single(uncaptured).Type);
        Assert.Equal(uncaptured, GpuErrorGuardAttribute.TakeErrors());

        // Repeated async scope/work-done operations reuse pooled ValueTaskSource waiters cleanly.
        for (var i = 0; i < 8; i++)
        {
            device.PushErrorScope(GpuErrorFilter.Validation);
            Assert.Null(await device.PopErrorScopeAsync());
        }
        await device.Queue.OnSubmittedWorkDoneAsync();
    }

    [Fact]
    public async Task LlvmpipeCachesDefaultTextureViewAndPipelineBindGroupLayouts()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "cached-view-tex",
            Size = new GpuExtent3D(4, 4, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment,
        });

        var v1 = tex.CreateView();
        var v2 = tex.CreateView(new GpuTextureViewDescriptor());
        Assert.Same(v1, v2);
        var vkView = ((INativeGpuTextureView)v1).GetVulkanImageView();
        Assert.NotEqual(0UL, vkView);

        // Disposing the cached default view directly must not invalidate it for subsequent callers.
        v1.Dispose();
        var v3 = tex.CreateView();
        Assert.Same(v1, v3);
        Assert.Equal(vkView, ((INativeGpuTextureView)v3).GetVulkanImageView());

        // Non-default view descriptors still create distinct caller-owned views.
        var custom = tex.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 });
        Assert.NotSame(v1, custom);
        custom.Dispose();
        Assert.Equal(0UL, ((INativeGpuTextureView)custom).GetVulkanImageView());

        // Disposing the texture releases the cached default view deterministically.
        tex.Dispose();
        Assert.Equal(0UL, ((INativeGpuTextureView)v1).GetVulkanImageView());

        const string computeWgsl = """
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(1) fn main() { data[0] = 1u; }
            """;
        using var cMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "c", Code = computeWgsl });
        using var cPipe = await device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "c-pipe",
            Compute = new GpuProgrammableStage { Module = cMod, EntryPoint = "main" },
        });
        var cbgl1 = cPipe.GetBindGroupLayout(0);
        var cbgl2 = cPipe.GetBindGroupLayout(0);
        Assert.Same(cbgl1, cbgl2);
        cbgl1.Dispose();
        Assert.Same(cbgl1, cPipe.GetBindGroupLayout(0));

        using var buf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "b",
            Size = 16,
            Usage = GpuBufferUsage.Storage,
        });
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = cbgl1,
            Entries = [GpuBindGroupEntry.FromBuffer(0, buf)],
        });

        const string renderWgsl = """
            @group(0) @binding(0) var<uniform> u: vec4f;
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f { return vec4f(0.0); }
            @fragment fn fs() -> @location(0) vec4f { return u; }
            """;
        using var rMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "r", Code = renderWgsl });
        using var rPipe = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "r-pipe",
            Vertex = new GpuVertexState { Module = rMod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = rMod,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        });
        var rbgl1 = rPipe.GetBindGroupLayout(0);
        var rbgl2 = rPipe.GetBindGroupLayout(0);
        Assert.Same(rbgl1, rbgl2);
        rbgl1.Dispose();
        Assert.Same(rbgl1, rPipe.GetBindGroupLayout(0));

        // Verify PipelineCache on native device compiles valid & invalid shaders with single scope and drops _code cleanly.
        var cache = new PipelineCache(device);
        var okPipe = cache.Compute("ok", new ComputePipelineRequest(
            () => ShaderSource.RawShader("ok.wgsl", computeWgsl),
            new ComputePipelineState { Label = "ok", Compute = new ComputeStageState { EntryPoint = "main" } }));
        await cache.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, okPipe.Status);
    }

    [Fact]
    public async Task LlvmpipeValidatesRequestDeviceFeaturesAndLimits()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);

        await Assert.ThrowsAsync<ArgumentException>(() => adapter!.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredFeatures = ["nonexistent-feature"],
        }));
        await Assert.ThrowsAsync<GpuException>(() => adapter!.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredLimits = new Dictionary<string, ulong> { ["unknownLimit"] = 1 },
        }));
        await Assert.ThrowsAsync<GpuException>(() => adapter!.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredLimits = new Dictionary<string, ulong> { ["maxTextureDimension2D"] = adapter.Limits.MaxTextureDimension2D + 1UL },
        }));
        await Assert.ThrowsAsync<GpuException>(() => adapter!.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredLimits = new Dictionary<string, ulong> { ["minUniformBufferOffsetAlignment"] = 1 },
        }));

        using var dev = await adapter!.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            Label = "custom-limits",
            RequiredLimits = new Dictionary<string, ulong>
            {
                ["maxBindGroups"] = adapter.Limits.MaxBindGroups,
                ["maxStorageBuffersInFragmentStage"] = adapter.Limits.MaxStorageBuffersPerShaderStage,
            },
        });
        Assert.Equal(adapter.Limits.MaxBindGroups, dev.Limits.MaxBindGroups);
    }

    private sealed class ActionViewFeature(string id, Action<IGraphBuilder, ViewContext> setup) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    [Fact]
    public async Task LlvmpipeRenderGraphMultiLayerDepthClearsAndBindsIndependentLayers()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        const string depthWgsl = """
            @group(0) @binding(0) var<uniform> zval: vec4f;
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
              let p = array<vec2f, 3>(vec2f(-1.0, -1.0), vec2f(3.0, -1.0), vec2f(-1.0, 3.0));
              return vec4f(p[i], zval.x, 1.0);
            }
            @fragment fn fs() {}
            """;
        const string sampleWgsl = """
            @group(0) @binding(0) var depth_arr: texture_depth_2d_array;
            @vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
              let p = array<vec2f, 3>(vec2f(-1.0, -1.0), vec2f(3.0, -1.0), vec2f(-1.0, 3.0));
              return vec4f(p[i], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4f {
              let d0 = textureLoad(depth_arr, vec2i(4, 4), 0, 0);
              let d1 = textureLoad(depth_arr, vec2i(4, 4), 1, 0);
              return vec4f(d0, d1, 0.0, 1.0);
            }
            """;

        using var depthMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "depth-layer", Code = depthWgsl });
        using var depthPipe = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "depth-layer-pipe",
            Vertex = new GpuVertexState { Module = depthMod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState { Module = depthMod, EntryPoint = "fs", Targets = [] },
            DepthStencil = new GpuDepthStencilState
            {
                Format = GpuTextureFormat.Depth32Float,
                DepthWriteEnabled = true,
                DepthCompare = GpuCompareFunction.Greater,
            },
        });
        using var sampleMod = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "sample-arr", Code = sampleWgsl });
        using var samplePipe = await device.CreateRenderPipelineAsync(new GpuRenderPipelineDescriptor
        {
            Label = "sample-arr-pipe",
            Vertex = new GpuVertexState { Module = sampleMod, EntryPoint = "vs" },
            Fragment = new GpuFragmentState
            {
                Module = sampleMod,
                EntryPoint = "fs",
                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba8Unorm }],
            },
        });

        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "out",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        var feature = new ActionViewFeature("multi-depth", (g, v) =>
        {
            var z0 = g.UploadBuffer<float>("z0", [0.75f, 0f, 0f, 0f]);
            var z1 = g.UploadBuffer<float>("z1", [0.25f, 0f, 0f, 0f]);
            var depthArr = g.CreateTexture("depthArr", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth32Float,
                Size = [8u, 8u, 2u],
                ClearDepth = 0f,
            });
            g.RasterPass("write0", new RasterPassDeclaration
            {
                Depth = depthArr,
                DepthArrayLayer = 0u,
                Reads = [GraphAccess.Read(z0, GraphBufferUsage.Uniform)],
            }, (enc, r) =>
            {
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = depthPipe.GetBindGroupLayout(0),
                    Entries = [GpuBindGroupEntry.FromBuffer(0, r.Buffer(z0))],
                }));
                enc.SetPipeline(depthPipe);
                enc.SetBindGroup(0, bg);
                enc.Draw(3);
            });
            g.RasterPass("write1", new RasterPassDeclaration
            {
                Depth = depthArr,
                DepthArrayLayer = 1u,
                Reads = [GraphAccess.Read(z1, GraphBufferUsage.Uniform)],
            }, (enc, r) =>
            {
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = depthPipe.GetBindGroupLayout(0),
                    Entries = [GpuBindGroupEntry.FromBuffer(0, r.Buffer(z1))],
                }));
                enc.SetPipeline(depthPipe);
                enc.SetBindGroup(0, bg);
                enc.Draw(3);
            });
            g.RasterPass("read", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(depthArr, GraphTextureUsage.Sampled)],
            }, (enc, r) =>
            {
                var view = r.TrackTransient(r.Texture(depthArr).CreateView(new GpuTextureViewDescriptor
                {
                    Dimension = GpuTextureViewDimension.D2Array,
                }));
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = samplePipe.GetBindGroupLayout(0),
                    Entries = [GpuBindGroupEntry.FromTextureView(0, view)],
                }));
                enc.SetPipeline(samplePipe);
                enc.SetBindGroup(0, bg);
                enc.Draw(3);
            });
        });

        device.PushErrorScope(GpuErrorFilter.Validation);
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["multi-depth"]), target)]);
        var err = await device.PopErrorScopeAsync();
        Assert.Null(err);

        var px = await session.ReadTextureAsync(target);
        // Layer 0 wrote 0.75 (~191), Layer 1 wrote 0.25 (~64).
        Assert.InRange(px[0], 188, 194);
        Assert.InRange(px[1], 61, 67);
    }
}
