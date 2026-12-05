using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.UI.Tests;

internal sealed class FakeGpuTexture(
    string label,
    uint width,
    uint height,
    uint depthOrArrayLayers = 1,
    GpuTextureFormat format = GpuTextureFormat.Rgba8Unorm,
    GpuTextureUsage usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst) : IGpuTexture
{
    public string Label { get; set; } = label;
    public uint Width { get; } = width;
    public uint Height { get; } = height;
    public uint DepthOrArrayLayers { get; } = depthOrArrayLayers;
    public uint MipLevelCount => 1;
    public uint SampleCount => 1;
    public GpuTextureDimension Dimension => GpuTextureDimension.D2;
    public GpuTextureFormat Format { get; } = format;
    public GpuTextureUsage Usage { get; } = usage;
    public bool Destroyed { get; private set; }

    public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) =>
        throw new NotSupportedException();

    public void Destroy() => Destroyed = true;
    public void Dispose() => Destroy();
}

internal sealed record TextureWriteRecord(
    IGpuTexture Texture,
    GpuOrigin3D Origin,
    uint? BytesPerRow,
    uint? RowsPerImage,
    GpuExtent3D Size,
    byte[] Data);

internal sealed record TextureCopyRecord(
    IGpuTexture Source,
    IGpuTexture Destination,
    GpuExtent3D Size);

internal sealed class FakeGpuCommandBuffer(string label) : IGpuCommandBuffer
{
    public string Label { get; set; } = label;
    public void Dispose() { }
}

internal sealed class FakeGpuCommandEncoder(string label, List<TextureCopyRecord> copies) : IGpuCommandEncoder
{
    public string Label { get; set; } = label;

    public void CopyTextureToTexture(
        in GpuTexelCopyTextureInfo source,
        in GpuTexelCopyTextureInfo destination,
        GpuExtent3D copySize) =>
        copies.Add(new TextureCopyRecord(source.Texture, destination.Texture, copySize));

    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) =>
        new FakeGpuCommandBuffer(descriptor?.Label ?? Label);

    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => throw new NotSupportedException();
    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => throw new NotSupportedException();
    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) => throw new NotSupportedException();
    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) => throw new NotSupportedException();
    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) => throw new NotSupportedException();
    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) => throw new NotSupportedException();
    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) => throw new NotSupportedException();
    public void PushDebugGroup(string groupLabel) { }
    public void PopDebugGroup() { }
    public void InsertDebugMarker(string markerLabel) { }
    public void Dispose() { }
}

internal sealed class FakeGpuQueue : IGpuQueue
{
    public List<TextureWriteRecord> Writes { get; } = [];
    public int SubmitCount { get; private set; }
    public double TimestampPeriod => 1.0;

    public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers) => SubmitCount++;
    public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data) { }

    public void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size) =>
        Writes.Add(new TextureWriteRecord(
            destination.Texture,
            destination.Origin,
            dataLayout.BytesPerRow,
            dataLayout.RowsPerImage,
            size,
            data.ToArray()));

    public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
    public void Dispose() { }
}

internal sealed class FakeGpuDevice : IGpuDevice
{
    public FakeGpuQueue FakeQueue { get; } = new();
    public List<FakeGpuTexture> CreatedTextures { get; } = [];
    public List<TextureCopyRecord> Copies { get; } = [];

    public string Label { get; set; } = "fake";
    public IReadOnlySet<string> Features { get; } = new HashSet<string>();
    public GpuLimits Limits { get; } = new();
    public GpuAdapterInfo AdapterInfo { get; } = new();
    public IGpuQueue Queue => FakeQueue;
    public Task<GpuDeviceLostInfo> Lost { get; } = new TaskCompletionSource<GpuDeviceLostInfo>().Task;
#pragma warning disable CS0067
    public event Action<GpuError>? UncapturedError;
#pragma warning restore CS0067

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        var tex = new FakeGpuTexture(
            descriptor.Label,
            descriptor.Size.Width,
            descriptor.Size.Height,
            descriptor.Size.DepthOrArrayLayers,
            descriptor.Format,
            descriptor.Usage);
        CreatedTextures.Add(tex);
        return tex;
    }

    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) =>
        new FakeGpuCommandEncoder(descriptor?.Label ?? string.Empty, Copies);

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

internal sealed class FakeHostInput : IHostInput
{
    public List<(string Window, HostImeState? State)> ImeHistory { get; } = [];
    public List<(string Window, string Cursor)> CursorHistory { get; } = [];
    public List<(string Window, bool Locked)> PointerLockHistory { get; } = [];
    public List<string> WrittenClipboard { get; } = [];
    public Func<CancellationToken, Task<string>>? ClipboardReader { get; set; }
    public string? ClipboardValue { get; set; }

    public IReadOnlyList<HostInputEvent> Drain() => [];
    public void SetImeState(string window, HostImeState? state) => ImeHistory.Add((window, state));
    public void SetCursor(string window, string cursor) => CursorHistory.Add((window, cursor));
    public void SetPointerLock(string window, bool locked) => PointerLockHistory.Add((window, locked));

    public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) =>
        ClipboardReader is not null
            ? ClipboardReader(cancellationToken)
            : Task.FromResult(ClipboardValue ?? string.Empty);

    public Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        WrittenClipboard.Add(text);
        ClipboardValue = text;
        return Task.CompletedTask;
    }
}
