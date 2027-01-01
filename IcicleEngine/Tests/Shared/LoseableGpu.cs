using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render;

namespace Icicle.Tests;

/// <summary>A device a test can lose on purpose; counts the views, samplers, layouts, pipelines and shader modules made on it that are still live.</summary>
internal sealed class LoseableDevice(IGpuDevice inner) : IGpuDevice, IGpuUnwrappable
{
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _createdViews;
    private int _disposedViews;
    private int _createdLayouts;
    private int _disposedLayouts;
    private int _createdPipeLayouts;
    private int _disposedPipeLayouts;
    private int _createdSamplers;
    private int _disposedSamplers;
    public int CreatedViews => Volatile.Read(ref _createdViews);
    public int ActiveViews => Volatile.Read(ref _createdViews) - Volatile.Read(ref _disposedViews);
    public int ActiveLayouts => Volatile.Read(ref _createdLayouts) - Volatile.Read(ref _disposedLayouts);
    public int ActivePipelineLayouts => Volatile.Read(ref _createdPipeLayouts) - Volatile.Read(ref _disposedPipeLayouts);
    public int ActiveSamplers => Volatile.Read(ref _createdSamplers) - Volatile.Read(ref _disposedSamplers);
    private int _createdPipelines;
    private int _disposedPipelines;
    private int _createdModules;
    private int _disposedModules;
    public int ActivePipelines => Volatile.Read(ref _createdPipelines) - Volatile.Read(ref _disposedPipelines);
    public int ActiveShaderModules => Volatile.Read(ref _createdModules) - Volatile.Read(ref _disposedModules);
    public const string NothingLive = "layouts 0, pipeline layouts 0, samplers 0, views 0, pipelines 0, shader modules 0";
    /// <summary>The live count of every kind of object this device counts, or <see cref="NothingLive"/>.</summary>
    public string Live =>
        $"layouts {ActiveLayouts}, pipeline layouts {ActivePipelineLayouts}, samplers {ActiveSamplers}, views {ActiveViews}, pipelines {ActivePipelines}, shader modules {ActiveShaderModules}";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _activeByLabel = new(StringComparer.Ordinal);
    /// <summary>Live samplers, bind group layouts and pipeline layouts created with <paramref name="label"/>.</summary>
    public int ActiveLabeled(string label) => _activeByLabel.GetValueOrDefault(label);
    private void Labeled(string label, int delta) => _activeByLabel.AddOrUpdate(label, delta, (_, n) => n + delta);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _liveTexturesByLabel = new(StringComparer.Ordinal);
    /// <summary>Textures created with <paramref name="label"/> and not yet disposed.</summary>
    public int LiveTextures(string label) => _liveTexturesByLabel.GetValueOrDefault(label);
    public void TriggerLost() => _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "Simulated device loss"));
    /// <summary>The code of every shader module made so far.</summary>
    public System.Collections.Concurrent.ConcurrentBag<string> Shaders { get; } = [];
    public object Inner => inner;
    public string Label { get => inner.Label; set => inner.Label = value; }
    public IReadOnlySet<string> Features => inner.Features;
    public GpuLimits Limits => inner.Limits;
    public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
    public IGpuQueue Queue => inner.Queue;
    public Task<GpuDeviceLostInfo> Lost => _lost.Task;
    public event Action<GpuError>? UncapturedError { add => inner.UncapturedError += value; remove => inner.UncapturedError -= value; }
    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        _liveTexturesByLabel.AddOrUpdate(descriptor.Label, 1, (_, n) => n + 1);
        return new TrackedViewTexture(inner.CreateTexture(descriptor), descriptor.Label, this);
    }
    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
    {
        Interlocked.Increment(ref _createdSamplers);
        Labeled(descriptor?.Label ?? "", 1);
        return new TrackedSampler(inner.CreateSampler(descriptor), descriptor?.Label ?? "", this);
    }
    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
    {
        Interlocked.Increment(ref _createdLayouts);
        Labeled(descriptor.Label ?? "", 1);
        return new TrackedBindGroupLayout(inner.CreateBindGroupLayout(descriptor), descriptor.Label ?? "", this);
    }
    public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
    {
        Interlocked.Increment(ref _createdPipeLayouts);
        Labeled(descriptor.Label ?? "", 1);
        return new TrackedPipelineLayout(inner.CreatePipelineLayout(descriptor), descriptor.Label ?? "", this);
    }
    public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        var module = inner.CreateShaderModule(descriptor);
        Shaders.Add(descriptor.Code);
        Interlocked.Increment(ref _createdModules);
        return new TrackedShaderModule(module, this);
    }
    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => Tracked(inner.CreateComputePipeline(descriptor));
    /// <summary>What a pipeline asked for from now on waits for before it is compiled.</summary>
    public Task PipelinesHeld { get; set; } = Task.CompletedTask;
    public async Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor)
    {
        await PipelinesHeld.ConfigureAwait(false);
        return Tracked(await inner.CreateComputePipelineAsync(descriptor).ConfigureAwait(false));
    }
    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => Tracked(inner.CreateRenderPipeline(descriptor));
    public async Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor)
    {
        await PipelinesHeld.ConfigureAwait(false);
        return Tracked(await inner.CreateRenderPipelineAsync(descriptor).ConfigureAwait(false));
    }
    private TrackedComputePipeline Tracked(IGpuComputePipeline pipeline)
    {
        Interlocked.Increment(ref _createdPipelines);
        return new TrackedComputePipeline(pipeline, this);
    }
    private TrackedRenderPipeline Tracked(IGpuRenderPipeline pipeline)
    {
        Interlocked.Increment(ref _createdPipelines);
        return new TrackedRenderPipeline(pipeline, this);
    }
    /// <summary>Runs before each command encoder is created, with the encoder's label.</summary>
    public Action<string?>? OnCreateCommandEncoder { get; set; }
    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null)
    {
        OnCreateCommandEncoder?.Invoke(descriptor?.Label);
        return inner.CreateCommandEncoder(descriptor);
    }
    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
    public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
    public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
    public void Destroy() => inner.Destroy();
    public void Dispose() { }

    private sealed class TrackedViewTexture(IGpuTexture innerTex, string createdLabel, LoseableDevice owner) : IGpuTexture, IGpuUnwrappable
    {
        private int _disposed;
        // The device keeps a texture's default view and releases it with the texture, so a pass that drops one leaks nothing.
        private readonly System.Collections.Concurrent.ConcurrentQueue<TrackedView> _defaultViews = new();
        public object Inner => innerTex;
        public string Label { get => innerTex.Label; set => innerTex.Label = value; }
        public uint Width => innerTex.Width;
        public uint Height => innerTex.Height;
        public uint DepthOrArrayLayers => innerTex.DepthOrArrayLayers;
        public uint MipLevelCount => innerTex.MipLevelCount;
        public uint SampleCount => innerTex.SampleCount;
        public GpuTextureDimension Dimension => innerTex.Dimension;
        public GpuTextureFormat Format => innerTex.Format;
        public GpuTextureUsage Usage => innerTex.Usage;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
        {
            Interlocked.Increment(ref owner._createdViews);
            var view = new TrackedView(innerTex.CreateView(descriptor), owner);
            if (descriptor is null) _defaultViews.Enqueue(view);
            return view;
        }
        private void ReleaseDefaultViews()
        {
            while (_defaultViews.TryDequeue(out var view)) view.Dispose();
        }
        public void Destroy()
        {
            ReleaseDefaultViews();
            innerTex.Destroy();
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._liveTexturesByLabel.AddOrUpdate(createdLabel, -1, (_, n) => n - 1);
            ReleaseDefaultViews();
            innerTex.Dispose();
        }
    }

    private sealed class TrackedView(IGpuTextureView innerView, LoseableDevice owner) : IGpuTextureView, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerView;
        public string Label { get => innerView.Label; set => innerView.Label = value; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Increment(ref owner._disposedViews);
            innerView.Dispose();
        }
    }

    private sealed class TrackedSampler(IGpuSampler innerSampler, string createdLabel, LoseableDevice owner) : IGpuSampler, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerSampler;
        public string Label { get => innerSampler.Label; set => innerSampler.Label = value; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposedSamplers);
                owner.Labeled(createdLabel, -1);
            }
            innerSampler.Dispose();
        }
    }

    private sealed class TrackedBindGroupLayout(IGpuBindGroupLayout innerLayout, string createdLabel, LoseableDevice owner) : IGpuBindGroupLayout, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerLayout;
        public string Label { get => innerLayout.Label; set => innerLayout.Label = value; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposedLayouts);
                owner.Labeled(createdLabel, -1);
            }
            innerLayout.Dispose();
        }
    }

    private sealed class TrackedShaderModule(IGpuShaderModule innerModule, LoseableDevice owner) : IGpuShaderModule, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerModule;
        public string Label { get => innerModule.Label; set => innerModule.Label = value; }
        public Task<GpuCompilationInfo> GetCompilationInfoAsync() => innerModule.GetCompilationInfoAsync();
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Increment(ref owner._disposedModules);
            innerModule.Dispose();
        }
    }

    private sealed class TrackedRenderPipeline(IGpuRenderPipeline innerPipeline, LoseableDevice owner) : IGpuRenderPipeline, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerPipeline;
        public string Label { get => innerPipeline.Label; set => innerPipeline.Label = value; }
        public IGpuBindGroupLayout GetBindGroupLayout(uint index) => innerPipeline.GetBindGroupLayout(index);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Increment(ref owner._disposedPipelines);
            innerPipeline.Dispose();
        }
    }

    private sealed class TrackedComputePipeline(IGpuComputePipeline innerPipeline, LoseableDevice owner) : IGpuComputePipeline, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerPipeline;
        public string Label { get => innerPipeline.Label; set => innerPipeline.Label = value; }
        public IGpuBindGroupLayout GetBindGroupLayout(uint index) => innerPipeline.GetBindGroupLayout(index);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Increment(ref owner._disposedPipelines);
            innerPipeline.Dispose();
        }
    }

    private sealed class TrackedPipelineLayout(IGpuPipelineLayout innerLayout, string createdLabel, LoseableDevice owner) : IGpuPipelineLayout, IGpuUnwrappable
    {
        private int _disposed;
        public object Inner => innerLayout;
        public string Label { get => innerLayout.Label; set => innerLayout.Label = value; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposedPipeLayouts);
                owner.Labeled(createdLabel, -1);
            }
            innerLayout.Dispose();
        }
    }
}

internal sealed class LoseableGpuHost(IGpu gpu) : IRenderHost, IDisposable
{
    private readonly List<GpuSession> _ownedSessions = [];
    public LoseableDevice? CurrentDevice { get; private set; }
    /// <summary>Whether all Apps get the same device, as those of a Host with several do.</summary>
    public bool IsShared { get; init; }
    /// <summary>Whether there is no other device after the one that was lost.</summary>
    public bool IsGone { get; set; }
    public string Name => "test-gpu-loseable";
    public bool SharedMemory => false;
    public bool Threads => false;
    public bool CanBlock => true;
    public int CoreBudget => 2;
    public IGpu? Gpu => null;
    public string GpuBackend => "vulkan-llvmpipe";
    public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; init; }
    public Func<Task<IGpuDevice>> SharedDeviceFactory => async () =>
    {
        if (IsGone) throw new InvalidOperationException("There is no GPU any more.");
        if (IsShared && CurrentDevice is { } shared) return shared;
        var session = await GpuSession.CreateAsync(gpu);
        _ownedSessions.Add(session);
        CurrentDevice = new LoseableDevice(session.Device);
        return CurrentDevice;
    };
    public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
    {
        Images[path] = image;
        return Task.CompletedTask;
    };
    public void Dispose()
    {
        foreach (var s in _ownedSessions) s.Dispose();
        _ownedSessions.Clear();
    }
}
