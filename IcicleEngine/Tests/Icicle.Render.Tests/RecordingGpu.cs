using Icicle.Gpu;

namespace Icicle.Render.Tests;

/// <summary>A GPU that notes the buffers made on it, and whose limits and pipelines a test can hold back.</summary>
internal sealed class RecordingGpu(IGpu inner) : IGpu
{
    public RecordingGpuDevice? LastDevice { get; private set; }

    public async Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null)
    {
        var a = await inner.RequestAdapterAsync(options);
        return a is null ? null : new RecordingGpuAdapter(a, d => LastDevice = d);
    }

    public GpuTextureFormat GetPreferredCanvasFormat() => inner.GetPreferredCanvasFormat();
    public void Dispose() => inner.Dispose();
}

internal sealed class RecordingGpuAdapter(IGpuAdapter inner, Action<RecordingGpuDevice> onDevice) : IGpuAdapter
{
    public IReadOnlySet<string> Features => inner.Features;
    public GpuLimits Limits => inner.Limits;
    public GpuAdapterInfo Info => inner.Info;

    public async Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
    {
        var d = new RecordingGpuDevice(await inner.RequestDeviceAsync(descriptor));
        onDevice(d);
        return d;
    }

    public void Dispose() => inner.Dispose();
}

internal sealed class RecordingGpuDevice(IGpuDevice inner) : IGpuDevice
{
    public GpuLimits? OverrideLimits { get; set; }
    public List<(string Label, ulong Size)> Buffers { get; } = [];

    public string Label { get => inner.Label; set => inner.Label = value; }
    public IReadOnlySet<string> Features => inner.Features;
    public GpuLimits Limits => OverrideLimits ?? inner.Limits;
    public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
    public IGpuQueue Queue => inner.Queue;
    public Task<GpuDeviceLostInfo> Lost => inner.Lost;
    public event Action<GpuError>? UncapturedError
    {
        add => inner.UncapturedError += value;
        remove => inner.UncapturedError -= value;
    }

    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
    {
        Buffers.Add((descriptor.Label, descriptor.Size));
        return inner.CreateBuffer(descriptor);
    }

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => inner.CreateTexture(descriptor);
    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
    public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);
    public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
    public Task? ComputePipelineGate { get; set; }
    public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) =>
        ComputePipelineGate is { } gate
            ? gate.ContinueWith(_ => inner.CreateComputePipelineAsync(descriptor), TaskScheduler.Default).Unwrap()
            : inner.CreateComputePipelineAsync(descriptor);
    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
    public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
    public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
    public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
    public void Destroy() => inner.Destroy();
    public void Dispose() => inner.Dispose();
}
