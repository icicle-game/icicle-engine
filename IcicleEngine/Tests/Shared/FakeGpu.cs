using Icicle.Gpu;

namespace Icicle.Tests;

internal sealed class FakeGpu(FakeGpuAdapter? adapter) : IGpu
{
    public Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null) =>
        Task.FromResult<IGpuAdapter?>(adapter);

    public GpuTextureFormat GetPreferredCanvasFormat() => GpuTextureFormat.Bgra8Unorm;

    public void Dispose() { }
}

internal sealed class FakeGpuAdapter(params string[] features) : IGpuAdapter
{
    private readonly HashSet<string> _features = new(features, StringComparer.Ordinal);
    public IReadOnlyList<string>? LastRequestedFeatures { get; private set; }
    public IReadOnlyDictionary<string, ulong>? LastRequestedLimits { get; private set; }
    public FakeGpuDevice? LastDevice { get; private set; }

    public IReadOnlySet<string> Features => _features;
    public GpuLimits Limits { get; set; } = new();
    public GpuAdapterInfo Info { get; } = new() { Device = "fake", Description = "Fake Adapter" };

    public Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
    {
        LastRequestedFeatures = descriptor?.RequiredFeatures;
        LastRequestedLimits = descriptor?.RequiredLimits;
        IEnumerable<string> granted = descriptor?.RequiredFeatures is { } req ? req : _features;
        LastDevice = new FakeGpuDevice(granted);
        return Task.FromResult<IGpuDevice>(LastDevice);
    }

    public void Dispose() { }
}

internal class FakeGpuDevice : IGpuDevice
{
    private readonly HashSet<string> _features;
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeGpuDevice(IEnumerable<string> features)
    {
        _features = new HashSet<string>(features, StringComparer.Ordinal);
        Queue = new FakeGpuQueue(this);
    }

    public string Label { get; set; } = string.Empty;
    public IReadOnlySet<string> Features => _features;
    public GpuLimits Limits { get; } = new();
    public GpuAdapterInfo AdapterInfo { get; } = new() { Device = "fake", Description = "Fake Device" };
    public FakeGpuQueue Queue { get; }
    IGpuQueue IGpuDevice.Queue => Queue;
    public Task<GpuDeviceLostInfo> Lost => _lost.Task;
    public event Action<GpuError>? UncapturedError;
    public void RaiseUncapturedError(GpuError error) => UncapturedError?.Invoke(error);

    public bool Destroyed { get; private set; }
    public int ShaderModuleCreates { get; private set; }
    public int RenderPipelineCreates { get; private set; }
    public int ComputePipelineCreates { get; private set; }
    public int CreatedBuffers { get; private set; }
    public int CreatedTextures { get; private set; }
    public int SubmitCount => Queue.SubmitCount;
    public Func<string, IReadOnlyList<GpuCompilationMessage>>? CompileHook { get; set; }
    public bool AbortNextMap { get; set; }
    public List<string> EncodedEvents { get; } = [];
    public List<(uint X, uint Y, uint Z)> Dispatches { get; } = [];
    public List<FakeGpuTexture> AllTextures { get; } = [];
    public List<FakeGpuBuffer> AllBuffers { get; } = [];
    public List<FakeGpuShaderModule> ShaderModules { get; } = [];
    public List<FakeRenderPipeline> RenderPipelines { get; } = [];
    public List<FakeComputePipeline> ComputePipelines { get; } = [];
    /// <summary>When set, asynchronous pipeline creation completes only once this task does.</summary>
    public Task? HoldPipelines { get; set; }
    /// <summary>When set, compilation info of modules created from now on arrives only once this task completes.</summary>
    public Task? HoldCompilation { get; set; }

    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
    {
        CreatedBuffers++;
        var buf = new FakeGpuBuffer(this, descriptor);
        AllBuffers.Add(buf);
        return buf;
    }

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        CreatedTextures++;
        var tex = new FakeGpuTexture(descriptor);
        AllTextures.Add(tex);
        return tex;
    }

    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) =>
        new FakeSimpleResource(descriptor?.Label ?? string.Empty);

    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) =>
        new FakeSimpleResource(descriptor.Label);

    public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) =>
        new FakeSimpleResource(descriptor.Label);

    public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) =>
        new FakeSimpleResource(descriptor.Label);

    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        ShaderModuleCreates++;
        var messages = CompileHook?.Invoke(descriptor.Code) ?? [];
        var module = new FakeGpuShaderModule(descriptor.Label, messages, HoldCompilation);
        ShaderModules.Add(module);
        return module;
    }

    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        ComputePipelineCreates++;
        var pipeline = new FakeComputePipeline(descriptor.Label);
        ComputePipelines.Add(pipeline);
        return pipeline;
    }

    public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) =>
        Held<IGpuComputePipeline>(CreateComputePipeline(descriptor));

    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        RenderPipelineCreates++;
        var pipeline = new FakeRenderPipeline(descriptor.Label);
        RenderPipelines.Add(pipeline);
        return pipeline;
    }

    public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) =>
        Held<IGpuRenderPipeline>(CreateRenderPipeline(descriptor));

    private async Task<T> Held<T>(T made)
    {
        if (HoldPipelines is { } hold) await hold.ConfigureAwait(false);
        return made;
    }

    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) =>
        new FakeGpuCommandEncoder(this, descriptor?.Label ?? string.Empty);

    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) =>
        new FakeRenderBundleEncoder(descriptor.Label);

    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) =>
        new FakeQuerySet(descriptor);

    public void PushErrorScope(GpuErrorFilter filter) { }
    public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);

    public void Destroy()
    {
        Destroyed = true;
        _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Destroyed, "destroyed"));
    }

    public void Dispose() => Destroy();
}

internal sealed class FakeGpuQueue(FakeGpuDevice device) : IGpuQueue
{
    public double TimestampPeriod => 1.0;
    public int SubmitCount { get; private set; }
    public List<TaskCompletionSource> WorkDoneWaiters { get; } = [];

    public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers)
    {
        SubmitCount++;
        device.EncodedEvents.Add($"submit:{SubmitCount}");
        foreach (var cb in commandBuffers)
        {
            if (GpuUnwrap.Unwrap<FakeCommandBuffer>(cb) is { } fcb)
            {
                fcb.Execute();
            }
        }
    }

    public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data)
    {
        var b = GpuUnwrap.Unwrap<FakeGpuBuffer>(buffer);
        data.CopyTo(b.Data.AsSpan((int)bufferOffset, data.Length));
    }

    public void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size)
    {
        var t = GpuUnwrap.Unwrap<FakeGpuTexture>(destination.Texture);
        var bpp = t.Format.TexelByteSize() ?? 4;
        var bpr = (int)(dataLayout.BytesPerRow ?? (size.Width * (uint)bpp));
        for (var y = 0; y < (int)size.Height; y++)
        {
            var srcOff = (int)dataLayout.Offset + y * bpr;
            var dstOff = (((int)destination.Origin.Y + y) * (int)t.Width + (int)destination.Origin.X) * bpp;
            data.Slice(srcOff, (int)size.Width * bpp).CopyTo(t.Data.AsSpan(dstOff));
        }
    }

    public Task OnSubmittedWorkDoneAsync() => Task.CompletedTask;
    public void Dispose() { }
}

internal sealed class FakeGpuBuffer(FakeGpuDevice device, GpuBufferDescriptor desc) : IGpuBuffer
{
    public byte[] Data { get; } = new byte[desc.Size];
    public string Label { get; set; } = desc.Label;
    public ulong Size { get; } = desc.Size;
    public GpuBufferUsage Usage { get; } = desc.Usage;
    public GpuBufferMapState MapState { get; private set; } =
        desc.MappedAtCreation ? GpuBufferMapState.Mapped : GpuBufferMapState.Unmapped;
    public bool Destroyed { get; private set; }
    public bool Disposed { get; private set; }
    public bool ThrowOnDestroy { get; set; }

    public Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null)
    {
        if (device.AbortNextMap)
        {
            device.AbortNextMap = false;
            return Task.FromException(new GpuAbortException("Device lost"));
        }
        MapState = GpuBufferMapState.Mapped;
        return Task.CompletedTask;
    }

    /// <summary>Called while somebody is about to read the mapped memory.</summary>
    public Action? OnRead { get; set; }

    public Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null)
    {
        OnRead?.Invoke();
        return Data.AsSpan((int)offset, (int)(size ?? (Size - offset)));
    }

    public Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null) =>
        Data.AsMemory((int)offset, (int)(size ?? (Size - offset)));

    public void Unmap() => MapState = GpuBufferMapState.Unmapped;
    public void Destroy()
    {
        Destroyed = true;
        MapState = GpuBufferMapState.Unmapped;
        if (ThrowOnDestroy) throw new InvalidOperationException("buffer destroy failed");
    }
    public void Dispose()
    {
        Disposed = true;
        Destroyed = true;
        MapState = GpuBufferMapState.Unmapped;
    }
}

internal sealed class FakeGpuTexture(GpuTextureDescriptor desc) : IGpuTexture
{
    public byte[] Data { get; } = new byte[desc.Size.Width * desc.Size.Height * Math.Max(1u, desc.Size.DepthOrArrayLayers) * (uint)(desc.Format.TexelByteSize() ?? 4)];
    public string Label { get; set; } = desc.Label;
    public uint Width { get; } = desc.Size.Width;
    public uint Height { get; } = desc.Size.Height;
    public uint DepthOrArrayLayers { get; } = desc.Size.DepthOrArrayLayers;
    public uint MipLevelCount { get; } = desc.MipLevelCount;
    public uint SampleCount { get; } = desc.SampleCount;
    public GpuTextureDimension Dimension { get; } = desc.Dimension;
    public GpuTextureFormat Format { get; } = desc.Format;
    public GpuTextureUsage Usage { get; } = desc.Usage;
    public bool Destroyed { get; private set; }
    public bool Disposed { get; private set; }
    public bool ThrowOnDestroy { get; set; }
    public List<GpuTextureViewDescriptor?> CreatedViews { get; } = [];

    public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
    {
        CreatedViews.Add(descriptor);
        return new FakeSimpleResource(descriptor?.Label ?? string.Empty);
    }

    public void Destroy()
    {
        Destroyed = true;
        if (ThrowOnDestroy) throw new InvalidOperationException("texture destroy failed");
    }
    public void Dispose()
    {
        Disposed = true;
        Destroyed = true;
    }
}

internal sealed class FakeSimpleResource(string label) :
    IGpuTextureView, IGpuSampler, IGpuBindGroupLayout, IGpuPipelineLayout, IGpuBindGroup, IGpuRenderBundle
{
    public string Label { get; set; } = label;
    public void Dispose() { }
}

internal sealed class FakeGpuShaderModule(string label, IReadOnlyList<GpuCompilationMessage> messages, Task? hold = null) : IGpuShaderModule
{
    public string Label { get; set; } = label;
    public int Disposals { get; private set; }
    public async Task<GpuCompilationInfo> GetCompilationInfoAsync()
    {
        if (hold is not null) await hold.ConfigureAwait(false);
        return new GpuCompilationInfo(messages);
    }
    public void Dispose() => Disposals++;
}

internal sealed class FakeComputePipeline(string label) : IGpuComputePipeline
{
    public string Label { get; set; } = label;
    public int Disposals { get; private set; }
    public IGpuBindGroupLayout GetBindGroupLayout(uint index) => new FakeSimpleResource(string.Empty);
    public void Dispose() => Disposals++;
}

internal sealed class FakeRenderPipeline(string label) : IGpuRenderPipeline
{
    public string Label { get; set; } = label;
    public int Disposals { get; private set; }
    public IGpuBindGroupLayout GetBindGroupLayout(uint index) => new FakeSimpleResource(string.Empty);
    public void Dispose() => Disposals++;
}

internal sealed class FakeQuerySet(GpuQuerySetDescriptor desc) : IGpuQuerySet
{
    public string Label { get; set; } = desc.Label;
    public GpuQueryType Type { get; } = desc.Type;
    public uint Count { get; } = desc.Count;
    public void Destroy() { }
    public void Dispose() { }
}

internal sealed class FakeCommandBuffer(string label, List<Action> actions) : IGpuCommandBuffer
{
    public string Label { get; set; } = label;
    public void Execute() { foreach (var a in actions) a(); }
    public void Dispose() { }
}

internal sealed class FakeGpuCommandEncoder(FakeGpuDevice device, string label) : IGpuCommandEncoder
{
    private readonly List<Action> _actions = [];
    public string Label { get; set; } = label;

    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor)
    {
        device.EncodedEvents.Add($"raster:{descriptor.Label}");
        return new FakeRenderPassEncoder(descriptor.Label);
    }

    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null)
    {
        device.EncodedEvents.Add($"compute:{descriptor?.Label}");
        return new FakeComputePassEncoder(device, descriptor?.Label ?? string.Empty);
    }

    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size)
    {
        var s = GpuUnwrap.Unwrap<FakeGpuBuffer>(source);
        var d = GpuUnwrap.Unwrap<FakeGpuBuffer>(destination);
        _actions.Add(() => s.Data.AsSpan((int)sourceOffset, (int)size).CopyTo(d.Data.AsSpan((int)destinationOffset, (int)size)));
    }

    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) { }

    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize)
    {
        var tex = GpuUnwrap.Unwrap<FakeGpuTexture>(source.Texture);
        var dst = GpuUnwrap.Unwrap<FakeGpuBuffer>(destination.Buffer);
        var ox = (int)source.Origin.X;
        var oy = (int)source.Origin.Y;
        var dstOff = (int)destination.Offset;
        var bpp = tex.Format.TexelByteSize() ?? 4;
        var bpr = (int)(destination.BytesPerRow ?? (copySize.Width * (uint)bpp));
        _actions.Add(() =>
        {
            for (var y = 0; y < (int)copySize.Height; y++)
            {
                var srcRow = ((oy + y) * (int)tex.Width + ox) * bpp;
                var dstRow = dstOff + y * bpr;
                tex.Data.AsSpan(srcRow, (int)copySize.Width * bpp).CopyTo(dst.Data.AsSpan(dstRow));
            }
        });
    }

    public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
    {
        var s = GpuUnwrap.Unwrap<FakeGpuTexture>(source.Texture);
        var d = GpuUnwrap.Unwrap<FakeGpuTexture>(destination.Texture);
        _actions.Add(() => s.Data.AsSpan().CopyTo(d.Data.AsSpan()));
    }

    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        var b = GpuUnwrap.Unwrap<FakeGpuBuffer>(buffer);
        _actions.Add(() => b.Data.AsSpan((int)offset, (int)(size ?? (b.Size - offset))).Clear());
    }

    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) { }
    public void PushDebugGroup(string groupLabel) { }
    public void PopDebugGroup() { }
    public void InsertDebugMarker(string markerLabel) { }
    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) =>
        new FakeCommandBuffer(descriptor?.Label ?? string.Empty, _actions);
    public void Dispose() { }
}

internal sealed class FakeRenderPassEncoder(string label) : IGpuRenderPassEncoder
{
    public string Label { get; set; } = label;
    public List<(ulong Offset, uint? Count)> IndirectCalls { get; } = [];

    public void SetPipeline(IGpuRenderPipeline pipeline) { }
    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) { }
    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) { }
    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) { }
    public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth) { }
    public void SetScissorRect(uint x, uint y, uint width, uint height) { }
    public void SetBlendConstant(GpuColor color) { }
    public void SetStencilReference(uint reference) { }
    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) { }
    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) { }
    public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) => IndirectCalls.Add((indirectOffset, null));
    public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) { }
    public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) =>
        IndirectCalls.Add((indirectOffset, maxDrawCount));
    public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) { }
    public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles) { }
    public void BeginOcclusionQuery(uint queryIndex) { }
    public void EndOcclusionQuery() { }
    public void End() { }
    public void Dispose() { }
}

internal sealed class FakeComputePassEncoder(FakeGpuDevice device, string label) : IGpuComputePassEncoder
{
    public string Label { get; set; } = label;
    public void SetPipeline(IGpuComputePipeline pipeline) { }
    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) { }
    public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1) =>
        device.Dispatches.Add((workgroupCountX, workgroupCountY, workgroupCountZ));
    public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) { }
    public void End() { }
    public void Dispose() { }
}

internal sealed class FakeRenderBundleEncoder(string label) : IGpuRenderBundleEncoder
{
    public string Label { get; set; } = label;
    public void SetPipeline(IGpuRenderPipeline pipeline) { }
    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) { }
    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) { }
    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) { }
    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) { }
    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) { }
    public IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null) => new FakeSimpleResource(descriptor?.Label ?? string.Empty);
    public void Dispose() { }
}
