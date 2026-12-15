using Icicle.Gpu;

namespace Icicle.Render.Tests;

/// <summary>Headless device whose texture uploads and creations can be made to throw, and whose loss can be triggered; buffers are stubs.</summary>
internal sealed class FaultingGpuDevice : IGpuDevice, IGpuQueue
{
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new();
    public bool FailWriteTexture { get; set; }
    public bool FailCreateTexture { get; set; }
    public void TriggerLost() => _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "Simulated device loss"));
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
    public void WriteTexture(in GpuTexelCopyTextureInfo destination, ReadOnlySpan<byte> data, in GpuTexelCopyBufferLayout dataLayout, GpuExtent3D size)
    {
        if (FailWriteTexture) throw new InvalidOperationException("Simulated WriteTexture failure.");
    }
    public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) =>
        FailCreateTexture ? throw new InvalidOperationException("Simulated CreateTexture on dead device.") : new StubTexture(descriptor);
    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => new StubSampler();
    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => new StubBindGroupLayout();
    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => new StubCommandEncoder();
    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => new StubBuffer(descriptor);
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

    private sealed class StubTexture(GpuTextureDescriptor d) : IGpuTexture, IGpuTextureView
    {
        public string Label { get; set; } = d.Label ?? string.Empty;
        public uint Width => d.Size.Width;
        public uint Height => d.Size.Height;
        public uint DepthOrArrayLayers => d.Size.DepthOrArrayLayers;
        public uint MipLevelCount => d.MipLevelCount;
        public uint SampleCount => d.SampleCount;
        public GpuTextureDimension Dimension => d.Dimension;
        public GpuTextureFormat Format => d.Format;
        public GpuTextureUsage Usage => d.Usage;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => this;
        public void Destroy() { }
        public void Dispose() { }
    }

    private sealed class StubBuffer(GpuBufferDescriptor d) : IGpuBuffer
    {
        public string Label { get; set; } = d.Label;
        public ulong Size => d.Size;
        public GpuBufferUsage Usage => d.Usage;
        public GpuBufferMapState MapState => GpuBufferMapState.Unmapped;
        public Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null) => throw new NotSupportedException();
        public Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null) => throw new NotSupportedException();
        public Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null) => throw new NotSupportedException();
        public void Unmap() { }
        public void Destroy() { }
        public void Dispose() { }
    }

    private sealed class StubSampler : IGpuSampler
    {
        public string Label { get; set; } = string.Empty;
        public void Dispose() { }
    }

    private sealed class StubBindGroupLayout : IGpuBindGroupLayout
    {
        public string Label { get; set; } = string.Empty;
        public void Dispose() { }
    }

    private sealed class StubCommandBuffer : IGpuCommandBuffer
    {
        public string Label { get; set; } = string.Empty;
        public void Dispose() { }
    }

    private sealed class StubCommandEncoder : IGpuCommandEncoder
    {
        public string Label { get; set; } = string.Empty;
        public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => throw new NotSupportedException();
        public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => throw new NotSupportedException();
        public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) { }
        public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) { }
        public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) { }
        public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) { }
        public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) { }
        public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) { }
        public void PushDebugGroup(string label) { }
        public void PopDebugGroup() { }
        public void InsertDebugMarker(string label) { }
        public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => new StubCommandBuffer();
        public void Dispose() { }
    }
}
