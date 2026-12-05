using System.Reflection;
using System.Runtime.InteropServices;
using Icicle.Native;

namespace Icicle.WebGpu.Native;

internal static unsafe partial class NativeBindings
{
    private const string LibraryName = "wgpu_native";
    private static nint s_loadedHandle;

    static NativeBindings()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeBindings).Assembly, ResolveLibrary);
    }

    internal static nint EnsureLoaded()
    {
        var existing = Volatile.Read(ref s_loadedHandle);
        if (existing != 0) return existing;
        var loaded = LoadWgpuNative();
        var prior = Interlocked.CompareExchange(ref s_loadedHandle, loaded, 0);
        if (prior != 0)
        {
            if (loaded != 0)
                NativeLibrary.Free(loaded);
            return prior;
        }
        return loaded;
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        string.Equals(libraryName, LibraryName, StringComparison.Ordinal) ? EnsureLoaded() : 0;

    internal static string? TryResolveFromEnvValue(string? fromEnv)
    {
        if (string.IsNullOrWhiteSpace(fromEnv) || !Path.IsPathFullyQualified(fromEnv))
            return null;
        var expectedName = NativeLibSearch.PlatformFileName(LibraryName);
        if (string.Equals(Path.GetFileName(fromEnv), expectedName, StringComparison.OrdinalIgnoreCase))
            return File.Exists(fromEnv) ? fromEnv : null;
        var dir = Directory.Exists(fromEnv) ? fromEnv : Path.GetDirectoryName(fromEnv);
        if (!string.IsNullOrEmpty(dir))
        {
            var sibling = Path.Combine(dir, expectedName);
            if (File.Exists(sibling))
                return sibling;
        }
        return File.Exists(fromEnv) ? fromEnv : null;
    }

    private static nint LoadWgpuNative() =>
        TryLoadFromEnv("ICICLE_WGPU_NATIVE_LIB") is var h1 && h1 != 0 ? h1
        : TryLoadFromEnv("ICICLE_WEBGPU_LIB") is var h2 && h2 != 0 ? h2
        : NativeLibSearch.Load(LibraryName, envVar: null, typeof(NativeBindings).Assembly);

    private static nint TryLoadFromEnv(string envVar)
    {
        var candidate = TryResolveFromEnvValue(Environment.GetEnvironmentVariable(envVar));
        if (candidate is not null && NativeLibrary.TryLoad(candidate, out var handle))
        {
            if (NativeLibrary.TryGetExport(handle, "wgpuCreateInstance", out _))
                return handle;
            NativeLibrary.Free(handle);
        }
        return 0;
    }

    [LibraryImport("kernel32.dll")]
    internal static partial nint GetModuleHandleW(nint moduleName);

    // --- Instance / Adapter ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuCreateInstance(WgpuInstanceDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuInstanceRelease(nint instance);

    [LibraryImport(LibraryName)]
    internal static partial nuint wgpuInstanceEnumerateAdapters(
        nint instance, WgpuInstanceEnumerateAdapterOptions* options, nint* adapters);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuInstanceCreateSurface(nint instance, WgpuSurfaceDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuAdapterAddRef(nint adapter);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuAdapterRelease(nint adapter);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuAdapterGetInfo(nint adapter, WgpuAdapterInfo* info);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuAdapterInfoFreeMembers(WgpuAdapterInfo adapterInfo);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuAdapterGetFeatures(nint adapter, WgpuSupportedFeatures* features);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSupportedFeaturesFreeMembers(WgpuSupportedFeatures supportedFeatures);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuAdapterGetLimits(nint adapter, WgpuLimits* limits);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuAdapterHasFeature(nint adapter, uint feature);

    [LibraryImport(LibraryName)]
    internal static partial WgpuFuture wgpuAdapterRequestDevice(
        nint adapter, WgpuDeviceDescriptor* descriptor, WgpuRequestDeviceCallbackInfo callbackInfo);

    // --- Device ---

    [LibraryImport(LibraryName)]
    internal static partial void wgpuDeviceAddRef(nint device);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuDeviceRelease(nint device);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuDeviceDestroy(nint device);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceGetQueue(nint device);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuDeviceGetFeatures(nint device, WgpuSupportedFeatures* features);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuDeviceGetLimits(nint device, WgpuLimits* limits);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuDevicePoll(nint device, uint wait, ulong* submissionIndex);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuDevicePushErrorScope(nint device, uint filter);

    [LibraryImport(LibraryName)]
    internal static partial WgpuFuture wgpuDevicePopErrorScope(nint device, WgpuPopErrorScopeCallbackInfo callbackInfo);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuDeviceGetNativeVulkanHandles(nint device, WgpuNativeVulkanHandles* @out);

    // --- Buffers ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateBuffer(nint device, WgpuBufferDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial WgpuFuture wgpuBufferMapAsync(
        nint buffer, ulong mode, nuint offset, nuint size, WgpuBufferMapCallbackInfo callbackInfo);

    [LibraryImport(LibraryName)]
    internal static partial void* wgpuBufferGetMappedRange(nint buffer, nuint offset, nuint size);

    [LibraryImport(LibraryName)]
    internal static partial void* wgpuBufferGetConstMappedRange(nint buffer, nuint offset, nuint size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuBufferUnmap(nint buffer);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuBufferDestroy(nint buffer);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuBufferRelease(nint buffer);

    // --- Textures & Views ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateTexture(nint device, WgpuTextureDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuTextureCreateView(nint texture, WgpuTextureViewDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuTextureGetWidth(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuTextureGetHeight(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuTextureGetFormat(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial ulong wgpuTextureGetUsage(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial ulong wgpuTextureGetNativeVulkanImage(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial ulong wgpuTextureViewGetNativeVulkanImageView(nint view);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuTextureDestroy(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuTextureRelease(nint texture);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuTextureViewRelease(nint view);

    // --- Samplers / Layouts / BindGroups ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateSampler(nint device, WgpuSamplerDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSamplerRelease(nint sampler);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateBindGroupLayout(nint device, WgpuBindGroupLayoutDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuBindGroupLayoutRelease(nint bindGroupLayout);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreatePipelineLayout(nint device, WgpuPipelineLayoutDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuPipelineLayoutRelease(nint pipelineLayout);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateBindGroup(nint device, WgpuBindGroupDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuBindGroupRelease(nint bindGroup);

    // --- Shaders & Pipelines ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateShaderModule(
        nint device, WgpuShaderModuleDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateShaderModuleTrusted(
        nint device, WgpuShaderModuleDescriptor* descriptor, ulong runtimeChecks);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuShaderModuleRelease(nint shaderModule);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateComputePipeline(nint device, WgpuComputePipelineDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuComputePipelineGetBindGroupLayout(nint pipeline, uint groupIndex);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePipelineRelease(nint pipeline);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateRenderPipeline(nint device, WgpuRenderPipelineDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuRenderPipelineGetBindGroupLayout(nint pipeline, uint groupIndex);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPipelineRelease(nint pipeline);

    // --- QuerySet ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateQuerySet(nint device, WgpuQuerySetDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQuerySetDestroy(nint querySet);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQuerySetRelease(nint querySet);

    // --- Queue ---

    [LibraryImport(LibraryName)]
    internal static partial float wgpuQueueGetTimestampPeriod(nint queue);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQueueWriteBuffer(
        nint queue, nint buffer, ulong bufferOffset, void* data, nuint size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQueueWriteTexture(
        nint queue,
        WgpuTexelCopyTextureInfo* destination,
        void* data,
        nuint dataSize,
        WgpuTexelCopyBufferLayout* dataLayout,
        WgpuExtent3D* writeSize);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQueueSubmit(nint queue, nuint commandCount, nint* commands);

    [LibraryImport(LibraryName)]
    internal static partial WgpuFuture wgpuQueueOnSubmittedWorkDone(nint queue, WgpuQueueWorkDoneCallbackInfo callbackInfo);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuQueueRelease(nint queue);

    // --- CommandEncoder & CommandBuffer ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateCommandEncoder(nint device, WgpuCommandEncoderDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuCommandEncoderBeginRenderPass(nint encoder, WgpuRenderPassDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuCommandEncoderBeginComputePass(nint encoder, WgpuComputePassDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderCopyBufferToBuffer(
        nint encoder, nint source, ulong sourceOffset, nint destination, ulong destinationOffset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderCopyBufferToTexture(
        nint encoder, WgpuTexelCopyBufferInfo* source, WgpuTexelCopyTextureInfo* destination, WgpuExtent3D* copySize);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderCopyTextureToBuffer(
        nint encoder, WgpuTexelCopyTextureInfo* source, WgpuTexelCopyBufferInfo* destination, WgpuExtent3D* copySize);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderCopyTextureToTexture(
        nint encoder, WgpuTexelCopyTextureInfo* source, WgpuTexelCopyTextureInfo* destination, WgpuExtent3D* copySize);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderClearBuffer(nint encoder, nint buffer, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderResolveQuerySet(
        nint encoder, nint querySet, uint firstQuery, uint queryCount, nint destination, ulong destinationOffset);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderTransitionTextures(
        nint encoder, nuint readCount, nint* readTextures, nuint writeCount, nint* writeTextures);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderPushDebugGroup(nint encoder, WgpuStringView groupLabel);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderPopDebugGroup(nint encoder);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderInsertDebugMarker(nint encoder, WgpuStringView markerLabel);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuCommandEncoderFinish(nint encoder, WgpuCommandBufferDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandEncoderRelease(nint encoder);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuCommandBufferRelease(nint commandBuffer);

    // --- ComputePassEncoder ---

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderSetPipeline(nint pass, nint pipeline);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderSetBindGroup(
        nint pass, uint groupIndex, nint group, nuint dynamicOffsetCount, uint* dynamicOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderDispatchWorkgroups(nint pass, uint x, uint y, uint z);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderDispatchWorkgroupsIndirect(nint pass, nint buffer, ulong offset);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderEnd(nint pass);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuComputePassEncoderRelease(nint pass);

    // --- RenderPassEncoder ---

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetPipeline(nint pass, nint pipeline);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetBindGroup(
        nint pass, uint groupIndex, nint group, nuint dynamicOffsetCount, uint* dynamicOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetVertexBuffer(
        nint pass, uint slot, nint buffer, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetIndexBuffer(
        nint pass, nint buffer, uint format, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetViewport(
        nint pass, float x, float y, float width, float height, float minDepth, float maxDepth);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetScissorRect(
        nint pass, uint x, uint y, uint width, uint height);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetBlendConstant(nint pass, WgpuColor* color);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderSetStencilReference(nint pass, uint reference);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderDraw(
        nint pass, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderDrawIndexed(
        nint pass, uint indexCount, uint instanceCount, uint firstIndex, int baseVertex, uint firstInstance);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderDrawIndirect(nint pass, nint buffer, ulong offset);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderDrawIndexedIndirect(nint pass, nint buffer, ulong offset);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderMultiDrawIndirect(
        nint pass, nint buffer, ulong offset, uint count);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderMultiDrawIndirectCount(
        nint pass, nint buffer, ulong offset, nint countBuffer, ulong countBufferOffset, uint maxCount);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderMultiDrawIndexedIndirect(
        nint pass, nint buffer, ulong offset, uint count);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderMultiDrawIndexedIndirectCount(
        nint pass, nint buffer, ulong offset, nint countBuffer, ulong countBufferOffset, uint maxCount);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderExecuteBundles(nint pass, nuint bundleCount, nint* bundles);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderBeginOcclusionQuery(nint pass, uint queryIndex);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderEndOcclusionQuery(nint pass);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderEnd(nint pass);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderPassEncoderRelease(nint pass);

    // --- RenderBundleEncoder & RenderBundle ---

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuDeviceCreateRenderBundleEncoder(
        nint device, WgpuRenderBundleEncoderDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderSetPipeline(nint rbe, nint pipeline);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderSetBindGroup(
        nint rbe, uint groupIndex, nint group, nuint dynamicOffsetCount, uint* dynamicOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderSetVertexBuffer(
        nint rbe, uint slot, nint buffer, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderSetIndexBuffer(
        nint rbe, nint buffer, uint format, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderDraw(
        nint rbe, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderDrawIndexed(
        nint rbe, uint indexCount, uint instanceCount, uint firstIndex, int baseVertex, uint firstInstance);

    [LibraryImport(LibraryName)]
    internal static partial nint wgpuRenderBundleEncoderFinish(nint rbe, WgpuRenderBundleDescriptor* descriptor);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleEncoderRelease(nint rbe);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuRenderBundleRelease(nint bundle);

    // --- Surface ---

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuSurfaceGetCapabilities(nint surface, nint adapter, WgpuSurfaceCapabilities* capabilities);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSurfaceCapabilitiesFreeMembers(WgpuSurfaceCapabilities capabilities);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSurfaceConfigure(nint surface, WgpuSurfaceConfiguration* config);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSurfaceGetCurrentTexture(nint surface, WgpuSurfaceTexture* surfaceTexture);

    [LibraryImport(LibraryName)]
    internal static partial uint wgpuSurfacePresent(nint surface);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSurfaceUnconfigure(nint surface);

    [LibraryImport(LibraryName)]
    internal static partial void wgpuSurfaceRelease(nint surface);
}
