namespace Icicle.Gpu;

/// <summary>Allows backend implementations to retrieve the underlying object behind session tracking or counting wrappers.</summary>
public interface IGpuUnwrappable
{
    object Inner { get; }
}

public static class GpuUnwrap
{
    public static T Unwrap<T>(object instance) where T : class
    {
        var current = instance;
        while (current is IGpuUnwrappable wrapper)
        {
            current = wrapper.Inner;
        }
        return (T)current;
    }
}

public interface IGpu : IDisposable
{
    Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null);
    GpuTextureFormat GetPreferredCanvasFormat();
}

public interface INativeGpu : IGpu
{
    IGpuCanvasContext CreateCanvasContext(NativeWindowHandle window);
}

public interface IGpuAdapter : IDisposable
{
    IReadOnlySet<string> Features { get; }
    GpuLimits Limits { get; }
    GpuAdapterInfo Info { get; }
    Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null);
}

/// <summary>
/// A WebGPU device. Every adapter makes its objects from <see cref="GpuObject"/>, which says what using a disposed one does.
/// </summary>
public interface IGpuDevice : IDisposable
{
    string Label { get; set; }
    IReadOnlySet<string> Features { get; }
    GpuLimits Limits { get; }
    GpuAdapterInfo AdapterInfo { get; }
    IGpuQueue Queue { get; }
    Task<GpuDeviceLostInfo> Lost { get; }
    event Action<GpuError>? UncapturedError;

    IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor);
    IGpuTexture CreateTexture(GpuTextureDescriptor descriptor);
    IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null);
    IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor);
    IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor);
    IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor);
    /// <summary>Mistakes in the code reach <see cref="IGpuShaderModule.GetCompilationInfoAsync"/> only, never an error scope or <see cref="UncapturedError"/>.</summary>
    IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor);
    IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor);
    Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor);
    IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor);
    Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor);
    IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null);
    IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor);
    IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor);

    void PushErrorScope(GpuErrorFilter filter);
    Task<GpuError?> PopErrorScopeAsync();
    void Destroy();
}

public interface INativeGpuDevice : IGpuDevice
{
    /// <summary>Runs one non-blocking device poll across all pending async operations; returns whether any settled.</summary>
    bool Poll();
    NativeVulkanHandles? GetVulkanHandles();
}

public interface IGpuQueue : IDisposable
{
    /// <summary>Nanoseconds per timestamp query tick; 1.0 when timestamps are already in nanoseconds.</summary>
    double TimestampPeriod { get; }
    void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers);
    void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data);
    void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size);
    Task OnSubmittedWorkDoneAsync();
}

public interface IGpuBuffer : IDisposable
{
    string Label { get; set; }
    ulong Size { get; }
    GpuBufferUsage Usage { get; }
    GpuBufferMapState MapState { get; }

    Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null);
    Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null);
    Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null);
    void Unmap();
    void Destroy();
}

public interface IGpuTexture : IDisposable
{
    string Label { get; set; }
    uint Width { get; }
    uint Height { get; }
    uint DepthOrArrayLayers { get; }
    uint MipLevelCount { get; }
    uint SampleCount { get; }
    GpuTextureDimension Dimension { get; }
    GpuTextureFormat Format { get; }
    GpuTextureUsage Usage { get; }

    IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null);
    void Destroy();
}

public interface INativeGpuTexture : IGpuTexture
{
    ulong GetVulkanImage();
}

public interface IGpuTextureView : IDisposable
{
    string Label { get; set; }
}

public interface INativeGpuTextureView : IGpuTextureView
{
    ulong GetVulkanImageView();
}

public interface IGpuSampler : IDisposable
{
    string Label { get; set; }
}

public interface IGpuBindGroupLayout : IDisposable
{
    string Label { get; set; }
}

public interface IGpuPipelineLayout : IDisposable
{
    string Label { get; set; }
}

public interface IGpuBindGroup : IDisposable
{
    string Label { get; set; }
}

public interface IGpuShaderModule : IDisposable
{
    string Label { get; set; }
    Task<GpuCompilationInfo> GetCompilationInfoAsync();
}

public interface IGpuComputePipeline : IDisposable
{
    string Label { get; set; }
    IGpuBindGroupLayout GetBindGroupLayout(uint index);
}

public interface IGpuRenderPipeline : IDisposable
{
    string Label { get; set; }
    IGpuBindGroupLayout GetBindGroupLayout(uint index);
}

public interface IGpuCommandBuffer : IDisposable
{
    string Label { get; set; }
}

public interface IGpuCommandEncoder : IDisposable
{
    string Label { get; set; }

    IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor);
    IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null);
    void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size);
    void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize);
    void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize);
    void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize);
    void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null);
    void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset);
    void PushDebugGroup(string groupLabel);
    void PopDebugGroup();
    void InsertDebugMarker(string markerLabel);
    IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null);
}

public interface INativeGpuCommandEncoder : IGpuCommandEncoder
{
    void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes);
}

public interface IGpuRenderPassEncoder : IDisposable
{
    string Label { get; set; }

    void SetPipeline(IGpuRenderPipeline pipeline);
    void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default);
    void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null);
    void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null);
    void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth);
    void SetScissorRect(uint x, uint y, uint width, uint height);
    void SetBlendConstant(GpuColor color);
    void SetStencilReference(uint reference);
    void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0);
    void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0);
    void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset);
    void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset);
    void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0);
    void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0);
    void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles);
    void BeginOcclusionQuery(uint queryIndex);
    void EndOcclusionQuery();
    void End();
}

public interface IGpuComputePassEncoder : IDisposable
{
    string Label { get; set; }

    void SetPipeline(IGpuComputePipeline pipeline);
    void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default);
    void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1);
    void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset);
    void End();
}

public interface IGpuRenderBundleEncoder : IDisposable
{
    string Label { get; set; }

    void SetPipeline(IGpuRenderPipeline pipeline);
    void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default);
    void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null);
    void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null);
    void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0);
    void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0);
    IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null);
}

public interface IGpuRenderBundle : IDisposable
{
    string Label { get; set; }
}

public interface IGpuQuerySet : IDisposable
{
    string Label { get; set; }
    GpuQueryType Type { get; }
    uint Count { get; }
    void Destroy();
}

public interface IGpuCanvasContext : IDisposable
{
    void Configure(GpuCanvasConfiguration configuration);
    void Unconfigure();
    GpuCanvasConfiguration? GetConfiguration();
    IGpuTexture GetCurrentTexture();
    void Present();
}

public interface IPresentationTarget
{
    uint Width { get; }
    uint Height { get; }
    float ScaleFactor { get; }
    GpuTextureFormat Format { get; }
    void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment);
    void Unconfigure();
    IGpuTexture GetCurrentTexture();
    IGpuTexture? TryGetCurrentTexture() => Width == 0u || Height == 0u ? null : GetCurrentTexture();
    /// <summary>Resizes offscreen presentation targets when a Window changes size; swapchain targets leave sizing to the OS window. Without a <paramref name="scaleFactor"/> they keep theirs.</summary>
    void RequestResize(uint width, uint height, float? scaleFactor = null) { }
    void Present();
}
